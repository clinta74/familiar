namespace Familiar.Domain.Calendars;

public enum CalendarKind
{
    /// <summary>Familiar's own calendar, in Postgres: read and write, works offline.</summary>
    Local = 0,

    /// <summary>A subscribed iCal feed (a "secret address" from Google, Outlook, iCloud…): read-only, polled.</summary>
    Ics = 1,

    /// <summary>
    /// A phone's own calendars - every account it syncs - uploaded by the app as a rolling window
    /// (docs/MOBILE.md §2). Writes go through the phone while it's connected.
    /// </summary>
    Device = 2,

    /// <summary>
    /// The family calendar: the household's, which everyone in it sees and adds to. Its events are
    /// <see cref="Households.HouseholdEvent"/>s, and it has no <see cref="CalendarSource"/>: it isn't any one account's.
    /// </summary>
    Household = 3,
}

/// <summary>An event on the family calendar, as one of the household sees it.</summary>
/// <param name="AddedBy">Who put it there, by the name they had in the household then.</param>
/// <param name="ByThem">It was the person looking.</param>
/// <param name="Viewer">What the household calls the person looking, which an event's title may say it's for.</param>
public sealed record SharedEvent(string AddedBy, bool ByThem, string Viewer);

/// <summary>A calendar the familiar can see (PLAN.md §6.4).</summary>
public sealed class CalendarSource
{
    public const int MaxNameLength = 64;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid AccountId { get; init; }

    public CalendarKind Kind { get; init; }

    public required string Name { get; set; }

    /// <summary>
    /// For a feed, its URL, encrypted (ASP.NET Data Protection): a secret iCal address is as good as
    /// a password to that calendar.
    /// </summary>
    public string? ProtectedUrl { get; set; }

    /// <summary>For a phone's calendars: which signed-in device (its access token) uploads them.</summary>
    public Guid? DeviceId { get; init; }

    public DateTimeOffset? LastSyncedAt { get; set; }

    /// <summary>Why the last sync failed, for Settings to show; null when it worked.</summary>
    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// One event, or one occurrence of a recurring one. Feeds are expanded into occurrences over a
/// rolling window and replaced wholesale on each sync, so nothing downstream needs to know RRULE.
/// </summary>
public sealed class CalendarEvent
{
    public const int MaxTitleLength = 300;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid SourceId { get; init; }

    public Guid AccountId { get; init; }

    /// <summary>The feed's UID plus the occurrence's start, for a feed; null for Familiar's own.</summary>
    public string? ExternalId { get; init; }

    public required string Title { get; set; }

    public string? Location { get; set; }

    public DateTimeOffset StartsAt { get; set; }

    public DateTimeOffset EndsAt { get; set; }

    /// <summary>A whole-day event; its times are midnight to midnight in the user's zone.</summary>
    public bool AllDay { get; set; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Set when it's on the family calendar; never stored, since those are kept with the household.</summary>
    public SharedEvent? Shared { get; init; }
}
