using System.Globalization;
using System.Text.Json.Nodes;
using Familiar.Agent.Tools;
using Familiar.Domain.Scheduling;
using Familiar.Domain.Tools;
using Familiar.Server.Households;
using Familiar.Server.Tools;

namespace Familiar.Server.Scheduling;

/// <summary>
/// set_timer: a countdown. Hours, minutes and seconds rather than one duration string: small models
/// fill in numbers reliably and fumble formats like "PT10M".
/// </summary>
public sealed class SetTimerTool(Scheduler scheduler) : ITool
{
    public static readonly TimeSpan MaxLength = TimeSpan.FromDays(7);

    public ToolDefinition Definition { get; } = new(
        "set_timer",
        "Start a countdown timer that rings when it's done. Give its length in hours, minutes and/or seconds.",
        ToolSchema.Object(
            ("hours", ToolSchema.Integer("Hours")),
            ("minutes", ToolSchema.Integer("Minutes")),
            ("seconds", ToolSchema.Integer("Seconds")),
            ("label", ToolSchema.String("What it's for, in a word or two, e.g. \"pasta\". Optional."))),
        ToolRisk.WriteOwn);

    /// <summary>For the question asked first (BACKLOG item 44): "Set a timer for 5 minutes (pasta)".</summary>
    public string Describe(JsonObject arguments)
    {
        var seconds = (int)Math.Round(Seconds(arguments));
        var label = ToolArgs.Label(arguments, "label") is { } l ? $" ({l})" : "";
        return seconds < 1 ? $"Set a timer{label}" : $"Set a timer for {Spoken.Duration(seconds)}{label}";
    }

    private static double Seconds(JsonObject arguments) =>
        (ToolArgs.Number(arguments, "hours") ?? 0) * 3600
        + (ToolArgs.Number(arguments, "minutes") ?? 0) * 60
        + (ToolArgs.Number(arguments, "seconds") ?? 0);

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        var seconds = Seconds(arguments);

        if (seconds < 1)
        {
            return ToolResult.Failure("No length was given. Ask the user how long the timer should be.");
        }

        if (seconds > MaxLength.TotalSeconds)
        {
            return ToolResult.Failure("Timers can be at most 7 days long. Suggest a reminder instead.");
        }

        var length = (int)Math.Round(seconds);
        var job = await scheduler.AddAsync(new ScheduledJob
        {
            AccountId = context.AccountId,
            Kind = JobKind.Timer,
            Label = ToolArgs.Label(arguments, "label") ?? "",
            DueAt = context.Now.AddSeconds(length),
            DurationSeconds = length,
            TimeZone = context.Zone.Id,
            CreatedAt = context.Now,
        }, ct);

        if (job is null)
        {
            return ToolResult.Failure($"There are already {Scheduler.MaxPending} timers and reminders running.");
        }

        var duration = Spoken.Duration(length);
        return ToolResult.Success(
            new JsonObject
            {
                ["ok"] = true,
                // Just the length: given the time it rings as well, the model tried to say both and
                // got the clock arithmetic wrong.
                ["timer"] = new JsonObject { ["label"] = job.Label, ["length"] = duration },
            },
            job.Label.Length > 0 ? $"Timer: {job.Label}, {duration}" : $"Timer: {duration}");
    }
}

/// <summary>create_reminder: something to be told at a time - the user, or someone in their household.</summary>
public sealed class CreateReminderTool(Scheduler scheduler, HouseholdStore households) : ITool, IHouseholdTool
{
    /// <summary>For the user themself, among the names a reminder can be for.</summary>
    private const string Me = "me";

    public static readonly TimeSpan MaxAhead = TimeSpan.FromDays(366);

    private static readonly string[] Formats =
    [
        "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "HH:mm", "H:mm",
    ];

    public ToolDefinition Definition { get; } = new(
        "create_reminder",
        "Remind the user about something at a time. Give either the local time it's due, or how many minutes from now.",
        ToolSchema.Object(["text"], Parameters()),
        ToolRisk.WriteOwn);

    /// <summary>As someone who lives with others is offered it: with who it's for.</summary>
    public ToolDefinition ForHousehold(IReadOnlyList<string> names)
    {
        var others = names.Skip(1).ToList();
        return others.Count == 0
            ? Definition
            : new ToolDefinition(
                "create_reminder",
                $"Remind the user, or someone they live with ({string.Join(", ", others)}), about something at a time. " +
                "Give either the local time it's due, or how many minutes from now.",
                ToolSchema.Object(["text"],
                [
                    .. Parameters(),
                    ("who", ToolSchema.Enum(
                        $"Who to remind: \"{Me}\" for the user, which it is if left out; a name (\"remind {others[0]} to…\"); or \"{HouseholdStore.Everyone}\", the user too, which is also \"the family\" and \"the household\".",
                        [Me, .. others, HouseholdStore.Everyone])),
                ]),
                ToolRisk.WriteOwn);
    }

    private static (string Name, JsonObject Schema)[] Parameters() =>
    [
        ("text", ToolSchema.String("What to remind them of, e.g. \"call Mum\".")),
        ("time", ToolSchema.String("When, in the user's local time: a day and time like \"tomorrow 09:00\" or \"Tuesday 15:00\", \"HH:MM\" for the next time it's that time, or \"YYYY-MM-DDTHH:MM\".")),
        ("in_minutes", ToolSchema.Integer("Or: how many minutes from now.")),
        ("alarm", ToolSchema.Boolean("True when it should ring until dismissed, like an alarm clock: waking up (\"wake me at 7\") or anything they say must not be missed.")),
    ];

    /// <summary>Who it's for, when that isn't only the user.</summary>
    private static string? Who(JsonObject arguments) =>
        ToolArgs.String(arguments, "who")?.Trim() is { Length: > 0 } who && !who.Equals(Me, StringComparison.OrdinalIgnoreCase) ? who : null;

    /// <summary>For the question asked first (BACKLOG item 44): "Set a reminder "call Mum" for 18:00".</summary>
    public string Describe(JsonObject arguments)
    {
        var what = ToolArgs.Bool(arguments, "alarm") == true ? "an alarm" : "a reminder";
        var text = ToolArgs.Label(arguments, "text") is { } t ? $" \"{t}\"" : "";
        var when = ToolArgs.Number(arguments, "in_minutes") is { } minutes and > 0
            ? $" in {Spoken.Duration((int)Math.Round(minutes * 60))}"
            : ToolArgs.String(arguments, "time") is { } time ? $" for {time}" : "";
        return $"Set {what}{text}{when}{(Who(arguments) is { } who ? $", for {who}" : "")}";
    }

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        if (ToolArgs.Label(arguments, "text") is not { } text)
        {
            return ToolResult.Failure("No reminder text was given. Ask the user what to remind them of.");
        }

        DateTimeOffset due;
        if (ToolArgs.Number(arguments, "in_minutes") is { } minutes and > 0)
        {
            due = context.Now.AddMinutes(minutes);
        }
        else if (ToolArgs.String(arguments, "time") is { } time && ParseLocal(time, context) is { } at)
        {
            due = at;
        }
        else
        {
            return ToolResult.Failure("No time was given, or it couldn't be read. Ask the user when.");
        }

        if (due < context.Now.AddSeconds(-30))
        {
            return ToolResult.Failure($"That time has already passed: it's {Spoken.When(context.Now, context.Zone, context.Now)} now.");
        }

        if (due > context.Now + MaxAhead)
        {
            return ToolResult.Failure("Reminders can be at most a year ahead.");
        }

        if (Who(arguments) is { } who)
        {
            return await ForOthersAsync(context, HouseholdStore.Meant(who, context.Asked), text, due, ct);
        }

        var job = await scheduler.AddAsync(new ScheduledJob
        {
            AccountId = context.AccountId,
            Kind = JobKind.Reminder,
            Label = text,
            DueAt = due,
            Ring = arguments["alarm"] is JsonValue alarm && alarm.TryGetValue<bool>(out var ring) && ring,
            TimeZone = context.Zone.Id,
            CreatedAt = context.Now,
        }, ct);

        if (job is null)
        {
            return ToolResult.Failure($"There are already {Scheduler.MaxPending} timers and reminders running.");
        }

        return ToolResult.Success(
            new JsonObject { ["ok"] = true, ["reminder"] = new JsonObject { ["text"] = text, ["when"] = Spoken.When(due, context.Zone, context.Now) } },
            $"Reminder: {text}, {Spoken.When(due, context.Zone, context.Now, relative: false)}");
    }

    /// <summary>
    /// One each for whoever it's for, on their own list, where they can cancel it. Never an alarm:
    /// ringing until it's dismissed is for their own phone's owner to ask of it.
    /// </summary>
    private async Task<ToolResult> ForOthersAsync(ToolContext context, string who, string text, DateTimeOffset due, CancellationToken ct)
    {
        Domain.Households.HouseholdMember me;
        IReadOnlyList<Domain.Households.HouseholdMember> others;
        try
        {
            (me, others) = await households.ForAsync(context.AccountId, who, ct);
        }
        catch (HouseholdException exception)
        {
            return ToolResult.Failure(exception.Message, "Not set");
        }

        var reminded = new List<string>();
        var full = new List<string>();
        foreach (var member in HouseholdStore.IsEveryone(who) ? [me, .. others] : others)
        {
            var theirs = member.AccountId != context.AccountId;
            var added = await scheduler.AddAsync(new ScheduledJob
            {
                AccountId = member.AccountId,
                Kind = JobKind.Reminder,
                Label = text,
                DueAt = due,
                TimeZone = context.Zone.Id,
                SetByAccountId = context.AccountId,
                SetBy = theirs ? me.Name : null,
                CreatedAt = context.Now,
            }, ct);
            (added is null ? full : reminded).Add(theirs ? member.Name : "the user");
        }

        if (reminded.Count == 0)
        {
            return ToolResult.Failure($"{string.Join(", ", full)} already has as many reminders as fit. Nothing was set.", "Not set");
        }

        var when = Spoken.When(due, context.Zone, context.Now);
        var result = new JsonObject
        {
            ["ok"] = true,
            ["reminder"] = new JsonObject { ["text"] = text, ["when"] = when, ["for"] = string.Join(", ", reminded) },
        };
        if (full.Count > 0)
        {
            result["not_for"] = $"{string.Join(", ", full)}: they already have as many reminders as fit.";
        }

        var names = string.Join(", ", reminded.Select(n => n == "the user" ? "you" : n));
        return ToolResult.Success(result, $"Reminder for {names}: {text}, {Spoken.When(due, context.Zone, context.Now, relative: false)}");
    }

    /// <summary>
    /// The user's local time to UTC. A bare "HH:MM" means the next time the clock says that. A time
    /// skipped by a daylight-saving change is moved past the gap.
    /// </summary>
    internal static DateTimeOffset? ParseLocal(string text, ToolContext context)
    {
        // "Tuesday 15:00", "tomorrow 9:30": the day is worked out here, because small models get
        // weekday arithmetic wrong ("Tuesday" from a Thursday came back as the Monday).
        var trimmed = text.Trim();
        var split = trimmed.LastIndexOf(' ');
        if (split > 0 && LocalDates.Day(trimmed[..split], context) is { } day
            && DateTime.TryParseExact(trimmed[(split + 1)..], ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock))
        {
            var at = ToUtc(day + clock.TimeOfDay, context.Zone);

            // "Thursday 9:00" said on a Thursday afternoon means next week.
            return at < context.Now && LocalDates.IsWeekday(trimmed[..split]) ? ToUtc(day.AddDays(7) + clock.TimeOfDay, context.Zone) : at;
        }

        if (!DateTime.TryParseExact(text.Trim(), Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return null;
        }

        var timeOnly = text.Trim().Length <= 5;
        if (timeOnly)
        {
            var today = TimeZoneInfo.ConvertTime(context.Now, context.Zone).Date;
            local = today + local.TimeOfDay;
        }

        var due = ToUtc(local, context.Zone);
        if (timeOnly && due < context.Now)
        {
            due = ToUtc(local.AddDays(1), context.Zone);
        }

        return due;
    }

    private static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(15);
        }

        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
    }
}

/// <summary>list_scheduled: what's running.</summary>
public sealed class ListScheduledTool(Scheduler scheduler) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "list_scheduled",
        "List the user's running timers and upcoming reminders, and any they've set for people they live with.",
        ToolSchema.Object(),
        ToolRisk.Read);

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        var pending = await scheduler.PendingAsync(context.AccountId, null, ct);

        var timers = new JsonArray();
        var reminders = new JsonArray();
        foreach (var job in pending)
        {
            if (job.Kind == JobKind.Timer)
            {
                timers.Add(new JsonObject
                {
                    ["label"] = job.Label,
                    ["remaining"] = Spoken.Remaining(job.DueAt - context.Now),
                    ["rings"] = Spoken.When(job.DueAt, context.Zone, context.Now),
                });
            }
            else
            {
                var reminder = new JsonObject { ["text"] = job.Label, ["when"] = Spoken.When(job.DueAt, context.Zone, context.Now) };
                if (job.SetBy is { } from)
                {
                    reminder["from"] = from;
                }

                reminders.Add(reminder);
            }
        }

        var result = new JsonObject { ["ok"] = true, ["timers"] = timers, ["reminders"] = reminders };
        var forOthers = await scheduler.SetForOthersAsync(context.AccountId, ct);
        if (forOthers.Count > 0)
        {
            result["reminders_for_others"] = new JsonArray([.. forOthers.GroupBy(o => (o.Job.Label, o.Job.DueAt)).Select(g => (JsonNode)new JsonObject
            {
                ["for"] = string.Join(", ", g.Select(o => o.For)),
                ["text"] = g.Key.Label,
                ["when"] = Spoken.When(g.Key.DueAt, context.Zone, context.Now),
            })]);
        }

        return ToolResult.Success(
            result,
            (pending.Count + forOthers.Count) switch
            {
                0 => "Nothing scheduled",
                1 => "1 thing scheduled",
                var n => $"{n} things scheduled",
            });
    }
}

/// <summary>cancel_scheduled: stops a timer or drops a reminder, matched by what it's for.</summary>
public sealed class CancelScheduledTool(Scheduler scheduler) : ITool
{
    public ToolDefinition Definition { get; } = new(
        "cancel_scheduled",
        "Cancel a running timer or an upcoming reminder, one the user set for someone they live with too.",
        ToolSchema.Object(
            ("kind", ToolSchema.Enum("Which sort to cancel.", "timer", "reminder")),
            ("label", ToolSchema.String("Words from its label or text, to say which one. Leave out if there's only one.")),
            ("all", ToolSchema.Boolean("Cancel every one that matches, rather than just one."))),
        ToolRisk.WriteOwn);

    /// <summary>For the question asked first (BACKLOG item 44): "Cancel the timer "pasta"".</summary>
    public string Describe(JsonObject arguments)
    {
        var all = ToolArgs.Bool(arguments, "all") == true;
        var kind = ToolArgs.String(arguments, "kind")?.ToLowerInvariant() is { } k && k is "timer" or "reminder" ? k : "timer or reminder";
        var label = ToolArgs.Label(arguments, "label") is { } l ? $" \"{l}\"" : "";
        return all ? $"Cancel every {kind}{label}" : $"Cancel the {kind}{label}";
    }

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        JobKind? kind = ToolArgs.String(arguments, "kind")?.ToLowerInvariant() switch
        {
            "timer" => JobKind.Timer,
            "reminder" => JobKind.Reminder,
            _ => null,
        };

        var label = ToolArgs.Label(arguments, "label");
        var all = ToolArgs.Bool(arguments, "all") == true;
        var own = await scheduler.PendingAsync(context.AccountId, kind, ct);

        // "Cancel all my reminders" is their own; another's needs saying which.
        var others = kind == JobKind.Timer || (all && label is null) ? [] : await scheduler.SetForOthersAsync(context.AccountId, ct);

        // One set for everyone is one to the person who set it: cancelled for each of them together.
        var matches = own.Select(j => (Job: j, For: (string?)null)).Concat(others.Select(o => (o.Job, For: (string?)o.For)))
            .Where(m => label is null || m.Job.Label.Contains(label, StringComparison.OrdinalIgnoreCase) || string.Equals(m.For, label, StringComparison.OrdinalIgnoreCase))
            .GroupBy(m => m.Job.SetByAccountId == context.AccountId ? (m.Job.Label, m.Job.DueAt, Guid.Empty) : (m.Job.Label, m.Job.DueAt, m.Job.Id))
            .Select(g => g.ToList())
            .ToList();

        var noun = kind switch
        {
            JobKind.Timer => "timer",
            JobKind.Reminder => "reminder",
            _ => "timer or reminder",
        };

        if (matches.Count == 0)
        {
            return ToolResult.Failure(label is null ? $"There's no {noun} to cancel." : $"There's no {noun} matching \"{label}\".");
        }

        if (matches.Count > 1 && !all)
        {
            var labels = new JsonArray([.. matches.Select(m => (JsonNode)JsonValue.Create(Describe(m, context))!)]);
            return new ToolResult(false,
                new JsonObject { ["ok"] = false, ["error"] = "More than one matches. Ask the user which one.", ["matches"] = labels },
                null);
        }

        foreach (var (job, _) in matches.SelectMany(m => m))
        {
            await scheduler.CancelAsync(job.AccountId, job.Id, ct);
        }

        var cancelled = matches.Count == 1 ? Describe(matches[0], context) : $"{matches.Count} {noun}s";
        return ToolResult.Success(new JsonObject { ["ok"] = true, ["cancelled"] = cancelled }, $"Cancelled: {cancelled}");
    }

    private static string Describe(IReadOnlyList<(ScheduledJob Job, string? For)> same, ToolContext context)
    {
        var job = same[0].Job;
        var others = same.Where(s => s.For is not null).Select(s => s.For!).ToList();
        var whose = others.Count == 0 ? "" : $" for {string.Join(", ", same.Any(s => s.For is null) ? ["you", .. others] : others)}";
        var name = job.Kind == JobKind.Timer
            ? job.Label.Length > 0 ? $"{job.Label} timer" : $"{Spoken.Duration(job.DurationSeconds ?? 0)} timer"
            : $"reminder{whose} to {job.Label}";
        return $"{name} ({Spoken.When(job.DueAt, context.Zone, context.Now, relative: false)})";
    }
}

/// <summary>Day words the tools accept in place of a date: "today", "tomorrow", a weekday, or "YYYY-MM-DD".</summary>
public static class LocalDates
{
    private static readonly Dictionary<string, DayOfWeek> Weekdays = Enum.GetValues<DayOfWeek>()
        .ToDictionary(d => d.ToString(), d => d, StringComparer.OrdinalIgnoreCase);

    public static bool IsWeekday(string word) => Weekdays.ContainsKey(Bare(word));

    /// <summary>
    /// The local date a word means. A weekday is the next one, today included; "next Wednesday" is the
    /// next one after today. ("Next" is ambiguous in speech; the nearer reading is the common one, and
    /// the familiar says the date back.)
    /// </summary>
    public static DateTime? Day(string word, ToolContext context)
    {
        var next = word.Trim().StartsWith("next ", StringComparison.OrdinalIgnoreCase);
        word = Bare(word);
        var today = TimeZoneInfo.ConvertTime(context.Now, context.Zone).Date;

        if (word.Equals("today", StringComparison.OrdinalIgnoreCase))
        {
            return today;
        }

        if (word.Equals("tomorrow", StringComparison.OrdinalIgnoreCase))
        {
            return today.AddDays(1);
        }

        if (Weekdays.TryGetValue(word, out var weekday))
        {
            var ahead = ((int)weekday - (int)today.DayOfWeek + 7) % 7;
            return today.AddDays(next && ahead == 0 ? 7 : ahead);
        }

        return DateTime.TryParseExact(word, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    private static string Bare(string word)
    {
        word = word.Trim().TrimEnd(',');
        foreach (var prefix in new[] { "next ", "this ", "on " })
        {
            if (word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                word = word[prefix.Length..].Trim();
            }
        }

        return word;
    }
}
