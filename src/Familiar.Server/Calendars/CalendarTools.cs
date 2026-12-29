using System.Globalization;
using System.Text.Json.Nodes;
using Familiar.Agent.Tools;
using Familiar.Domain.Calendars;
using Familiar.Domain.Tools;
using Familiar.Server.Scheduling;
using Familiar.Server.Tools;

namespace Familiar.Server.Calendars;

/// <summary>list_events: what's on the user's calendars - all of them, merged.</summary>
public sealed class ListEventsTool(CalendarStore store) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "list_events",
        "Look at the user's calendar. Without a date, shows what's coming up today and tomorrow. To find when something is (\"when's the dentist?\"), look 14 days ahead.",
        ToolSchema.Object(
            ("date", ToolSchema.String("The first day to look at: \"today\", \"tomorrow\", a weekday like \"Tuesday\", or \"YYYY-MM-DD\". Optional.")),
            ("days", ToolSchema.Integer("How many days to look at, 1 to 14. Optional."))),
        ToolRisk.Read);

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        var today = TimeZoneInfo.ConvertTime(context.Now, context.Zone).Date;
        var days = (int)Math.Clamp(ToolArgs.Number(arguments, "days") ?? 0, 0, 14);

        // From now (or the start of the day asked about) to the end of the last day wanted.
        DateTime firstDay;
        DateTimeOffset from;
        if (ToolArgs.String(arguments, "date") is { } text && LocalDates.Day(text, context) is { } date)
        {
            firstDay = date;
            from = Spoken.StartOfDay(date, context.Zone);
            days = days == 0 ? 1 : days;
        }
        else
        {
            firstDay = today;
            from = context.Now;
            days = days == 0 ? 2 : days;
        }

        var to = Spoken.StartOfDay(firstDay.AddDays(days), context.Zone);

        var events = await store.BetweenAsync(context.AccountId, from, to, ct);
        var list = new JsonArray([.. events.Take(30).Select(e => (JsonNode)Describe(e, context))]);

        // Without this, someone else's dentist on the family calendar was told to the user as theirs.
        var note = events.Count == 0
            ? "Nothing on the calendar then. It may be on another day: look 14 days ahead before saying it isn't there."
            : events.Select(e => e.Shared).FirstOrDefault(s => s is not null) is { } shared
                ? $"The family calendar is everyone's in the household, where the user is called {shared.Viewer}. A title that starts with someone else's name is that person's, not the user's: say whose it is."
                : null;

        return ToolResult.Success(
            new JsonObject { ["ok"] = true, ["events"] = list, ["note"] = note },
            events.Count switch
            {
                0 => "Calendar: nothing",
                1 => "Calendar: 1 event",
                var n => $"Calendar: {n} events",
            });
    }

    internal static JsonObject Describe(CalendarEvent e, ToolContext context)
    {
        var json = new JsonObject { ["title"] = e.Title, ["when"] = Spoken.EventWhen(e, context.Zone, context.Now) };
        if (e.Location is { } location)
        {
            json["where"] = location;
        }

        if (e.Shared is { } shared)
        {
            json["calendar"] = "the family calendar";
            json["added_by"] = shared.ByThem ? "the user" : shared.AddedBy;
        }

        return json;
    }
}

/// <summary>
/// create_event: puts something on the user's calendar - the phone's own calendar (and so Google,
/// Outlook, whatever it syncs) when the phone app is connected and allowed to, Familiar's own
/// calendar otherwise. Or, for someone in a household who asks for it, on the family calendar.
/// </summary>
public sealed class CreateEventTool(CalendarStore store, Devices.DeviceTools devices) : ITool, IHouseholdTool
{
    public const string Name = "create_event";

    private const string Family = "family";

    /// <summary>What the model puts for the time of an all-day event, told to leave it out.</summary>
    private static readonly HashSet<string> AllDayWords = new(StringComparer.OrdinalIgnoreCase) { "", "all day", "all-day", "allday", "none", "null" };

    private static readonly (string Name, JsonObject Schema)[] Parameters =
    [
        ("title", ToolSchema.String("What it is, e.g. \"Dentist\".")),
        ("day", ToolSchema.String("Which day: \"today\", \"tomorrow\", a weekday like \"Tuesday\", or \"YYYY-MM-DD\".")),
        ("time", ToolSchema.String("When it starts, \"HH:MM\" in the user's local time. Leave out for an all-day event, and if they gave no time: don't make one up.")),
        ("duration_minutes", ToolSchema.Integer("How long it lasts. Optional; an hour if not given.")),
    ];

    public ToolDefinition Definition { get; } = new(
        Name, "Add an event to the user's calendar.", ToolSchema.Object(["title", "day"], Copied()), ToolRisk.WriteOwn);

    /// <summary>
    /// The tool as someone in a household is offered it: with the choice of the family calendar.
    /// </summary>
    /// <param name="names">Everyone in it, the user first, for whose dentist it is once the others are reading it.</param>
    public ToolDefinition ForHousehold(IReadOnlyList<string> names) => new(
        Name,
        "Add an event to the user's calendar, or to the family calendar that everyone they live with sees.",
        ToolSchema.Object(["title", "day"],
        [
            .. Copied(),
            ("calendar", ToolSchema.Enum(
                "\"family\" only if they say the family, shared, household or our calendar, or that everyone should see it; otherwise \"personal\".",
                "personal", Family)),
            ("whose", ToolSchema.Enum(
                $"For the family calendar, always say whose it is. The user is {names[0]}, so \"my dentist appointment\" is \"{names[0]}\". " +
                $"\"{Households.HouseholdStore.Everyone}\" if it's nobody's in particular, like a visit or bin day.",
                [.. names, Households.HouseholdStore.Everyone])),
        ]),
        ToolRisk.WriteOwn);

    /// <summary>A schema's nodes can only be in one tool's.</summary>
    private static (string Name, JsonObject Schema)[] Copied() => [.. Parameters.Select(p => (p.Name, p.Schema.DeepClone().AsObject()))];

    private static bool ForFamily(JsonObject arguments) => string.Equals(ToolArgs.String(arguments, "calendar")?.Trim(), Family, StringComparison.OrdinalIgnoreCase);

    /// <summary>For the question asked first (BACKLOG item 44): "Add "Dentist" to your calendar, Tuesday at 15:00".</summary>
    public string Describe(JsonObject arguments)
    {
        var time = ToolArgs.String(arguments, "time") is { } t ? $" at {t}" : "";
        return $"Add \"{ToolArgs.Label(arguments, "title") ?? "an event"}\" to {(ForFamily(arguments) ? "the family" : "your")} calendar, {ToolArgs.String(arguments, "day") ?? "on a day"}{time}";
    }

    /// <remarks>
    /// Day and time apart, and the day as a word if the user said one: given a single "start", the
    /// model worked out "Tuesday" from a Thursday as the Monday's date (2026-10-02). Split, it passes
    /// "Tuesday" and the server does the arithmetic.
    /// </remarks>
    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        if (ToolArgs.Label(arguments, "title", CalendarEvent.MaxTitleLength) is not { } title)
        {
            return ToolResult.Failure("No title was given. Ask the user what the event is.");
        }

        // Older shape, and models that put it all in one: "Tuesday 15:00" or "2026-10-06T15:00".
        var dayText = ToolArgs.String(arguments, "day") ?? ToolArgs.String(arguments, "start");
        var timeText = ToolArgs.String(arguments, "time");
        if (timeText is not null && AllDayWords.Contains(timeText.Trim()))
        {
            timeText = null;
        }

        if (dayText is null)
        {
            return ToolResult.Failure("No day was given. Ask the user when it is.");
        }

        DateTimeOffset startsAt, endsAt;
        bool allDay;
        if (timeText is null && LocalDates.Day(dayText, context) is { } day)
        {
            // All-day events are stored as UTC midnight of their date, like a feed's.
            allDay = true;
            startsAt = new DateTimeOffset(day, TimeSpan.Zero);
            endsAt = startsAt.AddDays(1);
        }
        else if (CreateReminderTool.ParseLocal(timeText is null ? dayText : $"{dayText} {timeText}", context) is { } at)
        {
            allDay = false;
            startsAt = at;
            var minutes = Math.Clamp(ToolArgs.Number(arguments, "duration_minutes") ?? 60, 5, 24 * 60);
            endsAt = startsAt.AddMinutes(minutes);
        }
        else
        {
            return ToolResult.Failure("The day or time couldn't be read. Ask the user when it is.");
        }

        var when = Spoken.EventWhen(new CalendarEvent { Title = title, StartsAt = startsAt, EndsAt = endsAt, AllDay = allDay }, context.Zone, context.Now);

        if (ForFamily(arguments))
        {
            return await store.AddFamilyEventAsync(context.AccountId, title, ToolArgs.String(arguments, "whose"), startsAt, endsAt, allDay, ct) is not { } added
                ? ToolResult.Failure("They aren't in a household, so there's no family calendar. They can start one on the website, in Settings under Household.")
                : ToolResult.Success(
                    new JsonObject { ["ok"] = true, ["event"] = new JsonObject { ["title"] = added.Title, ["when"] = when, ["where"] = "the family calendar, which everyone in the household sees" } },
                    $"Family calendar: {added.Title}, {when}");
        }

        // The phone first: that's the calendar the user actually looks at.
        var onPhone = await devices.InvokeAsync(context.AccountId, Devices.DeviceCapabilities.CalendarWrite, "calendar.add", new JsonObject
        {
            ["title"] = title,
            ["startsAt"] = startsAt.ToString("O", CultureInfo.InvariantCulture),
            ["endsAt"] = endsAt.ToString("O", CultureInfo.InvariantCulture),
            ["allDay"] = allDay,
            ["timeZone"] = context.Zone.Id,
        }, ct);

        if (onPhone is { Ok: true })
        {
            var calendar = onPhone.Result["calendar"]?.GetValue<string>();
            var data = new JsonObject { ["title"] = title, ["when"] = when, ["where"] = "the user's phone calendar" };
            if (calendar is not null)
            {
                data["calendar"] = calendar;
            }

            return ToolResult.Success(new JsonObject { ["ok"] = true, ["event"] = data }, $"Phone calendar: {title}, {when}");
        }

        await store.AddLocalEventAsync(context.AccountId, title, startsAt, endsAt, allDay, ct);
        var note = onPhone is null ? null : $"The phone couldn't add it ({onPhone.Error ?? "no reason given"}), so it's in Familiar's own calendar instead.";
        var result = new JsonObject { ["ok"] = true, ["event"] = new JsonObject { ["title"] = title, ["when"] = when, ["where"] = "Familiar's own calendar" } };
        if (note is not null)
        {
            result["note"] = note;
        }

        return ToolResult.Success(result, $"Calendar: {title}, {when}");
    }
}
