using System.Text.RegularExpressions;
using Familiar.Domain.Households;
using Familiar.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Familiar.Server.Households;

/// <param name="AccountId">Who.</param>
/// <param name="Name">What the household calls them.</param>
/// <param name="JoinedAt">When they joined.</param>
/// <param name="You">It's the person asking.</param>
/// <param name="CanRemove">The person asking can take them out of it (themselves, or anyone if they've been in it longest).</param>
/// <param name="Home">Theirs is the home's account, which its speakers belong to.</param>
public sealed record HouseholdMemberView(Guid AccountId, string Name, DateTimeOffset JoinedAt, bool You, bool CanRemove, bool? Home = null);

/// <param name="Id">The invitation.</param>
/// <param name="Username">Who was asked.</param>
/// <param name="InvitedBy">Who asked them.</param>
/// <param name="CreatedAt">When.</param>
public sealed record HouseholdInvitedView(Guid Id, string Username, string InvitedBy, DateTimeOffset CreatedAt);

/// <param name="Id">The household.</param>
/// <param name="Name">What it's called.</param>
/// <param name="Members">Who's in it, longest first.</param>
/// <param name="Invited">Who's been asked and hasn't answered.</param>
public sealed record HouseholdDetailView(Guid Id, string Name, IReadOnlyList<HouseholdMemberView> Members, IReadOnlyList<HouseholdInvitedView> Invited);

/// <summary>An invitation to join a household, as the person asked sees it.</summary>
/// <param name="Id">Answer with this.</param>
/// <param name="Household">What it's called.</param>
/// <param name="InvitedBy">Who asked.</param>
/// <param name="CreatedAt">When.</param>
public sealed record HouseholdInvitationView(Guid Id, string Household, string InvitedBy, DateTimeOffset CreatedAt);

/// <param name="Household">The one they're in, if any.</param>
/// <param name="Invitations">The ones they've been asked to join.</param>
/// <param name="SuggestedName">What to call them in one, to start from: their nickname, or their username.</param>
public sealed record HouseholdView(HouseholdDetailView? Household, IReadOnlyList<HouseholdInvitationView> Invitations, string SuggestedName);

/// <summary>Something couldn't be done, and why, to show.</summary>
public sealed class HouseholdException(string message) : Exception(message);

/// <param name="Id">The message, and the reply that says it.</param>
/// <param name="From">Who it's from.</param>
/// <param name="Text">What it says.</param>
/// <param name="SentAt">When it was sent.</param>
public sealed record WaitingMessage(Guid Id, string From, string Text, DateTimeOffset SentAt);

/// <summary>
/// Households and the messages between their members (BACKLOG item 46). Only this and the database:
/// saying a message in the recipient's conversation is <see cref="HouseholdDelivery"/>'s.
/// </summary>
public sealed partial class HouseholdStore(IDbContextFactory<FamiliarDbContext> db, TimeProvider clock)
{
    /// <summary>Who a message to all the others is to.</summary>
    public const string Everyone = "everyone";

    /// <summary>One person's most in an hour, each recipient counted: plenty for a family, not for a loop.</summary>
    public const int MaxPerHour = 60;

    /// <summary>A message that couldn't be said or shown for this long has missed its moment.</summary>
    internal static readonly TimeSpan Late = TimeSpan.FromDays(2);

    /// <summary>
    /// How long a message is kept here once it's in the recipient's conversation, which keeps it as it
    /// keeps everything else: as long as its words may still be in a prompt as someone else's.
    /// </summary>
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    private readonly SemaphoreSlim _sent = new(0, 1);

    public async Task<HouseholdView> ViewAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var invitations = await (
            from i in context.HouseholdInvitations.AsNoTracking()
            join h in context.Households on i.HouseholdId equals h.Id
            where i.AccountId == accountId
            orderby i.CreatedAt
            select new HouseholdInvitationView(i.Id, h.Name, i.InvitedBy, i.CreatedAt)).ToListAsync(ct);

        var me = await context.HouseholdMembers.AsNoTracking().FirstOrDefaultAsync(m => m.AccountId == accountId, ct);
        HouseholdDetailView? detail = null;
        if (me is not null)
        {
            var household = await context.Households.AsNoTracking().FirstAsync(h => h.Id == me.HouseholdId, ct);
            var members = await MembersOf(context, me.HouseholdId).ToListAsync(ct);
            var invited = await (
                from i in context.HouseholdInvitations.AsNoTracking()
                join a in context.Accounts on i.AccountId equals a.Id
                where i.HouseholdId == me.HouseholdId
                orderby i.CreatedAt
                select new HouseholdInvitedView(i.Id, a.Username, i.InvitedBy, i.CreatedAt)).ToListAsync(ct);
            var longest = members[0].AccountId == accountId;
            detail = new HouseholdDetailView(
                household.Id, household.Name,
                [.. members.Select(m => new HouseholdMemberView(m.AccountId, m.Name, m.JoinedAt, m.AccountId == accountId, longest || m.AccountId == accountId, m.AccountId == household.HomeAccountId))],
                invited);
        }

        var username = await context.Accounts.Where(a => a.Id == accountId).Select(a => a.Username).FirstAsync(ct);
        var nickname = await context.FamiliarProfiles.Where(p => p.AccountId == accountId).Select(p => p.UserNickname).FirstOrDefaultAsync(ct);
        return new HouseholdView(detail, invitations, IsName(nickname?.Trim() ?? "") ? nickname!.Trim() : username.Length <= HouseholdMember.MaxName ? username : username[..HouseholdMember.MaxName]);
    }

    public async Task CreateAsync(Guid accountId, string? name, string? yourName, CancellationToken ct)
    {
        var household = new Household { Name = HouseholdName(name), CreatedAt = clock.GetUtcNow() };
        var member = new HouseholdMember { AccountId = accountId, HouseholdId = household.Id, Name = MemberName(yourName), JoinedAt = clock.GetUtcNow() };
        await using var context = await db.CreateDbContextAsync(ct);
        await NotInOneAsync(context, accountId, ct);
        context.Households.Add(household);
        context.HouseholdMembers.Add(member);
        await SaveAsync(context, "You're in a household already.", ct);
    }

    public async Task RenameAsync(Guid accountId, string? name, CancellationToken ct)
    {
        var wanted = HouseholdName(name);
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        (await context.Households.FirstAsync(h => h.Id == me.HouseholdId, ct)).Name = wanted;
        await context.SaveChangesAsync(ct);
    }

    /// <summary>What the others call them.</summary>
    public async Task RenameMeAsync(Guid accountId, string? name, CancellationToken ct)
    {
        var wanted = MemberName(name);
        await using var context = await db.CreateDbContextAsync(ct);
        (await MemberAsync(context, accountId, ct)).Name = wanted;
        await SaveAsync(context, Taken(wanted), ct);
    }

    /// <summary>
    /// Makes their own account the home's, or stops it being. Only ever their own: it lets everyone in
    /// the household look after its speakers.
    /// </summary>
    public async Task BeHomeAsync(Guid accountId, bool home, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        if (await context.Households
            .Where(h => h.Id == me.HouseholdId && (h.HomeAccountId == null || h.HomeAccountId == accountId
                || !context.HouseholdMembers.Any(m => m.AccountId == h.HomeAccountId && m.HouseholdId == h.Id)))
            .ExecuteUpdateAsync(h => h.SetProperty(x => x.HomeAccountId, home ? accountId : null), ct) == 0)
        {
            throw new HouseholdException("Someone else's is the home's account. They'd have to give that up first.");
        }
    }

    public async Task InviteAsync(Guid accountId, string? username, CancellationToken ct)
    {
        var wanted = username?.Trim() ?? "";
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        if (await context.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Username == wanted && !a.IsDisabled, ct) is not { } account)
        {
            throw new HouseholdException("There's no account with that username here. They need one of their own first.");
        }

        if (await context.HouseholdMembers.AsNoTracking().FirstOrDefaultAsync(m => m.AccountId == account.Id, ct) is { } member)
        {
            throw new HouseholdException(member.HouseholdId == me.HouseholdId ? "They're in this household already." : "They're in another household. They'd have to leave it first.");
        }

        var size = await context.HouseholdMembers.CountAsync(m => m.HouseholdId == me.HouseholdId, ct)
            + await context.HouseholdInvitations.CountAsync(i => i.HouseholdId == me.HouseholdId, ct);
        if (size >= Household.MaxMembers)
        {
            throw new HouseholdException($"A household can have {Household.MaxMembers} people.");
        }

        context.HouseholdInvitations.Add(new HouseholdInvitation
        {
            HouseholdId = me.HouseholdId,
            AccountId = account.Id,
            InvitedBy = me.Name,
            CreatedAt = clock.GetUtcNow(),
        });
        await SaveAsync(context, "They've been asked already.", ct);
    }

    /// <summary>The person asked says yes.</summary>
    public async Task<bool> AcceptAsync(Guid accountId, Guid invitationId, string? yourName, CancellationToken ct)
    {
        var name = MemberName(yourName);
        await using var context = await db.CreateDbContextAsync(ct);
        if (await context.HouseholdInvitations.FirstOrDefaultAsync(i => i.Id == invitationId && i.AccountId == accountId, ct) is not { } invitation)
        {
            return false;
        }

        await NotInOneAsync(context, accountId, ct);
        context.HouseholdMembers.Add(new HouseholdMember { AccountId = accountId, HouseholdId = invitation.HouseholdId, Name = name, JoinedAt = clock.GetUtcNow() });
        context.HouseholdInvitations.Remove(invitation);
        await SaveAsync(context, Taken(name), ct);
        return true;
    }

    /// <summary>The person asked says no, or someone in the household takes it back.</summary>
    public async Task<bool> WithdrawAsync(Guid accountId, Guid invitationId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdInvitations
            .Where(i => i.Id == invitationId
                && (i.AccountId == accountId || context.HouseholdMembers.Any(m => m.AccountId == accountId && m.HouseholdId == i.HouseholdId)))
            .ExecuteDeleteAsync(ct) > 0;
    }

    /// <summary>Leaving, or being taken out by whoever's been in it longest. The last to leave ends it.</summary>
    public async Task<bool> RemoveAsync(Guid accountId, Guid memberId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var me = await MemberAsync(context, accountId, ct);
        var members = await MembersOf(context, me.HouseholdId).ToListAsync(ct);
        if (members.All(m => m.AccountId != memberId))
        {
            return false;
        }

        if (memberId != accountId && members[0].AccountId != accountId)
        {
            throw new HouseholdException($"Only {members[0].Name}, who's been in it longest, can do that.");
        }

        // The last to leave ends it, and keeps the shopping list: there's nobody else for it to belong to.
        if (members.Count == 1)
        {
            await context.ShoppingItems.Where(i => i.HouseholdId == me.HouseholdId).ExecuteUpdateAsync(
                i => i.SetProperty(x => x.AccountId, (Guid?)accountId).SetProperty(x => x.HouseholdId, (Guid?)null).SetProperty(x => x.AddedBy, (string?)null), ct);
        }

        await context.HouseholdMembers.Where(m => m.AccountId == memberId && m.HouseholdId == me.HouseholdId).ExecuteDeleteAsync(ct);
        await context.Households.Where(h => h.Id == me.HouseholdId && h.HomeAccountId == memberId)
            .ExecuteUpdateAsync(h => h.SetProperty(x => x.HomeAccountId, (Guid?)null), ct);
        await context.Households
            .Where(h => h.Id == me.HouseholdId && !context.HouseholdMembers.Any(m => m.HouseholdId == h.Id))
            .ExecuteDeleteAsync(ct);
        return true;
    }

    /// <summary>Everyone's names in the account's household, their own first; none if they aren't in one.</summary>
    public async Task<IReadOnlyList<string>> NamesAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdMembers
            .Where(m => context.HouseholdMembers.Any(me => me.AccountId == accountId && me.HouseholdId == m.HouseholdId))
            .OrderByDescending(m => m.AccountId == accountId).ThenBy(m => m.JoinedAt).ThenBy(m => m.AccountId)
            .Select(m => m.Name)
            .ToListAsync(ct);
    }

    /// <summary>The names of the others in the account's household who can be sent something, longest in it first.</summary>
    public async Task<IReadOnlyList<string>> OthersAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return [.. (await RecipientsAsync(context, accountId, ct)).Select(m => m.Name)];
    }

    /// <summary>Sends <paramref name="text"/> to one of the others, by name, or to <see cref="Everyone"/>. Who it went to.</summary>
    public async Task<IReadOnlyList<string>> SendAsync(Guid accountId, string to, string text, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var (me, recipients) = await ForAsync(context, accountId, to, ct);
        var now = clock.GetUtcNow();
        var hourAgo = now.AddHours(-1);
        if (await context.HouseholdMessages.CountAsync(m => m.FromAccountId == accountId && m.SentAt > hourAgo, ct) + recipients.Count > MaxPerHour)
        {
            throw new HouseholdException("That's too many messages in an hour. Try again later.");
        }

        context.HouseholdMessages.AddRange(recipients.Select(m => new HouseholdMessage
        {
            FromAccountId = accountId,
            FromName = me.Name,
            ToAccountId = m.AccountId,
            Text = text,
            SentAt = now,
        }));
        await context.SaveChangesAsync(ct);
        Poke();
        return [.. recipients.Select(m => m.Name)];
    }

    /// <summary>
    /// Who <paramref name="to"/> means among the others in the household - one of them by name, or
    /// <see cref="Everyone"/> - and who's asking.
    /// </summary>
    public async Task<(HouseholdMember Me, IReadOnlyList<HouseholdMember> Others)> ForAsync(Guid accountId, string to, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await ForAsync(context, accountId, to, ct);
    }

    private static async Task<(HouseholdMember Me, IReadOnlyList<HouseholdMember> Others)> ForAsync(
        FamiliarDbContext context, Guid accountId, string to, CancellationToken ct)
    {
        var me = await MemberAsync(context, accountId, ct);
        var others = await RecipientsAsync(context, accountId, ct);
        var wanted = to.Trim();
        IReadOnlyList<HouseholdMember> meant = IsEveryone(wanted)
            ? others
            : [.. others.Where(m => string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase))];
        return meant.Count > 0
            ? (me, meant)
            : throw new HouseholdException(others.Count == 0
                ? "There's nobody else in their household."
                : $"There's no {wanted} in their household, only {string.Join(", ", others.Select(m => m.Name))}.");
    }

    /// <summary>Who has a message waiting to be said.</summary>
    public async Task<IReadOnlyList<Guid>> WaitingForAsync(CancellationToken ct)
    {
        var since = clock.GetUtcNow() - Late;
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdMessages.Where(m => m.DeliveredAt == null && m.SentAt > since).Select(m => m.ToAccountId).Distinct().ToListAsync(ct);
    }

    /// <summary>The messages waiting to be said to someone, in the order they were sent.</summary>
    public async Task<IReadOnlyList<WaitingMessage>> WaitingAsync(Guid accountId, CancellationToken ct)
    {
        var since = clock.GetUtcNow() - Late;
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.HouseholdMessages.AsNoTracking()
            .Where(m => m.ToAccountId == accountId && m.DeliveredAt == null && m.SentAt > since)
            .OrderBy(m => m.SentAt).ThenBy(m => m.Id)
            .Select(m => new WaitingMessage(m.Id, m.FromName, m.Text, m.SentAt))
            .ToListAsync(ct);
    }

    /// <summary>It's been given to their familiar to say. <paramref name="heard"/>: with somewhere open to hear it.</summary>
    public async Task DeliveredAsync(Guid messageId, bool heard, CancellationToken ct)
    {
        DateTimeOffset? now = clock.GetUtcNow();
        await using var context = await db.CreateDbContextAsync(ct);
        await context.HouseholdMessages.Where(m => m.Id == messageId)
            .ExecuteUpdateAsync(m => m.SetProperty(x => x.DeliveredAt, now).SetProperty(x => x.NotifiedAt, x => heard ? now : x.NotifiedAt), ct);
    }

    /// <summary>
    /// The messages to show as notifications: the last few minutes' (a client knows which it has
    /// shown), and any that nobody has heard or been told of yet - a phone that was off all afternoon.
    /// </summary>
    public async Task<IReadOnlyList<WaitingMessage>> ToNotifyAsync(Guid accountId, TimeSpan recent, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var (since, late) = (now - recent, now - Late);
        await using var context = await db.CreateDbContextAsync(ct);
        var messages = await context.HouseholdMessages
            .Where(m => m.ToAccountId == accountId && (m.SentAt >= since || (m.NotifiedAt == null && m.SentAt >= late)))
            .OrderBy(m => m.SentAt).ThenBy(m => m.Id)
            .ToListAsync(ct);
        foreach (var message in messages)
        {
            message.NotifiedAt ??= now;
        }

        await context.SaveChangesAsync(ct);
        return [.. messages.Select(m => new WaitingMessage(m.Id, m.FromName, m.Text, m.SentAt))];
    }

    public async Task ForgetOldAsync(CancellationToken ct)
    {
        var before = clock.GetUtcNow() - Kept;
        await using var context = await db.CreateDbContextAsync(ct);
        await context.HouseholdMessages.Where(m => m.SentAt < before).ExecuteDeleteAsync(ct);
    }

    /// <summary>Waits until something's sent, or for <paramref name="most"/>.</summary>
    internal Task WaitAsync(TimeSpan most, CancellationToken ct) => _sent.WaitAsync(most, ct);

    /// <summary>Something may be waiting to be said.</summary>
    internal void Poke()
    {
        try
        {
            _sent.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already poked, and one is enough: everything waiting is looked for.
        }
    }

    /// <summary>
    /// Who the model's <paramref name="to"/> is, going by what the user said. "Tell the family" went
    /// only to the home's account ("Home", "Household Computer"), its name being the nearest, and the
    /// others weren't told though they'd been said to be. So that's everyone, unless they also said
    /// the name it gave.
    /// </summary>
    internal static string Meant(string to, string? asked)
    {
        var name = Regex.Escape(to.Trim());

        // Its whole name first: "the household computer" isn't the household.
        var rest = name.Contains(@"\ ", StringComparison.Ordinal)
            ? Regex.Replace(asked ?? "", $@"(?<!\w){name}(?!\w)", "\u0001", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            : asked ?? "";
        if (rest.Contains('\u0001', StringComparison.Ordinal) || !TheFamily().IsMatch(rest))
        {
            return to;
        }

        return Regex.IsMatch(TheFamily().Replace(rest, " "), $@"(?<!\w){name}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? to : Everyone;
    }

    internal static bool IsEveryone(string name) => EveryoneWords().IsMatch(name.Trim());

    private static IQueryable<HouseholdMember> MembersOf(FamiliarDbContext context, Guid householdId) =>
        context.HouseholdMembers.AsNoTracking().Where(m => m.HouseholdId == householdId).OrderBy(m => m.JoinedAt).ThenBy(m => m.AccountId);

    private static async Task<IReadOnlyList<HouseholdMember>> RecipientsAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct) =>
        await context.HouseholdMembers.AsNoTracking()
            .Where(m => m.AccountId != accountId
                && context.HouseholdMembers.Any(me => me.AccountId == accountId && me.HouseholdId == m.HouseholdId)
                && context.Accounts.Any(a => a.Id == m.AccountId && !a.IsDisabled))
            .OrderBy(m => m.JoinedAt).ThenBy(m => m.AccountId)
            .ToListAsync(ct);

    private static async Task<HouseholdMember> MemberAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct) =>
        await context.HouseholdMembers.FirstOrDefaultAsync(m => m.AccountId == accountId, ct)
        ?? throw new HouseholdException("You're not in a household.");

    private static async Task NotInOneAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct)
    {
        if (await context.HouseholdMembers.AnyAsync(m => m.AccountId == accountId, ct))
        {
            throw new HouseholdException("You're in a household already. Leave it first.");
        }
    }

    /// <summary>Saves, with the database's own rules (one household each, one of each name) as the last word.</summary>
    private static async Task SaveAsync(FamiliarDbContext context, string clash, CancellationToken ct)
    {
        try
        {
            await context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            throw new HouseholdException(clash);
        }
    }

    private static string Taken(string name) => $"Someone in the household is called {name} already.";

    private static string HouseholdName(string? name)
    {
        var cleaned = name?.Trim() ?? "";
        return cleaned.Length is > 0 and <= Household.MaxName && Names().IsMatch(cleaned)
            ? cleaned
            : throw new HouseholdException($"Give the household a name: up to {Household.MaxName} letters, numbers and spaces.");
    }

    private static string MemberName(string? name)
    {
        var cleaned = name?.Trim() ?? "";
        return IsName(cleaned)
            ? cleaned
            : throw new HouseholdException($"Say what the household calls you: up to {HouseholdMember.MaxName} letters, numbers and spaces, and not \"{Everyone}\".");
    }

    /// <summary>
    /// Plain names only: they're in the others' prompts, as who their familiar can message, so one
    /// can't be long enough or odd enough to be an instruction.
    /// </summary>
    private static bool IsName(string name) => name.Length is > 0 and <= HouseholdMember.MaxName && Names().IsMatch(name) && !IsEveryone(name);

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{M}\p{N} .'’_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Names();

    [GeneratedRegex(@"^(everyone|everybody|all|all of them|the family|the household)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EveryoneWords();

    /// <summary>The lot of them, as who's being told: "tell the family", "a message to our household", not "the family calendar".</summary>
    [GeneratedRegex(@"\b(tell|let|ask|remind|warn|message|inform|notify|to|for)\s+(all\s+)?(the|my|our)\s+(whole\s+|entire\s+)?(family|household)\b(?!\s+(calendar|list|shopping))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TheFamily();
}
