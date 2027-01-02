using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using Familiar.Server.Auth;
using Familiar.Server.Conversation;
using Familiar.Server.Infrastructure;

namespace Familiar.Server.Speakers;

/// <summary>A microphone or loudspeaker a speaker has.</summary>
/// <param name="Id">Its ALSA name, e.g. plughw:CARD=Headset,DEV=0.</param>
/// <param name="Name">What to call it.</param>
public sealed record SoundDevice(string Id, string Name);

public sealed record SoundDevices(IReadOnlyList<SoundDevice> Microphones, IReadOnlyList<SoundDevice> Loudspeakers);

/// <summary>A speaker, for Settings.</summary>
/// <param name="Id">Which.</param>
/// <param name="Name">What it's called.</param>
/// <param name="Room">The room it's in, once someone's said.</param>
/// <param name="Online">It's connected now.</param>
/// <param name="UpToDate">It's working to the latest settings; if not, it will when it next can.</param>
/// <param name="WakeWords">The keys of what it's set to listen for (see <see cref="WakeWordView"/>).</param>
/// <param name="Volume">0-100.</param>
/// <param name="Sounds">The little tones when it starts listening or didn't catch something.</param>
/// <param name="FollowUp">It listens for the answer when it asks something.</param>
/// <param name="Microphone">The one it's set to use, or "default".</param>
/// <param name="Loudspeaker">The one it's set to use, or "default".</param>
/// <param name="Microphones">The ones it has.</param>
/// <param name="Loudspeakers">The ones it has.</param>
/// <param name="Version">Its program's.</param>
/// <param name="Problem">What it couldn't do, if anything.</param>
/// <param name="ReportedAt">When it last said how it was.</param>
public sealed record SpeakerView(
    Guid Id, string Name, string? Room, bool Online, bool UpToDate, IReadOnlyList<string> WakeWords, int Volume, bool Sounds, bool FollowUp,
    string Microphone, string Loudspeaker, IReadOnlyList<SoundDevice> Microphones, IReadOnlyList<SoundDevice> Loudspeakers,
    string? Version, string? Problem, DateTimeOffset? ReportedAt);

/// <param name="Key">What a speaker's settings call it.</param>
/// <param name="Phrase">What to say.</param>
/// <param name="UploadedId">To remove it by, if it was uploaded; null for one that comes with the speaker.</param>
public sealed record WakeWordView(string Key, string Phrase, Guid? UploadedId);

/// <param name="Speakers">By room.</param>
/// <param name="WakeWords">The ones to choose from.</param>
/// <param name="Rooms">The rooms to choose from: Home Assistant's, and any a speaker's in.</param>
/// <param name="HomeAccount">Who in the household the speakers belong to, if it isn't the person asking.</param>
public sealed record SpeakersView(
    IReadOnlyList<SpeakerView> Speakers, IReadOnlyList<WakeWordView> WakeWords, IReadOnlyList<string> Rooms, string? HomeAccount);

/// <summary>How a speaker should be. Left out, a setting stays as it is; the name and room are always given.</summary>
public sealed record SpeakerRequest(
    string? Name, string? Room, IReadOnlyList<string>? WakeWords = null, int? Volume = null, bool? Sounds = null, bool? FollowUp = null,
    string? Microphone = null, string? Loudspeaker = null);

/// <param name="Name">A new speaker's name. Left out, it's "New speaker" until someone gives it one.</param>
/// <param name="Room">The room it's in, if that's known yet.</param>
/// <param name="SpeakerId">In place of those: one that's here already, to sign in again.</param>
public sealed record SpeakerCodeRequest(string? Name = null, string? Room = null, Guid? SpeakerId = null);

/// <param name="Code">To type on the speaker.</param>
/// <param name="ExpiresAt">It's no good after this, or once it's been used.</param>
public sealed record SpeakerCodeView(string Code, DateTimeOffset ExpiresAt);

/// <param name="Manifest">The model's .json, as text.</param>
/// <param name="Model">The .tflite, in base64.</param>
public sealed record WakeWordRequest(string? Manifest, string? Model);

// What the speaker's program and the server say to each other. It isn't a client generated from the
// protocol, so these are only here and in speaker/familiar_speaker.

public sealed record SpeakerSignInRequest(string? Code);

/// <param name="Token">Returned once. Never retrievable again.</param>
/// <param name="Name">What it's called.</param>
/// <param name="Room">The room it's in.</param>
public sealed record SpeakerSignedIn(string Token, string Name, string? Room);

/// <summary>What one signed in before there were speakers here was set to, to start from.</summary>
public sealed record SpeakerOwnSettings(string? Name, IReadOnlyList<string>? WakeWords, bool? Sounds, bool? FollowUp, string? Microphone, string? Loudspeaker);

/// <param name="Version">Its program's.</param>
/// <param name="Revision">The settings it's working to.</param>
/// <param name="Problem">What it couldn't do, if anything.</param>
/// <param name="Microphones">The ones it has.</param>
/// <param name="Loudspeakers">The ones it has.</param>
/// <param name="Settings">How it was set, if it's new here.</param>
public sealed record SpeakerReport(
    string? Version, int? Revision, string? Problem, IReadOnlyList<SoundDevice>? Microphones, IReadOnlyList<SoundDevice>? Loudspeakers, SpeakerOwnSettings? Settings);

/// <param name="Key">What the settings call it.</param>
/// <param name="Id">To download it by.</param>
/// <param name="Phrase">What to say.</param>
/// <param name="Sha256">Of the model.</param>
/// <param name="Cutoff">How sure it has to be.</param>
/// <param name="Window">Over how many answers.</param>
public sealed record WakeWordFile(string Key, Guid Id, string Phrase, string Sha256, double Cutoff, int Window);

/// <param name="Id">Which speaker it is: what's for it on the stream has this.</param>
/// <param name="Revision">Goes up with each change. It's sent back once it's working to them.</param>
/// <param name="Name">What it's called.</param>
/// <param name="Room">The room it's in.</param>
/// <param name="WakeWords">The keys of what to listen for.</param>
/// <param name="Volume">0-100.</param>
/// <param name="Sounds">The little tones.</param>
/// <param name="FollowUp">Listen for the answer to a question.</param>
/// <param name="Microphone">An ALSA name, or "default".</param>
/// <param name="Loudspeaker">An ALSA name, or "default".</param>
/// <param name="Files">The uploaded ones among the wake words, to download.</param>
public sealed record SpeakerSetup(
    Guid Id, int Revision, string Name, string? Room, IReadOnlyList<string> WakeWords, int Volume, bool Sounds, bool FollowUp,
    string Microphone, string Loudspeaker, IReadOnlyList<WakeWordFile> Files);

/// <summary>Something for one speaker, on its account's stream. Everything else there ignores it.</summary>
/// <param name="SpeakerId">Which.</param>
/// <param name="DeviceId">Its sign-in.</param>
/// <param name="Action">
/// changed: ask how you should be set. chime: play the tone. others, or alone: whether there are other
/// speakers, and so whether to ask which of you is to answer.
/// </param>
public sealed record SpeakerEvent(Guid SpeakerId, Guid? DeviceId, string Action);

public static class SpeakerActions
{
    public const string Changed = "changed";
    public const string Chime = "chime";
    public const string Others = "others";
    public const string Alone = "alone";
}

/// <summary>Whose a speaker being added is, and where; with an id, one that's here already.</summary>
public sealed record SpeakerPlace(Guid AccountId, Guid? SpeakerId, string? Name, string? Room);

/// <summary>
/// The codes that sign a speaker in, in place of a password typed on a Pi. Only in memory: one lasts
/// ten minutes, so the worst a restart does is ask for another.
/// </summary>
public sealed class SpeakerCodes(TimeProvider clock)
{
    /// <summary>No 0 or O, 1 or I or L, U or V: it's read off one screen and typed on another.</summary>
    internal const string Alphabet = "23456789ABCDEFGHJKMNPQRSTWXYZ";

    private const int Length = 8;

    private static readonly TimeSpan Lasts = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, (SpeakerPlace Place, DateTimeOffset Until)> _codes = new();

    public SpeakerCodeView Make(SpeakerPlace place)
    {
        var now = clock.GetUtcNow();
        foreach (var (old, entry) in _codes)
        {
            // One at a time for a speaker that's here already, and none that have run out. New ones can
            // have several: two may be being set up at once.
            if (entry.Until <= now || (place.SpeakerId is not null && entry.Place.SpeakerId == place.SpeakerId))
            {
                _codes.TryRemove(old, out _);
            }
        }

        var code = RandomNumberGenerator.GetString(Alphabet, Length);
        var until = now + Lasts;
        _codes[code] = (place, until);
        return new SpeakerCodeView($"{code[..4]}-{code[4..]}", until);
    }

    /// <summary>What a code was for, and it's used; null if it isn't one, or it's run out.</summary>
    public SpeakerPlace? Use(string? typed)
    {
        var code = new string([.. (typed ?? "").ToUpperInvariant().Where(char.IsAsciiLetterOrDigit)]);
        return _codes.TryRemove(code, out var entry) && entry.Until > clock.GetUtcNow() ? entry.Place : null;
    }
}

/// <summary>Holds a speaker's sign-in to what it's for. Anything not listed is refused, so a new endpoint is too.</summary>
public sealed class SpeakerLimits(RequestDelegate next)
{
    /// <summary>
    /// It's in a room, on a card anyone can take out of it, so it can talk and look after itself: not
    /// read the conversation, or reach the account's other settings.
    /// </summary>
    private static readonly string[] Its =
        ["/api/conversation/stream", "/api/conversation/audio", "/api/conversation/interrupt", "/api/conversation/confirm", "/api/speaker"];

    public Task InvokeAsync(HttpContext http)
    {
        if (http.User.SpeakerId() is null || Its.Any(p => http.Request.Path.StartsWithSegments(p)))
        {
            return next(http);
        }

        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        return http.Response.WriteAsJsonAsync(new ErrorResponse("A speaker can't do that."));
    }
}

/// <summary>The speakers in a home, for Settings, and what each speaker asks of the server.</summary>
public static class SpeakerEndpoints
{
    public static void MapSpeakerEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/speakers").RequireAuthorization().AddEndpointFilter(SayWhyAsync);
        group.MapGet("/", (ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) => store.ViewAsync(user.AccountId()!.Value, ct));
        group.MapPut("/{id:guid}", (Guid id, SpeakerRequest request, ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) =>
            ThenViewAsync(store.UpdateAsync(user.AccountId()!.Value, id, request, ct), user, store, ct));
        group.MapDelete("/{id:guid}", (Guid id, ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) =>
            ThenViewAsync(store.RemoveAsync(user.AccountId()!.Value, id, ct), user, store, ct));
        group.MapPost("/{id:guid}/chime", async (Guid id, ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) =>
            await store.ChimeAsync(user.AccountId()!.Value, id, ct) ? Results.NoContent() : Results.NotFound());
        group.MapPost("/codes", async (SpeakerCodeRequest request, ClaimsPrincipal user, SpeakerStore store, SpeakerCodes codes, CancellationToken ct) =>
            codes.Make(await store.PlaceAsync(user.AccountId()!.Value, request, ct)));
        group.MapPost("/wake-words", async (WakeWordRequest request, ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) =>
        {
            await store.AddWakeWordAsync(user.AccountId()!.Value, request, ct);
            return await store.ViewAsync(user.AccountId()!.Value, ct);
        });
        group.MapDelete("/wake-words/{id:guid}", (Guid id, ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) =>
            ThenViewAsync(store.RemoveWakeWordAsync(user.AccountId()!.Value, id, ct), user, store, ct));

        // A guess at a code is a guess at a sign-in, so it's limited like one.
        routes.MapPost("/api/auth/devices/speaker", async (SpeakerSignInRequest request, SpeakerStore store, SpeakerCodes codes, CancellationToken ct) =>
            codes.Use(request.Code) is { } place
                ? Results.Ok(await store.SignInAsync(place, ct))
                : AuthEndpoints.Error(StatusCodes.Status401Unauthorized, "That code isn't right, or it's run out. Get another from Settings > Speakers."))
            .AddEndpointFilter(SayWhyAsync).RequireRateLimiting(RateLimiting.Auth);

        var own = routes.MapGroup("/api/speaker").RequireAuthorization().AddEndpointFilter(SayWhyAsync);
        own.MapPut("/status", async (SpeakerReport report, ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) =>
            user.DeviceId() is { } device
                ? Results.Ok(await store.ReportAsync(user.AccountId()!.Value, device, report, ct))
                : AuthEndpoints.Error(StatusCodes.Status403Forbidden, "Only a speaker can do that."));
        own.MapPost("/woken", async (SpeakerWokenRequest request, ClaimsPrincipal user, WhichSpeaker which, CancellationToken ct) =>
            user.SpeakerId() is { } speaker
                ? Results.Ok(new SpeakerWokenView(await which.AnswersAsync(
                    new Place(user.AccountId()!.Value, speaker), Math.Clamp(request.Clear, -100, 100), TimeSpan.FromMilliseconds(Math.Clamp(request.AgoMs, 0, 5000)), ct)))
                : AuthEndpoints.Error(StatusCodes.Status403Forbidden, "Only a speaker can do that."));
        own.MapGet("/wake-words/{id:guid}", async (Guid id, ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) =>
            await store.ModelAsync(user.AccountId()!.Value, id, ct) is { } model ? Results.File(model, "application/octet-stream") : Results.NotFound());
    }

    private static async Task<IResult> ThenViewAsync(Task<bool> change, ClaimsPrincipal user, SpeakerStore store, CancellationToken ct) =>
        await change ? Results.Ok(await store.ViewAsync(user.AccountId()!.Value, ct)) : Results.NotFound();

    private static async ValueTask<object?> SayWhyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (SpeakerException exception)
        {
            return AuthEndpoints.Error(StatusCodes.Status400BadRequest, exception.Message);
        }
    }
}
