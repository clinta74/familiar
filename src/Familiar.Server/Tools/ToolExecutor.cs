using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Familiar.Agent.Tools;
using Familiar.Domain.Tools;
using Familiar.Persistence;
using Familiar.Server.Conversation;
using Microsoft.EntityFrameworkCore;

namespace Familiar.Server.Tools;

/// <summary>The familiar wants to do something outside Familiar and is asking first.</summary>
/// <param name="ReplyId">The reply it's part of.</param>
/// <param name="CallId">Answer with this.</param>
/// <param name="Tool">The tool's name.</param>
/// <param name="Description">What it will do, for the user to allow or not.</param>
/// <param name="ExpiresAt">After this it counts as declined.</param>
public sealed record ToolConfirmEvent(Guid ReplyId, string CallId, string Tool, string Description, DateTimeOffset ExpiresAt);

public sealed record ToolStartedEvent(Guid ReplyId, string CallId, string Tool);

public sealed record ToolFinishedEvent(Guid ReplyId, string CallId, string Tool, bool Ok, string? Summary);

/// <summary>Something the familiar did for a reply, as the chat shows it.</summary>
/// <param name="CallId">The call.</param>
/// <param name="Tool">The tool's name.</param>
/// <param name="Running">It's still at it.</param>
/// <param name="Ok">It worked.</param>
/// <param name="Summary">What it did: "Timer: pasta, 10 minutes".</param>
public sealed record ToolUseView(string CallId, string Tool, bool Running, bool Ok, string? Summary);

/// <summary>A confirmation request was answered (by any device), so the others can put theirs away.</summary>
public sealed record ToolConfirmedEvent(string CallId, bool Approved);

/// <summary>Where a tool was asked for.</summary>
public static class ToolContextPlace
{
    public static Place Place(this ToolContext context) => new(context.AccountId, context.Through?.SpeakerId);
}

/// <summary>
/// Confirmations in flight: a turn waits here while the user decides (PLAN.md §6.1). Answered from
/// any of the account's devices; unanswered within <see cref="Timeout"/> means no.
/// </summary>
public sealed partial class ToolConfirmations(ConversationHub hub, TimeProvider clock)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<(Guid Account, string CallId), (Place Place, TaskCompletionSource<bool> Answer)> _pending = new();

    public async Task<bool> AskAsync(ToolContext context, ToolCall call, string description, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var key = (context.AccountId, call.Id);
        var place = context.Place();
        _pending[key] = (place, answer);

        var channel = hub.For(place);
        channel.Publish(EventTypes.ToolConfirm,
            new ToolConfirmEvent(context.ReplyId, call.Id, call.Name, description, clock.GetUtcNow() + Timeout));

        try
        {
            return await answer.Task.WaitAsync(Timeout, clock, ct);
        }
        catch (TimeoutException)
        {
            channel.Publish(EventTypes.ToolConfirmed, new ToolConfirmedEvent(call.Id, false));
            return false;
        }
        finally
        {
            _pending.TryRemove(key, out _);
        }
    }

    /// <summary>The question waiting for an answer here, the newest if more than one; null if none.</summary>
    public string? Waiting(Place place) =>
        _pending.Where(p => p.Value.Place == place).Select(p => p.Key.CallId).Order(StringComparer.Ordinal).LastOrDefault();

    /// <summary>
    /// A plain yes or no, said or typed while a question waits (BACKLOG item 44): the answer, as if
    /// Allow or Don't was pressed. Null for anything else, which is a new message as usual.
    /// </summary>
    public static bool? Said(string text) =>
        Devices.TextDrafts.IsYes(text) ? true : No().IsMatch(text.Trim()) ? false : null;

    [System.Text.RegularExpressions.GeneratedRegex(@"^(no|nope|nah|no thanks|no thank you|don't|do not|don't do it|cancel|cancel it|never mind|nevermind|not now|leave it|stop)([\s,!.]+(no|thanks|thank you|don't|cancel it|never mind))*[\s!.]*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex No();

    /// <summary>False when there's no such question waiting (already answered, or expired).</summary>
    public bool Answer(Guid accountId, string callId, bool approve)
    {
        if (!_pending.TryRemove((accountId, callId), out var asked))
        {
            return false;
        }

        asked.Answer.TrySetResult(approve);
        hub.For(asked.Place).Publish(EventTypes.ToolConfirmed, new ToolConfirmedEvent(callId, approve));
        return true;
    }
}

/// <summary>
/// Runs the familiar's tools for a turn: looks the tool up, asks the user first if it reaches outside
/// Familiar, turns failures into something the model can explain, and records every call.
/// </summary>
public sealed partial class ToolExecutor(
    IEnumerable<ITool> tools,
    ToolConfirmations confirmations,
    IDbContextFactory<FamiliarDbContext> db,
    Hooks.WebhookDispatcher webhooks,
    Hooks.McpTools mcp,
    Home.HomeAssistant home,
    Devices.DeviceTools devices,
    Households.HouseholdStore households,
    TimeProvider clock,
    ILogger<ToolExecutor> logger) : IToolExecutor
{
    private readonly Dictionary<string, ITool> _tools = tools.ToDictionary(t => t.Definition.Name, StringComparer.Ordinal);

    /// <summary>
    /// Changes that go ahead without asking even when outside text is in the conversation (BACKLOG
    /// item 45): a timer, reminder or alarm, cancelling one, a calendar event, a text, and the home's
    /// lights and the like. Asked first after every look-up and picture, they were most of what the
    /// question was about - "what's the weather? … set a timer" asked - and the user chose not to be
    /// asked. A text is still read back and needs their own yes before the phone sends it itself
    /// (item 39); letting someone in is <see cref="ToolRisk.WriteExternal"/> and always asks.
    /// So does a message to someone they live with, which can't go anywhere else: answering one
    /// ("tell Sam I'm coming") would otherwise always ask, its words being someone else's.
    /// Remembering and forgetting still ask: words planted there would stay for good.
    /// </summary>
    public static readonly IReadOnlySet<string> GoAheadAfterOutsideText = new HashSet<string>(StringComparer.Ordinal)
    {
        "set_timer", "create_reminder", "cancel_scheduled", "create_event", "send_text", "home", Home.SetLightsTool.Name, Households.MessageHouseholdTool.Name,
    };

    /// <summary>At most this many look-ups a reply: enough to answer, not enough to go wandering.</summary>
    public const int MaxLookUpsPerReply = 3;

    /// <summary>The built-in tools, the same for everyone.</summary>
    public IReadOnlyList<ToolDefinition> BuiltIn => [.. _tools.Values.Select(t => t.Definition)];

    /// <summary>
    /// The built-in tools - the look-ups only for a user who's turned them on, the phone's only while
    /// a phone that can do them is connected (or a browser can say where it is, with look-ups on) -
    /// then their household's, Home Assistant and MCP tools. For someone in a household,
    /// the tools that do more there say so (<see cref="IHouseholdTool"/>).
    /// </summary>
    public async Task<IReadOnlyList<ToolDefinition>> DefinitionsAsync(ToolContext context, CancellationToken ct)
    {
        var inHousehold = await households.NamesAsync(context.AccountId, ct);
        return
        [
            .. _tools.Values
                .Where(t => t.Definition.Risk != ToolRisk.LookUp || context.LookUps)
                .Where(t => t is not Devices.IPhoneTool phone || devices.Find(context.AccountId, phone.Capability, context.From, browsers: context.LookUps) is not null)
                .Select(t => inHousehold.Count > 0 && t is IHouseholdTool shared ? shared.ForHousehold(inHousehold) : t.Definition),
            .. (await Households.MessageHouseholdTool.ForAsync(households, context.AccountId, ct)).Select(t => t.Definition),
            .. (await home.ToolsForAsync(context.AccountId, ct)).Select(t => t.Definition),
            .. (await mcp.OfferedAsync(context.AccountId, context.Asked, ct)).Select(t => t.Definition),
        ];
    }

    /// <summary>
    /// The tools that come from what the account has: others in its household, Home Assistant, and every MCP tool
    /// switched on (not only this turn's offer, which is chosen by what was asked).
    /// </summary>
    private async Task<IReadOnlyList<ITool>> AccountToolsAsync(Guid accountId, CancellationToken ct) =>
        [.. await Households.MessageHouseholdTool.ForAsync(households, accountId, ct), .. await home.ToolsForAsync(accountId, ct), .. await mcp.EnabledAsync(accountId, ct)];

    public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        var tool = _tools.GetValueOrDefault(call.Name)
            ?? (await AccountToolsAsync(context.AccountId, ct)).FirstOrDefault(t => t.Definition.Name == call.Name);
        if (tool is null)
        {
            logger.UnknownTool(call.Name);
            return ToolResult.Failure($"There's no tool called {call.Name}.");
        }

        // A call that isn't complete gets what it needs back, before the user is asked to allow it:
        // nothing has run, so there's nothing to allow or to record.
        if (tool is IArgumentCheck check && check.Check(call.Arguments) is { } incomplete)
        {
            logger.ToolCallIncomplete(call.Name, call.Arguments.ToJsonString());
            return incomplete;
        }

        var started = clock.GetTimestamp();
        bool? approved = null;
        ToolResult result;
        ToolOutcome outcome;

        var risk = tool is IRiskPerCall perCall ? perCall.RiskOf(call.Arguments) : tool.Definition.Risk;
        if (risk == ToolRisk.LookUp && !context.LookUps)
        {
            return ToolResult.Failure("Looking things up is turned off. Say you can't look that up; the user can turn it on in Settings.");
        }

        if (risk == ToolRisk.LookUp && context.Turn.LookUps >= MaxLookUpsPerReply)
        {
            return ToolResult.Failure("That's enough looking up for one reply. Answer with what you have.");
        }

        try
        {
            // After a look-up, outside text has been in the conversation: anything that changes
            // something asks first, so the text can't quietly make it act - but for the everyday
            // changes the user chose not to be asked about (GoAheadAfterOutsideText).
            if (risk == ToolRisk.WriteExternal
                || (risk == ToolRisk.WriteOwn && (context.Turn.LookUps > 0 || context.Turn.OutsideText) && !GoAheadAfterOutsideText.Contains(call.Name)))
            {
                approved = await confirmations.AskAsync(context, call, tool.Describe(call.Arguments), ct);
            }

            if (risk == ToolRisk.LookUp)
            {
                context.Turn.LookUps++;
            }

            if (approved == false)
            {
                result = ToolResult.Failure("The user didn't allow it. Don't try again unless they ask.", "Not allowed");
                outcome = ToolOutcome.Declined;
            }
            else
            {
                result = Numbered(await tool.InvokeAsync(context, call.Arguments, ct), context.Turn);
                outcome = result.Ok ? ToolOutcome.Succeeded : ToolOutcome.Failed;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.ToolFailed(exception, call.Name);
            result = ToolResult.Failure("Something went wrong running that. Apologise and suggest trying again.", "Didn't work");
            outcome = ToolOutcome.Failed;
        }

        var elapsed = (long)clock.GetElapsedTime(started).TotalMilliseconds;
        logger.ToolRan(call.Name, outcome, elapsed);

        // The audit record survives an interrupted turn: the tool ran whether or not the reply finished.
        await using var audit = await db.CreateDbContextAsync(CancellationToken.None);
        audit.ToolInvocations.Add(new ToolInvocation
        {
            AccountId = context.AccountId,
            ReplyId = context.ReplyId,
            Tool = call.Name,
            Risk = risk,
            Arguments = call.Arguments.ToJsonString(),
            Result = result.Data.ToJsonString(),
            Summary = result.Summary is { Length: > ToolInvocation.MaxSummary } text ? text[..ToolInvocation.MaxSummary] : result.Summary,
            Outcome = outcome,
            Approved = approved,
            DurationMs = elapsed,
            CreatedAt = clock.GetUtcNow(),
        });
        await audit.SaveChangesAsync(CancellationToken.None);

        webhooks.Raise(context.AccountId, Hooks.WebhookEvents.ToolUsed, new
        {
            tool = call.Name,
            outcome = outcome.ToString().ToLowerInvariant(),
            summary = result.Summary,
        });

        return result;
    }
}

public sealed partial class ToolExecutor
{
    /// <summary>The most pages a reply can offer: plenty to choose from, few enough to say.</summary>
    public const int MaxLinksPerReply = 9;

    /// <summary>
    /// A result's pages numbered for the reply (BACKLOG item 34), and listed in what the model reads by
    /// number, title and site - never the address, so the only way to hand one over is "[link:n]", and
    /// what it hands over is what a tool found.
    /// </summary>
    internal static ToolResult Numbered(ToolResult result, ToolTurn turn)
    {
        var listed = new JsonArray();
        foreach (var link in result.Links)
        {
            if (!Uri.TryCreate(link.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                continue;
            }

            var index = turn.Links.FindIndex(l => l.Url == link.Url);
            if (index < 0)
            {
                if (turn.Links.Count >= MaxLinksPerReply)
                {
                    break;
                }

                turn.Links.Add(link);
                index = turn.Links.Count - 1;
            }

            listed.Add(new JsonObject { ["link"] = index + 1, ["title"] = link.Title, ["site"] = uri.Host });
        }

        if (listed.Count > 0)
        {
            result.Data["links"] = listed;
            result.Data["how_to_link"] = "To give the user one of these pages, put [link:n] with its number in your reply.";
        }

        return result;
    }
}

/// <summary>A tool whose risk depends on what it's asked to do: reading the house, or unlocking its door.</summary>
public interface IRiskPerCall
{
    ToolRisk RiskOf(JsonObject arguments);
}

/// <summary>
/// A tool that does more for someone in a household: puts an event on the family calendar, reminds
/// someone else, keeps to one shopping list. Everyone else is offered its plain definition, so the
/// model isn't told of choices they don't have.
/// </summary>
public interface IHouseholdTool
{
    /// <param name="names">Everyone in the household, the user first.</param>
    ToolDefinition ForHousehold(IReadOnlyList<string> names);
}

/// <summary>
/// A tool offered to the model in short, without all its parameters (an MCP tool), that can tell a
/// call isn't complete before anything's asked or run: the result tells the model what it needs.
/// </summary>
public interface IArgumentCheck
{
    /// <summary>Null when the call can go ahead.</summary>
    ToolResult? Check(JsonObject arguments);
}

/// <summary>Registration of the tools and what runs them.</summary>
public static class ToolRegistration
{
    public static IServiceCollection AddFamiliarTools(this IServiceCollection services)
    {
        services.AddSingleton<ToolConfirmations>();
        services.AddSingleton<ToolChoice>();
        services.AddSingleton<Agent.Prompting.PromptCalibration>();
        services.AddSingleton<ITool, Scheduling.SetTimerTool>();
        services.AddSingleton<ITool, Scheduling.CreateReminderTool>();
        services.AddSingleton<ITool, Scheduling.ListScheduledTool>();
        services.AddSingleton<ITool, Scheduling.CancelScheduledTool>();
        services.AddSingleton<ITool, Calendars.ListEventsTool>();
        services.AddSingleton<ITool, Calendars.CreateEventTool>();
        services.AddSingleton<ITool, Memories.RememberTool>();
        services.AddSingleton<ITool, Memories.ForgetTool>();
        services.AddSingleton<Shopping.ShoppingList>();
        services.AddSingleton<ITool, Shopping.ShoppingListTool>();

        // Look-ups (BACKLOG item 15): fixed outside services, and nowhere else.
        services.AddMemoryCache();
        services.AddTransient<LookUps.LookUpHosts>();
        services.AddHttpClient(nameof(LookUps), http =>
        {
            http.Timeout = TimeSpan.FromSeconds(8);
            // Wikimedia asks every client to say who it is and where to find out more; a generic
            // agent is rate-limited (429). The project, not the user: nothing personal goes out.
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Familiar/1.0 (https://github.com/clinta74/familiar; self-hosted household assistant)");
        }).AddHttpMessageHandler<LookUps.LookUpHosts>();
        services.AddSingleton<LookUps.Weather>();
        services.AddSingleton<LookUps.Places>();
        services.AddSingleton<ITool, LookUps.WeatherTool>();
        services.AddSingleton<ITool, LookUps.DefineTool>();
        services.AddSingleton<ITool, LookUps.LookUpTool>();
        services.AddSingleton<ITool, LookUps.HolidaysTool>();
        services.AddSingleton<ITool, LookUps.AirQualityTool>();
        services.AddSingleton<ITool, LookUps.ExchangeRateTool>();
        services.AddSingleton<ITool, LookUps.HomeAreaTool>();
        LookUps.LinkReader.Register(services);
        services.AddSingleton<LookUps.LinkReader>();
        services.AddSingleton<ITool, LookUps.ReadLinkTool>();

        // Done by the phone, while one that can is connected (BACKLOG item 21).
        services.AddSingleton<Devices.TextDrafts>();
        services.AddSingleton<ITool, Devices.SendTextTool>();
        services.AddSingleton<ITool, Devices.CallTool>();
        services.AddSingleton<ITool, Devices.NavigateTool>();
        services.AddSingleton<ITool, Devices.ShopTool>();
        services.AddSingleton<ITool, Devices.WhereAmITool>();
        services.AddSingleton<ITool, Devices.ContactDetailsTool>();

        // Worked out here, not looked up: offered whether or not look-ups are on.
        services.AddSingleton<ITool, Maths.CalculateTool>();
        services.AddSingleton<ITool, Maths.ConvertUnitsTool>();
        services.AddSingleton<ITool, Maths.DatesTool>();
        services.AddSingleton<IToolExecutor, ToolExecutor>();
        return services;
    }

    /// <summary>For the logs: what the familiar can do.</summary>
    public static string Describe(IToolExecutor executor) =>
        executor is ToolExecutor tools ? string.Join(", ", tools.BuiltIn.Select(d => $"{d.Name} ({d.Risk})")) : executor.GetType().Name;
}
