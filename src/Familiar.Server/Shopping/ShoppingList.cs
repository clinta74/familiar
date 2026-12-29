using System.Text.Json.Nodes;
using Familiar.Agent.Tools;
using Familiar.Domain.Households;
using Familiar.Domain.Shopping;
using Familiar.Domain.Tools;
using Familiar.Persistence;
using Familiar.Server.Auth;
using Familiar.Server.Conversation;
using Familiar.Server.Tools;
using Microsoft.EntityFrameworkCore;

namespace Familiar.Server.Shopping;

/// <param name="Id">The item.</param>
/// <param name="Text">What to get.</param>
/// <param name="AddedAt">When it went on the list.</param>
/// <param name="GotAt">When it was ticked off; null while it's still to get.</param>
/// <param name="AddedBy">Who put it on the household's list, if someone else did.</param>
/// <param name="OnlyYou">They share a list with their household, and this isn't on it: the others don't see it.</param>
public sealed record ShoppingItemView(Guid Id, string Text, DateTimeOffset AddedAt, DateTimeOffset? GotAt, string? AddedBy = null, bool OnlyYou = false)
{
    /// <param name="item">The item.</param>
    /// <param name="viewer">Who's looking, if they're in a household.</param>
    public static ShoppingItemView From(ShoppingItem item, HouseholdMember? viewer) => new(
        item.Id, item.Text, item.AddedAt, item.GotAt,
        string.Equals(item.AddedBy, viewer?.Name, StringComparison.OrdinalIgnoreCase) ? null : item.AddedBy,
        viewer is not null && item.HouseholdId is null);
}

/// <summary>The shopping list as it is now, to every open tab and app, whenever it changes.</summary>
/// <param name="Items">Still to get first, oldest first; then what's been got.</param>
public sealed record ShoppingEvent(IReadOnlyList<ShoppingItemView> Items);

/// <param name="Text">What to get.</param>
public sealed record ShoppingItemRequest(string? Text);

/// <param name="Got">Ticked off, or not.</param>
public sealed record ShoppingTickRequest(bool Got);

/// <summary>
/// The shopping list: what the shopping_list tool, the website and the app all change, each change sent
/// to every open client as a <see cref="ShoppingEvent"/>. People in a household have one between them
/// (BACKLOG item 46): what any of them adds is on it, unless they say it's just for them - a present.
/// What someone had on their own list before stays only theirs until they share it, or add it again.
/// </summary>
public sealed class ShoppingList(IDbContextFactory<FamiliarDbContext> db, ConversationHub hub, TimeProvider clock)
{
    /// <summary>Everything the account sees: the household's list, and its own.</summary>
    public async Task<IReadOnlyList<ShoppingItem>> ListAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return Ordered(await Seen(context, accountId).AsNoTracking().ToListAsync(ct));
    }

    public async Task<IReadOnlyList<ShoppingItemView>> ViewAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        return [.. Ordered(await Seen(context, accountId).AsNoTracking().ToListAsync(ct)).Select(i => ShoppingItemView.From(i, me))];
    }

    private static IQueryable<ShoppingItem> Seen(FamiliarDbContext context, Guid accountId) =>
        context.ShoppingItems.Where(i => i.AccountId == accountId
            || context.HouseholdMembers.Any(m => m.AccountId == accountId && m.HouseholdId == i.HouseholdId));

    private static Task<HouseholdMember?> MemberAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct) =>
        context.HouseholdMembers.AsNoTracking().FirstOrDefaultAsync(m => m.AccountId == accountId, ct);

    private static void Share(ShoppingItem item, HouseholdMember by) =>
        (item.AccountId, item.HouseholdId, item.AddedBy) = (null, by.HouseholdId, by.Name);

    /// <summary>
    /// Puts things on the list: what's there already, still to get, isn't added twice; what was
    /// ticked off goes back to get. On the household's list, for someone in one, unless it's
    /// <paramref name="justTheirs"/>.
    /// </summary>
    public async Task<(IReadOnlyList<string> Added, IReadOnlyList<string> Already)> AddAsync(
        Guid accountId, IEnumerable<string> texts, CancellationToken ct, bool justTheirs = false)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        var sharing = me is not null && !justTheirs;

        // The household's first, so what's on both is found there. Kept to themself, only their own counts.
        var items = (await Seen(context, accountId).ToListAsync(ct))
            .Where(i => !justTheirs || i.HouseholdId is null)
            .OrderBy(i => i.HouseholdId is null)
            .ToList();
        var added = new List<string>();
        var already = new List<string>();
        foreach (var text in texts.Select(Clean).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (items.FirstOrDefault(i => Same(i.Text, text)) is { } existing)
            {
                var share = sharing && existing.HouseholdId is null;
                if (share)
                {
                    Share(existing, me!);
                }

                if (existing.GotAt is null && !share)
                {
                    already.Add(existing.Text);
                    continue;
                }

                existing.GotAt = null;
                added.Add(existing.Text);
                continue;
            }

            if (items.Count(i => i.HouseholdId is not null == sharing) >= ShoppingItem.MaxPerList)
            {
                break;
            }

            var item = new ShoppingItem { AccountId = accountId, Text = text, AddedAt = clock.GetUtcNow() };
            if (sharing)
            {
                Share(item, me!);
            }

            context.ShoppingItems.Add(item);
            items.Add(item);
            added.Add(text);
        }

        await context.SaveChangesAsync(ct);
        await PublishAsync(accountId, ct);
        return (added, already);
    }

    /// <summary>Ticks off what's said ("the milk"), or puts it back: the items matched, and what matched nothing.</summary>
    public Task<(IReadOnlyList<string> Done, IReadOnlyList<string> NotFound)> TickAsync(Guid accountId, IEnumerable<string> said, bool got, CancellationToken ct) =>
        ChangeAsync(accountId, said, (context, item) => item.GotAt = got ? clock.GetUtcNow() : null, ct);

    /// <summary>Takes what's said off the list altogether.</summary>
    public Task<(IReadOnlyList<string> Done, IReadOnlyList<string> NotFound)> RemoveAsync(Guid accountId, IEnumerable<string> said, CancellationToken ct) =>
        ChangeAsync(accountId, said, (context, item) => context.ShoppingItems.Remove(item), ct);

    /// <summary>Empties the list - or only what's been ticked off.</summary>
    public async Task<int> ClearAsync(Guid accountId, bool everything, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var cleared = await Seen(context, accountId)
            .Where(i => everything || i.GotAt != null)
            .ExecuteDeleteAsync(ct);
        await PublishAsync(accountId, ct);
        return cleared;
    }

    /// <summary>One item, ticked or not, by id (the website and the app).</summary>
    public async Task<ShoppingItemView?> SetGotAsync(Guid accountId, Guid id, bool got, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        if (await Seen(context, accountId).FirstOrDefaultAsync(i => i.Id == id, ct) is not { } item)
        {
            return null;
        }

        item.GotAt = got ? item.GotAt ?? clock.GetUtcNow() : null;
        await context.SaveChangesAsync(ct);
        await PublishAsync(accountId, ct);
        return ShoppingItemView.From(item, await MemberAsync(context, accountId, ct));
    }

    /// <summary>
    /// Puts one thing only they see on the household's list; false if there's no such thing, or no
    /// household. One at a time, never all: a present is among them.
    /// </summary>
    public async Task<bool> ShareAsync(Guid accountId, Guid id, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        if (await MemberAsync(context, accountId, ct) is not { } me
            || await context.ShoppingItems.FirstOrDefaultAsync(i => i.Id == id && i.AccountId == accountId, ct) is not { } item)
        {
            return false;
        }

        Share(item, me);
        await context.SaveChangesAsync(ct);
        await PublishAsync(accountId, ct);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid accountId, Guid id, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var deleted = await Seen(context, accountId).Where(i => i.Id == id).ExecuteDeleteAsync(ct) > 0;
        if (deleted)
        {
            await PublishAsync(accountId, ct);
        }

        return deleted;
    }

    /// <summary>
    /// The items <paramref name="said"/> means: the same thing ("Milk" for "milk", "battery" for
    /// "batteries"), or, failing that, the one item that contains it or that it contains ("the
    /// semi-skimmed milk" for "milk").
    /// </summary>
    internal static IReadOnlyList<ShoppingItem> Matching(IReadOnlyList<ShoppingItem> items, string said)
    {
        var same = items.Where(i => Same(i.Text, said)).ToList();
        if (same.Count > 0)
        {
            return same;
        }

        var key = Key(said);
        var near = items.Where(i => Key(i.Text).Contains(key, StringComparison.Ordinal) || key.Contains(Key(i.Text), StringComparison.Ordinal)).ToList();
        return near.Count == 1 ? near : [];
    }

    private async Task<(IReadOnlyList<string> Done, IReadOnlyList<string> NotFound)> ChangeAsync(
        Guid accountId, IEnumerable<string> said, Action<FamiliarDbContext, ShoppingItem> change, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var items = await Seen(context, accountId).ToListAsync(ct);
        var done = new List<string>();
        var notFound = new List<string>();
        foreach (var text in said.Select(Clean).Where(t => t.Length > 0))
        {
            var matched = Matching(items, text);
            if (matched.Count == 0)
            {
                notFound.Add(text);
                continue;
            }

            foreach (var item in matched)
            {
                change(context, item);
                done.Add(item.Text);
            }
        }

        await context.SaveChangesAsync(ct);
        if (done.Count > 0)
        {
            await PublishAsync(accountId, ct);
        }

        return (done, notFound);
    }

    /// <summary>The list as each person who shares it sees it, wherever they have it open: it's a trip round the shop for two.</summary>
    public async Task PublishAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var sharing = await context.HouseholdMembers
            .Where(m => context.HouseholdMembers.Any(me => me.AccountId == accountId && me.HouseholdId == m.HouseholdId))
            .Select(m => m.AccountId)
            .ToListAsync(ct);
        foreach (var id in sharing.Count > 0 ? sharing : [accountId])
        {
            hub.For(id).Publish(EventTypes.Shopping, new ShoppingEvent(await ViewAsync(id, ct)));
        }
    }

    private static List<ShoppingItem> Ordered(List<ShoppingItem> items) =>
        [.. items.Where(i => i.GotAt is null).OrderBy(i => i.AddedAt), .. items.Where(i => i.GotAt is not null).OrderBy(i => i.GotAt)];

    private static string Clean(string text)
    {
        var cleaned = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
        return cleaned.Length > ShoppingItem.MaxText ? cleaned[..ShoppingItem.MaxText] : cleaned;
    }

    private static bool Same(string a, string b) => Key(a) == Key(b);

    /// <summary>"Some AA Batteries" and "aa battery" alike: lower case, no "a"/"the"/"some", no plural s.</summary>
    private static string Key(string text)
    {
        var words = text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && words[0] is "a" or "an" or "the" or "some" or "more")
        {
            words.RemoveAt(0);
        }

        var key = string.Join(' ', words);
        return key.EndsWith("ies", StringComparison.Ordinal) ? key[..^3] + "y"
            : key.EndsWith("es", StringComparison.Ordinal) && key.Length > 4 && key[^3] is 's' or 'x' or 'h' ? key[..^2]
            : key.EndsWith('s') && !key.EndsWith("ss", StringComparison.Ordinal) && key.Length > 3 ? key[..^1]
            : key;
    }
}

/// <summary>The shopping list, for the website and the app.</summary>
public static class ShoppingEndpoints
{
    public static void MapShoppingEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/shopping").RequireAuthorization();

        group.MapGet("/", async (HttpContext http, ShoppingList list, CancellationToken ct) =>
            await list.ViewAsync(http.User.AccountId()!.Value, ct));

        group.MapPost("/", async (ShoppingItemRequest request, HttpContext http, ShoppingList list, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Trim().Length > ShoppingItem.MaxText)
            {
                return AuthEndpoints.Error(StatusCodes.Status400BadRequest, $"An item is 1-{ShoppingItem.MaxText} characters.");
            }

            var accountId = http.User.AccountId()!.Value;
            await list.AddAsync(accountId, [request.Text], ct);
            return Results.Ok(await list.ViewAsync(accountId, ct));
        });

        group.MapPut("/{id:guid}", async (Guid id, ShoppingTickRequest request, HttpContext http, ShoppingList list, CancellationToken ct) =>
            await list.SetGotAsync(http.User.AccountId()!.Value, id, request.Got, ct) is { } item
                ? Results.Ok(item)
                : Results.NotFound());

        // From their own list onto the household's.
        group.MapPost("/{id:guid}/share", async (Guid id, HttpContext http, ShoppingList list, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            return await list.ShareAsync(accountId, id, ct) ? Results.Ok(await list.ViewAsync(accountId, ct)) : Results.NotFound();
        });

        group.MapDelete("/{id:guid}", async (Guid id, HttpContext http, ShoppingList list, CancellationToken ct) =>
            await list.DeleteAsync(http.User.AccountId()!.Value, id, ct) ? Results.NoContent() : Results.NotFound());

        // ?everything=true empties the list; otherwise only what's been ticked off goes.
        group.MapDelete("/", async (bool? everything, HttpContext http, ShoppingList list, CancellationToken ct) =>
        {
            await list.ClearAsync(http.User.AccountId()!.Value, everything == true, ct);
            return Results.NoContent();
        });
    }
}

/// <summary>
/// shopping_list: the list by voice - "add milk and batteries", "what's on the shopping list?", "I
/// got the milk", "take the bread off", "clear the list". One tool rather than five: every tool's
/// description is in every prompt.
/// </summary>
public sealed class ShoppingListTool(ShoppingList list) : ITool, IRiskPerCall, IHouseholdTool
{
    private static readonly string[] Actions = ["add", "show", "got", "remove", "clear"];

    public ToolDefinition Definition { get; } = new(
        "shopping_list",
        $"The user's shopping list. {What}",
        ToolSchema.Object(["action"], Parameters()),
        ToolRisk.WriteOwn);

    private const string What =
        "add: put things on it. show: what's on it. got: tick things off, as they get them. " +
        "remove: take things off that they don't need after all. clear: empty it (only what's been got, unless they say " +
        "the whole list). One thing per item, as they said it.";

    private static (string Name, JsonObject Schema)[] Parameters() =>
    [
        ("action", ToolSchema.Enum("What to do.", Actions)),
        ("items", ToolSchema.StringList("The things, one each: [\"milk\", \"AA batteries\"]. For add, got and remove.")),
        ("everything", ToolSchema.Boolean("clear: the whole list, not only what's been got.")),
    ];

    /// <summary>As someone in a household is offered it: one list between them, and a way to keep a present off it.</summary>
    public ToolDefinition ForHousehold(IReadOnlyList<string> names) => new(
        "shopping_list",
        $"The shopping list the user shares with everyone in their household. {What}",
        ToolSchema.Object(["action"],
        [
            .. Parameters(),
            ("just_for_user", ToolSchema.Boolean("add: true only if they ask for it to be kept to themselves, or off the shared list, like a present. The others then don't see it.")),
        ]),
        ToolRisk.WriteOwn);

    public ToolRisk RiskOf(JsonObject arguments) => ToolArgs.String(arguments, "action") == "show" ? ToolRisk.Read : ToolRisk.WriteOwn;

    public string Describe(JsonObject arguments) => $"Shopping list: {ToolArgs.String(arguments, "action")} {string.Join(", ", ToolArgs.Strings(arguments, "items"))}".Trim();

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        var items = ToolArgs.Strings(arguments, "items");
        switch (ToolArgs.String(arguments, "action")?.Trim().ToLowerInvariant())
        {
            case "add":
                if (items.Count == 0)
                {
                    return ToolResult.Failure("Say what to put on the list.");
                }

                var (added, already) = await list.AddAsync(context.AccountId, items, ct, ToolArgs.Bool(arguments, "just_for_user") == true);
                return ToolResult.Success(
                    new JsonObject { ["ok"] = true, ["added"] = Json(added), ["already_on_it"] = Json(already) },
                    added.Count > 0 ? $"Added {string.Join(", ", added)}" : "Already on the list");

            case "got":
            case "remove":
                if (items.Count == 0)
                {
                    return ToolResult.Failure("Say which things.");
                }

                var got = ToolArgs.String(arguments, "action")!.Trim().Equals("got", StringComparison.OrdinalIgnoreCase);
                var (done, notFound) = got
                    ? await list.TickAsync(context.AccountId, items, true, ct)
                    : await list.RemoveAsync(context.AccountId, items, ct);
                var result = new JsonObject { ["ok"] = done.Count > 0, [got ? "ticked_off" : "removed"] = Json(done) };
                if (notFound.Count > 0)
                {
                    result["not_on_the_list"] = Json(notFound);
                    result["on_the_list"] = Json([.. (await list.ListAsync(context.AccountId, ct)).Where(i => i.GotAt is null).Select(i => i.Text)]);
                }

                return ToolResult.Success(result, done.Count > 0 ? $"{(got ? "Got" : "Removed")} {string.Join(", ", done)}" : "Not on the list");

            case "clear":
                var everything = ToolArgs.Bool(arguments, "everything") == true;
                var cleared = await list.ClearAsync(context.AccountId, everything, ct);
                return ToolResult.Success(new JsonObject { ["ok"] = true, ["cleared"] = cleared, ["everything"] = everything },
                    everything ? "Cleared the shopping list" : "Cleared what's been got");

            case "show":
                var all = await list.ListAsync(context.AccountId, ct);
                var toGet = all.Where(i => i.GotAt is null).Select(i => i.Text).ToList();
                var shown = new JsonObject { ["ok"] = true, ["to_get"] = Json(toGet), ["already_got"] = Json([.. all.Where(i => i.GotAt is not null).Select(i => i.Text)]) };
                var onlyTheirs = (await list.ViewAsync(context.AccountId, ct)).Where(i => i.OnlyYou && i.GotAt is null).Select(i => i.Text).ToList();
                if (onlyTheirs.Count > 0)
                {
                    shown["the_household_doesnt_see"] = Json(onlyTheirs);
                }

                return ToolResult.Success(
                    shown,
                    toGet.Count == 0 ? "Shopping list: empty" : $"Shopping list: {toGet.Count} to get");

            default:
                return ToolResult.Failure("Say what to do with the list: add, show, got, remove or clear.");
        }
    }

    private static JsonArray Json(IEnumerable<string> texts) => new([.. texts.Select(t => (JsonNode)JsonValue.Create(t))]);
}
