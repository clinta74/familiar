using System.Text.Json;
using System.Text.RegularExpressions;
using Familiar.Agent.Tools;
using Familiar.Domain.Accounts;
using Familiar.Domain.Speakers;
using Familiar.Persistence;
using Familiar.Server.Auth;
using Familiar.Server.Conversation;
using Familiar.Server.Devices;
using Familiar.Server.Home;
using Microsoft.EntityFrameworkCore;

namespace Familiar.Server.Speakers;

/// <summary>Something couldn't be done, and why, to show.</summary>
public sealed class SpeakerException(string message) : Exception(message);

/// <summary>
/// The speakers in a home (docs/SPEAKERS.md). They belong to the household's home account, and everyone
/// in the household can look after them; someone with no household, or one with no home account, has
/// their own.
/// </summary>
public sealed partial class SpeakerStore(
    IDbContextFactory<FamiliarDbContext> db, ConversationHub hub, DeviceTools devices, AuthOptions auth, TimeProvider clock)
{
    /// <summary>What a speaker may say of itself: a few devices each way, not a list without end.</summary>
    private const int MaxDevices = 40;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // For Settings

    public async Task<SpeakersView> ViewAsync(Guid accountId, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var (home, name, accounts) = await HomeAsync(context, accountId, ct);
        var speakers = await context.Speakers.AsNoTracking()
            .Where(s => accounts.Contains(s.AccountId)).OrderBy(s => s.Room == null).ThenBy(s => s.Room).ThenBy(s => s.Name).ToListAsync(ct);
        var uploaded = await context.WakeWords.AsNoTracking()
            .Where(w => accounts.Contains(w.AccountId)).OrderBy(w => w.Phrase).Select(w => new { w.Id, w.Phrase }).ToListAsync(ct);

        // The rooms to choose from are Home Assistant's, as its devices are in them: the same names it's asked to work.
        var link = await context.HomeAssistantLinks.AsNoTracking().FirstOrDefaultAsync(h => h.AccountId == home, ct);
        var rooms = (link is null ? [] : HomeAssistant.DevicesOf(link)).Select(d => d.Area)
            .Concat(speakers.Select(s => s.Room)).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

        return new SpeakersView(
            [.. speakers.Select(s => View(s))],
            [
                .. WakeWords.BuiltIn.Select(w => new WakeWordView(w.Key, w.Value, null)),
                .. uploaded.Select(w => new WakeWordView(WakeWord.KeyPrefix + w.Id.ToString("N"), w.Phrase, w.Id)),
            ],
            rooms,
            home == accountId ? null : name);
    }

    /// <summary>Changes how one is set, and tells it.</summary>
    public async Task<bool> UpdateAsync(Guid accountId, Guid id, SpeakerRequest request, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        if (await FindAsync(context, accountId, id, ct) is not { } speaker)
        {
            return false;
        }

        speaker.Name = Name(request.Name);
        speaker.Room = Room(request.Room);
        speaker.Sounds = request.Sounds ?? speaker.Sounds;
        speaker.FollowUp = request.FollowUp ?? speaker.FollowUp;
        speaker.Volume = request.Volume is null or (>= 0 and <= 100)
            ? request.Volume ?? speaker.Volume
            : throw new SpeakerException("The volume is 0 to 100.");

        if (request.WakeWords is { } wanted)
        {
            var chosen = wanted.Distinct(StringComparer.Ordinal).ToList();
            if (chosen.Count is 0 or > Speaker.MaxWakeWords)
            {
                throw new SpeakerException($"Choose one to {Speaker.MaxWakeWords} wake words.");
            }

            var theirs = (await context.WakeWords.Where(w => w.AccountId == speaker.AccountId).Select(w => w.Id).ToListAsync(ct))
                .Select(w => WakeWord.KeyPrefix + w.ToString("N")).ToHashSet(StringComparer.Ordinal);
            if (chosen.Find(w => !WakeWords.BuiltIn.ContainsKey(w) && !theirs.Contains(w)) is not null)
            {
                throw new SpeakerException("One of those wake words isn't there any more.");
            }

            speaker.WakeWords = chosen;
        }

        // Only what it says it has: these are opened by name on the Pi.
        var has = DevicesOf(speaker);
        speaker.Microphone = Device(request.Microphone, speaker.Microphone, has.Microphones);
        speaker.Loudspeaker = Device(request.Loudspeaker, speaker.Loudspeaker, has.Loudspeakers);
        speaker.Revision++;
        speaker.Problem = null;

        // Its sign-in is in the account's list of devices, where it should go by the same name.
        if (speaker.DeviceId is { } device && await context.AccessTokens.FirstOrDefaultAsync(t => t.Id == device, ct) is { } token)
        {
            token.Name = DeviceName(speaker.Name);
        }

        await context.SaveChangesAsync(ct);
        Tell(speaker, SpeakerActions.Changed);
        return true;
    }

    private static string DeviceName(string speaker) => speaker.Contains("speaker", StringComparison.OrdinalIgnoreCase) ? speaker : $"{speaker} speaker";

    /// <summary>What to call one until someone says: numbered, when there's more than one of them.</summary>
    private static async Task<string> NewNameAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct)
    {
        const string Called = "New speaker";
        var taken = await context.Speakers.Where(s => s.AccountId == accountId && s.Name.StartsWith(Called)).Select(s => s.Name).ToListAsync(ct);
        return Enumerable.Range(1, taken.Count + 1).Select(n => n == 1 ? Called : $"{Called} {n}").First(n => !taken.Contains(n));
    }

    /// <summary>Has it play a tone, to tell which one it is.</summary>
    public async Task<bool> ChimeAsync(Guid accountId, Guid id, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        if (await FindAsync(context, accountId, id, ct) is not { } speaker)
        {
            return false;
        }

        if (!devices.IsConnected(speaker.DeviceId))
        {
            throw new SpeakerException($"{speaker.Name} isn't connected.");
        }

        Tell(speaker, SpeakerActions.Chime);
        return true;
    }

    /// <summary>Takes one away, and signs it out.</summary>
    public async Task<bool> RemoveAsync(Guid accountId, Guid id, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        if (await FindAsync(context, accountId, id, ct) is not { } speaker)
        {
            return false;
        }

        if (speaker.DeviceId is { } device && await context.AccessTokens.FirstOrDefaultAsync(t => t.Id == device, ct) is { } token)
        {
            token.RevokedAt ??= clock.GetUtcNow();
        }

        context.Speakers.Remove(speaker);
        await context.SaveChangesAsync(ct);
        Tell(speaker, SpeakerActions.Changed);
        return true;
    }

    public async Task AddWakeWordAsync(Guid accountId, WakeWordRequest request, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var (home, _, _) = await HomeAsync(context, accountId, ct);
        var wakeWord = WakeWords.Read(home, request.Manifest, request.Model, clock.GetUtcNow());
        if (await context.WakeWords.CountAsync(w => w.AccountId == home, ct) >= WakeWord.MaxPerAccount)
        {
            throw new SpeakerException($"That's {WakeWord.MaxPerAccount} wake words already. Remove one first.");
        }

        if (await context.WakeWords.AnyAsync(w => w.AccountId == home && w.Sha256 == wakeWord.Sha256, ct))
        {
            throw new SpeakerException("That one's here already.");
        }

        context.WakeWords.Add(wakeWord);
        await context.SaveChangesAsync(ct);
    }

    public async Task<bool> RemoveWakeWordAsync(Guid accountId, Guid id, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var (_, _, accounts) = await HomeAsync(context, accountId, ct);
        var key = WakeWord.KeyPrefix + id.ToString("N");
        if (await context.Speakers.Where(s => accounts.Contains(s.AccountId) && s.WakeWords.Contains(key)).Select(s => s.Name).FirstOrDefaultAsync(ct) is { } user)
        {
            throw new SpeakerException($"{user} is listening for that one. Give it another first.");
        }

        return await context.WakeWords.Where(w => w.Id == id && accounts.Contains(w.AccountId)).ExecuteDeleteAsync(ct) > 0;
    }

    // Adding one

    /// <summary>
    /// Whose a new speaker would be, and its name and room checked; or, with an id, the one to sign in again.
    /// </summary>
    public async Task<SpeakerPlace> PlaceAsync(Guid accountId, SpeakerCodeRequest request, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        if (request.SpeakerId is { } id)
        {
            var speaker = await FindAsync(context, accountId, id, ct) ?? throw new SpeakerException("That speaker isn't there any more.");
            return new SpeakerPlace(speaker.AccountId, speaker.Id, speaker.Name, speaker.Room);
        }

        var (home, _, _) = await HomeAsync(context, accountId, ct);
        return new SpeakerPlace(home, null, string.IsNullOrWhiteSpace(request.Name) ? null : Name(request.Name), Room(request.Room));
    }

    /// <summary>A code was given for it: signs the device in, as the home's account.</summary>
    public async Task<SpeakerSignedIn> SignInAsync(SpeakerPlace place, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var account = await context.Accounts.FirstOrDefaultAsync(a => a.Id == place.AccountId && !a.IsDisabled, ct)
            ?? throw new SpeakerException("The home's account isn't there any more.");
        var now = clock.GetUtcNow();
        var tokenId = Guid.CreateVersion7();
        var (token, hash) = AccessTokenSecret.Mint(tokenId);

        var speaker = place.SpeakerId is { } again ? await context.Speakers.FirstOrDefaultAsync(s => s.Id == again && s.AccountId == account.Id, ct) : null;
        if (speaker is null && await context.Speakers.CountAsync(s => s.AccountId == account.Id, ct) >= Speaker.MaxPerAccount)
        {
            throw new SpeakerException($"That's {Speaker.MaxPerAccount} speakers already. Remove one first.");
        }

        if (speaker?.DeviceId is { } old && await context.AccessTokens.FirstOrDefaultAsync(t => t.Id == old, ct) is { } before)
        {
            before.RevokedAt ??= now;
        }

        if (speaker is null)
        {
            var name = place.Name ?? await NewNameAsync(context, account.Id, ct);
            speaker = new Speaker { AccountId = account.Id, Name = name, Room = place.Room, WakeWords = ["hey_jarvis"], CreatedAt = now };
            context.Speakers.Add(speaker);
        }

        context.AccessTokens.Add(new AccessToken
        {
            Id = tokenId,
            AccountId = account.Id,
            Name = DeviceName(speaker.Name),
            SecretHash = hash,
            SecurityStamp = account.SecurityStamp,
            CreatedAt = now,
            ExpiresAt = now + auth.DeviceTokenLifetime,
        });
        speaker.DeviceId = tokenId;
        await context.SaveChangesAsync(ct);
        return new SpeakerSignedIn(token, speaker.Name, speaker.Room);
    }

    // The speaker's own

    /// <summary>
    /// What the speaker says of itself, answered with how it should be set. One signed in with a
    /// password, before there were speakers here, is given its place from what it says.
    /// </summary>
    public async Task<SpeakerSetup> ReportAsync(Guid accountId, Guid deviceId, SpeakerReport report, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        var has = new SoundDevices(Devices(report.Microphones), Devices(report.Loudspeakers));
        var now = clock.GetUtcNow();
        var speaker = await context.Speakers.FirstOrDefaultAsync(s => s.DeviceId == deviceId && s.AccountId == accountId, ct);
        if (speaker is null)
        {
            if (await context.Speakers.CountAsync(s => s.AccountId == accountId, ct) >= Speaker.MaxPerAccount)
            {
                throw new SpeakerException($"That's {Speaker.MaxPerAccount} speakers already.");
            }

            var words = (report.Settings?.WakeWords ?? []).Where(WakeWords.BuiltIn.ContainsKey).Distinct().Take(Speaker.MaxWakeWords).ToList();
            speaker = new Speaker
            {
                AccountId = accountId,
                DeviceId = deviceId,
                Name = Cut(report.Settings?.Name?.Trim() is { Length: > 0 } called && Names().IsMatch(called) ? called : "Speaker", Speaker.MaxName),
                WakeWords = words.Count > 0 ? words : ["hey_jarvis"],
                Sounds = report.Settings?.Sounds ?? true,
                FollowUp = report.Settings?.FollowUp ?? true,
                Microphone = Cut(report.Settings?.Microphone ?? Speaker.DefaultDevice, Speaker.MaxDevice),
                Loudspeaker = Cut(report.Settings?.Loudspeaker ?? Speaker.DefaultDevice, Speaker.MaxDevice),
                CreatedAt = now,
            };
            context.Speakers.Add(speaker);
        }

        speaker.Version = report.Version is { } version ? Cut(version, 40) : null;
        speaker.DevicesJson = JsonSerializer.Serialize(has, Json);
        speaker.AppliedRevision = Math.Clamp(report.Revision ?? 0, 0, speaker.Revision);
        speaker.Problem = string.IsNullOrWhiteSpace(report.Problem) ? null : Cut(report.Problem.Trim(), 300);
        speaker.ReportedAt = now;
        await context.SaveChangesAsync(ct);

        var custom = await context.WakeWords.AsNoTracking()
            .Where(w => w.AccountId == accountId)
            .Select(w => new { w.Id, w.Phrase, w.Sha256, w.Cutoff, w.Window }).ToListAsync(ct);
        return new SpeakerSetup(
            speaker.Id, speaker.Revision, speaker.Name, speaker.Room, speaker.WakeWords, speaker.Volume, speaker.Sounds, speaker.FollowUp,
            speaker.Microphone, speaker.Loudspeaker,
            [
                .. custom.Select(w => new WakeWordFile(WakeWord.KeyPrefix + w.Id.ToString("N"), w.Id, w.Phrase, w.Sha256, w.Cutoff, w.Window))
                    .Where(w => speaker.WakeWords.Contains(w.Key)),
            ]);
    }

    /// <summary>The speaker a message came through, for its turn; null if it's been taken away since.</summary>
    public async Task<SpokenThrough?> ThroughAsync(Place place, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.Speakers.Where(s => s.Id == place.SpeakerId && s.AccountId == place.AccountId)
            .Select(s => new SpokenThrough(s.Id, s.Name, s.Room)).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// What the familiar is told when someone talks to it through a speaker: where they are. It goes
    /// beside what was said rather than in the persona, which is the same for every speaker and the
    /// website, and so stays cached. What it calls them is the same everywhere too: given the speaker's
    /// name to use as well, the model said both.
    /// </summary>
    public static string Note(SpokenThrough through) =>
        (through.Room is { } room ? $"They're in the {room}, talking to you through the speaker there" : $"They're talking to you through the speaker called {through.Name}")
        + ", which has no screen: say it in a sentence or two, with no links or lists.";

    /// <summary>An uploaded wake word's model, for one of the account's speakers.</summary>
    public async Task<byte[]?> ModelAsync(Guid accountId, Guid id, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        return await context.WakeWords.Where(w => w.Id == id && w.AccountId == accountId).Select(w => w.Model).FirstOrDefaultAsync(ct);
    }

    private void Tell(Speaker speaker, string action) =>
        hub.For(new Place(speaker.AccountId, speaker.Id)).Publish(EventTypes.Speaker, new SpeakerEvent(speaker.Id, speaker.DeviceId, action));

    private SpeakerView View(Speaker speaker)
    {
        var has = DevicesOf(speaker);
        return new SpeakerView(
            speaker.Id, speaker.Name, speaker.Room, devices.IsConnected(speaker.DeviceId),
            speaker.AppliedRevision >= speaker.Revision, speaker.WakeWords, speaker.Volume, speaker.Sounds, speaker.FollowUp,
            speaker.Microphone, speaker.Loudspeaker, has.Microphones, has.Loudspeakers, speaker.Version, speaker.Problem, speaker.ReportedAt);
    }

    /// <summary>
    /// The account a new speaker belongs to, what the household calls it, and every account whose
    /// speakers this person looks after: that one, and their own.
    /// </summary>
    private static async Task<(Guid Home, string? Name, IReadOnlyList<Guid> Accounts)> HomeAsync(FamiliarDbContext context, Guid accountId, CancellationToken ct)
    {
        // The home's account has to be in the household still, whatever the household's row says.
        var home = await (
            from me in context.HouseholdMembers
            join h in context.Households on me.HouseholdId equals h.Id
            join m in context.HouseholdMembers on new { Account = h.HomeAccountId, h.Id } equals new { Account = (Guid?)m.AccountId, Id = m.HouseholdId }
            where me.AccountId == accountId
            select new { m.AccountId, m.Name }).FirstOrDefaultAsync(ct);
        return home is null || home.AccountId == accountId
            ? (accountId, home?.Name, [accountId])
            : (home.AccountId, home.Name, [home.AccountId, accountId]);
    }

    private static async Task<Speaker?> FindAsync(FamiliarDbContext context, Guid accountId, Guid id, CancellationToken ct)
    {
        var (_, _, accounts) = await HomeAsync(context, accountId, ct);
        return await context.Speakers.FirstOrDefaultAsync(s => s.Id == id && accounts.Contains(s.AccountId), ct);
    }

    private static SoundDevices DevicesOf(Speaker speaker) =>
        JsonSerializer.Deserialize<SoundDevices>(speaker.DevicesJson, Json) is { Microphones: not null, Loudspeakers: not null } has ? has : new SoundDevices([], []);

    private static IReadOnlyList<SoundDevice> Devices(IReadOnlyList<SoundDevice>? said) =>
    [
        .. (said ?? []).Where(d => !string.IsNullOrWhiteSpace(d.Id) && d.Id.Length <= Speaker.MaxDevice && !string.IsNullOrWhiteSpace(d.Name))
            .Take(MaxDevices).Select(d => d with { Name = Cut(d.Name.Trim(), 100) }),
    ];

    private static string Device(string? wanted, string now, IReadOnlyList<SoundDevice> has) =>
        wanted is null || wanted == now ? now
        : wanted == Speaker.DefaultDevice || has.Any(d => d.Id == wanted) ? wanted
        : throw new SpeakerException("That speaker doesn't have that microphone or loudspeaker.");

    private static string Name(string? name) =>
        name?.Trim() is { Length: > 0 and <= Speaker.MaxName } cleaned && Names().IsMatch(cleaned)
            ? cleaned
            : throw new SpeakerException($"Give it a name: up to {Speaker.MaxName} letters, numbers and spaces.");

    private static string? Room(string? room) =>
        string.IsNullOrWhiteSpace(room) ? null
        : room.Trim() is { Length: <= Speaker.MaxRoom } cleaned && Names().IsMatch(cleaned) ? cleaned
        : throw new SpeakerException($"A room's name is up to {Speaker.MaxRoom} letters, numbers and spaces.");

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];

    /// <summary>Plain names only: the room is put in what the model is told, so it can't be an instruction.</summary>
    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{M}\p{N} .,&/'’()_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Names();
}
