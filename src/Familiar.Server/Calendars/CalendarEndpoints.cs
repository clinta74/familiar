using Familiar.Domain.Calendars;
using Familiar.Server.Auth;
using Microsoft.EntityFrameworkCore;

namespace Familiar.Server.Calendars;

/// <summary>A calendar as Settings shows it. Never the feed's address: that's a secret.</summary>
public sealed record CalendarView(Guid Id, CalendarKind Kind, string Name, DateTimeOffset? LastSyncedAt, string? LastError)
{
    public static CalendarView From(CalendarSource s) => new(s.Id, s.Kind, s.Name, s.LastSyncedAt, s.LastError);

    public static CalendarView From(Domain.Households.Household h) => new(h.Id, CalendarKind.Household, "Family calendar", null, null);
}

/// <param name="Id">Delete it with this, if it's on Familiar's own calendar or the family's.</param>
/// <param name="CalendarId">Which calendar it's on.</param>
/// <param name="Title">What it is.</param>
/// <param name="Location">Where, if it says.</param>
/// <param name="StartsAt">When it starts; for an all-day event, UTC midnight of its date.</param>
/// <param name="EndsAt">When it ends.</param>
/// <param name="AllDay">A whole-day event.</param>
/// <param name="AddedBy">Who put it on the family calendar; null for any other.</param>
public sealed record EventView(
    Guid Id, Guid CalendarId, string Title, string? Location, DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool AllDay, string? AddedBy = null)
{
    public static EventView From(CalendarEvent e) => new(e.Id, e.SourceId, e.Title, e.Location, e.StartsAt, e.EndsAt, e.AllDay, e.Shared?.AddedBy);
}

/// <param name="Name">What to call it.</param>
/// <param name="Url">Its secret iCal address (https:// or webcal://).</param>
public sealed record AddFeedRequest(string? Name, string? Url);

/// <summary>One event (or occurrence) from a phone's calendar.</summary>
/// <param name="ExternalId">The phone's id for it (instance id plus start), stable across uploads.</param>
/// <param name="Title">Its title.</param>
/// <param name="Location">Where, if it says.</param>
/// <param name="StartsAt">When it starts; for an all-day event, UTC midnight of its date.</param>
/// <param name="EndsAt">When it ends.</param>
/// <param name="AllDay">A whole-day event.</param>
/// <param name="Calendar">Which of the phone's calendars ("Work", "sam@gmail.com").</param>
public sealed record DeviceEventView(string? ExternalId, string? Title, string? Location, DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool AllDay, string? Calendar = null);

/// <param name="Events">Every event in the window the phone covers (the next couple of weeks).</param>
public sealed record DeviceCalendarUpload(IReadOnlyList<DeviceEventView>? Events);

public static class CalendarEndpoints
{
    public static void MapCalendarEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/calendars").RequireAuthorization();

        group.MapGet("/", async (HttpContext http, CalendarStore store, CancellationToken ct) =>
        {
            var accountId = http.User.AccountId()!.Value;
            await store.LocalAsync(accountId, ct);
            var calendars = (await store.SourcesAsync(accountId, ct)).Select(CalendarView.From).ToList();
            if (await store.FamilyAsync(accountId, ct) is { } household)
            {
                calendars.Insert(1, CalendarView.From(household));
            }

            return calendars;
        });

        group.MapPost("/", AddFeedAsync);
        group.MapPut("/device", UploadDeviceAsync);

        group.MapPost("/{id:guid}/sync", async (Guid id, HttpContext http, CalendarStore store, FeedSync sync, CancellationToken ct) =>
        {
            var source = (await store.SourcesAsync(http.User.AccountId()!.Value, ct)).FirstOrDefault(s => s.Id == id && s.Kind == CalendarKind.Ics);
            if (source is null)
            {
                return Results.NotFound();
            }

            await sync.SyncAsync(source, ct);
            var after = (await store.SourcesAsync(source.AccountId, ct)).First(s => s.Id == id);
            return Results.Ok(CalendarView.From(after));
        });

        group.MapDelete("/{id:guid}", async (Guid id, HttpContext http, CalendarStore store, CancellationToken ct) =>
            await store.RemoveAsync(http.User.AccountId()!.Value, id, ct) ? Results.NoContent() : Results.NotFound());

        group.MapGet("/events", async (HttpContext http, CalendarStore store, TimeProvider clock, int? days, CancellationToken ct) =>
        {
            var now = clock.GetUtcNow();
            var events = await store.BetweenAsync(http.User.AccountId()!.Value, now, now.AddDays(Math.Clamp(days ?? 14, 1, 60)), ct);
            return events.Select(EventView.From).ToList();
        });

        group.MapDelete("/events/{id:guid}", async (Guid id, HttpContext http, CalendarStore store, CancellationToken ct) =>
            await store.DeleteEventAsync(http.User.AccountId()!.Value, id, ct) ? Results.NoContent() : Results.NotFound());
    }

    /// <summary>
    /// A phone's calendars (docs/MOBILE.md §2): the app uploads the next couple of weeks from every
    /// account the phone syncs, replacing what it sent last time. Device tokens only - it's the
    /// phone's own view of its calendars.
    /// </summary>
    private static async Task<IResult> UploadDeviceAsync(
        DeviceCalendarUpload upload, HttpContext http, CalendarStore store, Familiar.Persistence.FamiliarDbContext db, CancellationToken ct)
    {
        if (http.User.DeviceId() is not { } deviceId)
        {
            return AuthEndpoints.Error(StatusCodes.Status400BadRequest, "Only the phone apps upload their calendars.");
        }

        var events = upload.Events ?? [];
        if (events.Count > IcsFeed.MaxOccurrences)
        {
            return AuthEndpoints.Error(StatusCodes.Status400BadRequest, $"At most {IcsFeed.MaxOccurrences} events at a time.");
        }

        static string? Cap(string? text, int max) =>
            string.IsNullOrWhiteSpace(text) ? null : (text.Trim().Length <= max ? text.Trim() : text.Trim()[..max]);

        var occurrences = events
            .Where(e => e.EndsAt >= e.StartsAt)
            .Select((e, i) => new FeedOccurrence(
                Cap(e.ExternalId, 400) ?? $"device-{i}",
                Cap(e.Title, CalendarEvent.MaxTitleLength) ?? "(untitled)",
                Cap(e.Location, CalendarEvent.MaxTitleLength),
                e.StartsAt,
                e.EndsAt,
                e.AllDay))
            .ToList();

        var deviceName = await db.AccessTokens.Where(t => t.Id == deviceId).Select(t => t.Name).FirstOrDefaultAsync(ct) ?? "Phone";
        var source = await store.ReplaceDeviceEventsAsync(http.User.AccountId()!.Value, deviceId, deviceName, occurrences, ct);
        return Results.Ok(new { calendarId = source.Id, events = occurrences.Count });
    }

    /// <summary>Subscribes to a feed and fetches it straight away, so a bad address is reported now.</summary>
    private static async Task<IResult> AddFeedAsync(
        AddFeedRequest request, HttpContext http, CalendarStore store, FeedSync sync, CancellationToken ct)
    {
        var name = request.Name?.Trim() ?? "";
        if (name.Length is 0 or > CalendarSource.MaxNameLength)
        {
            return AuthEndpoints.Error(StatusCodes.Status400BadRequest, $"Calendar names are 1-{CalendarSource.MaxNameLength} characters.");
        }

        if (FeedSync.Acceptable(request.Url) is not { } url)
        {
            return AuthEndpoints.Error(StatusCodes.Status400BadRequest,
                "That isn't a calendar address Familiar can use. Paste the secret iCal address (https:// or webcal://).");
        }

        var accountId = http.User.AccountId()!.Value;
        if ((await store.SourcesAsync(accountId, ct)).Count >= 20)
        {
            return AuthEndpoints.Error(StatusCodes.Status400BadRequest, "That's as many calendars as Familiar keeps.");
        }

        var source = await store.AddFeedAsync(accountId, name, url, ct);
        await sync.SyncAsync(source, ct);
        var after = (await store.SourcesAsync(accountId, ct)).First(s => s.Id == source.Id);
        return Results.Ok(CalendarView.From(after));
    }
}
