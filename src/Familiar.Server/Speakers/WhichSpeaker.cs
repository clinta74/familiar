using System.Collections.Concurrent;
using Familiar.Agent.Tools;
using Familiar.Server.Conversation;

namespace Familiar.Server.Speakers;

/// <param name="Clear">How far the wake word stood out from the room's quiet, in dB.</param>
/// <param name="AgoMs">How long ago it was heard: speakers' clocks needn't agree.</param>
public sealed record SpeakerWokenRequest(double Clear, int AgoMs);

/// <param name="Yours">Whether to answer. If not, another speaker heard it better, and is.</param>
public sealed record SpeakerWokenView(bool Yours);

/// <summary>
/// Which speaker answers, when several of a home's hear the same wake word (docs/SPEAKERS.md, section 7):
/// the one it was clearest to. Only in memory, as it's over in a quarter of a second.
/// </summary>
public sealed class WhichSpeaker(ConversationHub hub, SpeakerStore speakers, TimeProvider clock, ILogger<WhichSpeaker> logger)
{
    /// <summary>How long the first to say so waits for the others, if they haven't all said by then.</summary>
    internal static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(250);

    /// <summary>Heard this close together, it's one person saying it once.</summary>
    internal static readonly TimeSpan SameWords = TimeSpan.FromMilliseconds(700);

    /// <summary>Recordings that began this close together, with the same words in, are one request. Said once, they begin within a tenth of a second.</summary>
    internal static readonly TimeSpan SameRequest = TimeSpan.FromSeconds(1);

    /// <summary>Two this close, in dB, heard it as well as each other.</summary>
    internal const double Level = 1;

    /// <summary>A recording that began this soon after the wake word is what came after it: a speaker waits 8 seconds.</summary>
    private static readonly TimeSpan StillAsking = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan Kept = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<Guid, Home> _homes = new();

    private sealed class Home
    {
        public List<Wake> Wakes { get; } = [];

        public List<Said> Recent { get; } = [];

        /// <summary>The speaker that last answered.</summary>
        public Guid? Last { get; set; }

        /// <summary>When each was last told to answer.</summary>
        public Dictionary<Guid, DateTimeOffset> Told { get; } = [];
    }

    /// <summary>One wake word, and who heard it.</summary>
    private sealed class Wake(DateTimeOffset at)
    {
        public DateTimeOffset At { get; } = at;

        public List<(Guid Speaker, double Clear, DateTimeOffset At)> Heard { get; } = [];

        public TaskCompletionSource Everyone { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<Guid> Winner { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Said(Guid Speaker, DateTimeOffset Began, IReadOnlyList<string> Words);

    /// <summary>
    /// Tells each of the account's speakers whether it's the only one, when one comes or goes: with
    /// nobody to compare with, it answers at once and doesn't ask.
    /// </summary>
    public void Count(Guid accountId)
    {
        var here = hub.ListeningSpeakers(accountId);
        foreach (var speaker in here)
        {
            hub.For(new Place(accountId, speaker)).Publish(
                EventTypes.Speaker, new SpeakerEvent(speaker, null, here.Count > 1 ? SpeakerActions.Others : SpeakerActions.Alone));
        }
    }

    /// <summary>A speaker heard the wake word. Whether it's the one to answer, as soon as that's known.</summary>
    public async Task<bool> AnswersAsync(Place place, double clear, TimeSpan ago, CancellationToken ct)
    {
        var speaker = place.SpeakerId!.Value;
        var now = clock.GetUtcNow();
        var at = now - ago;
        var home = _homes.GetOrAdd(place.AccountId, _ => new Home());
        Wake wake;
        lock (home)
        {
            home.Wakes.RemoveAll(w => now - w.At > Kept);

            // The same speaker again is the wake word said again.
            if (home.Wakes.Where(w => (w.At - at).Duration() <= SameWords && w.Heard.TrueForAll(h => h.Speaker != speaker))
                .MinBy(w => (w.At - at).Duration()) is { } before)
            {
                wake = before;
            }
            else
            {
                wake = new Wake(at);
                home.Wakes.Add(wake);
                _ = DecideAsync(place.AccountId, home, wake);
            }

            // Too late to be chosen, it still hears that another was.
            wake.Heard.Add((speaker, clear, at));
            if (wake.Heard.Count >= hub.ListeningSpeakers(place.AccountId).Count)
            {
                wake.Everyone.TrySetResult();
            }
        }

        return await wake.Winner.Task.WaitAsync(ct) == speaker;
    }

    // Nobody's request to wait on: the first to ask may have gone, and the others still need to know.
    private async Task DecideAsync(Guid accountId, Home home, Wake wake)
    {
        await Task.WhenAny(wake.Everyone.Task, Task.Delay(Wait, clock));
        List<(Guid Speaker, double Clear, DateTimeOffset At)> heard;
        Guid winner;
        lock (home)
        {
            heard = [.. wake.Heard];
            winner = Clearest(heard.ConvertAll(h => (h.Speaker, h.Clear)), home.Last);
            home.Last = winner;
            home.Told[winner] = wake.At;
        }

        wake.Winner.SetResult(winner);
        try
        {
            await ExplainAsync(accountId, heard, winner);
        }
        catch (Exception exception)
        {
            // It's decided, and only the telling of it that failed.
            logger.NotExplained(exception);
        }
    }

    /// <summary>The one it was clearest to; of those as good as level with it, the one last spoken to.</summary>
    internal static Guid Clearest(IReadOnlyList<(Guid Speaker, double Clear)> heard, Guid? last)
    {
        var best = heard.MaxBy(h => h.Clear);
        return heard.Any(h => h.Speaker == last && best.Clear - h.Clear <= Level) ? last!.Value : best.Speaker;
    }

    // The numbers, to set the limits above by: in the log, and for whoever's watching the rooms in the account's chat.
    private async Task ExplainAsync(Guid accountId, List<(Guid Speaker, double Clear, DateTimeOffset At)> heard, Guid winner)
    {
        if (heard.Count < 2)
        {
            return;
        }

        var named = new List<(SpokenThrough Through, double Clear, double AfterMs)>();
        foreach (var (speaker, clear, at) in heard)
        {
            if (await speakers.ThroughAsync(new Place(accountId, speaker), CancellationToken.None) is { } through)
            {
                named.Add((through, clear, (at - heard.Min(h => h.At)).TotalMilliseconds));
            }
        }

        logger.Chosen(string.Join(", ", named.Select(n => FormattableString.Invariant($"{n.Through.Name} {n.Clear:0.0} dB +{n.AfterMs:0} ms{(n.Through.SpeakerId == winner ? " (answers)" : "")}"))));
        if (named.Find(n => n.Through.SpeakerId == winner) is { Through: { } chosen } best)
        {
            foreach (var other in named.Where(n => n.Through.SpeakerId != winner))
            {
                new RoomView(hub.For(accountId), other.Through, clock).Note(FormattableString.Invariant(
                    $"It heard that too, and left it to {chosen.Name}: {other.Clear:0} dB clear of the room, and {best.Clear:0} there"));
            }
        }
    }

    /// <summary>
    /// Catches what gets past that: the server was slow to say, and each speaker went ahead. True if
    /// another has sent the same request already, and this one is to be dropped. Not if both were told to
    /// answer: then they've been told apart, and are two people asking much the same.
    /// </summary>
    /// <param name="place">The speaker.</param>
    /// <param name="began">When its recording began.</param>
    /// <param name="text">The words in it.</param>
    public bool HeardElsewhere(Place place, DateTimeOffset began, string text)
    {
        var (speaker, words) = (place.SpeakerId!.Value, Words(text));
        var home = _homes.GetOrAdd(place.AccountId, _ => new Home());
        lock (home)
        {
            home.Recent.RemoveAll(s => (began - s.Began).Duration() > TimeSpan.FromMinutes(1));
            bool Told(Guid speaker) => home.Told.TryGetValue(speaker, out var at) && began - at is var since && since > -SameRequest && since < StillAsking;
            if (home.Recent.Exists(s => s.Speaker != speaker && (s.Began - began).Duration() <= SameRequest && Alike(s.Words, words) && !(Told(s.Speaker) && Told(speaker))))
            {
                return true;
            }

            home.Recent.Add(new Said(speaker, began, words));
            return false;
        }
    }

    /// <summary>How long a speaker's recording is: 16-bit, 16,000 a second, after a 44-byte header.</summary>
    public static TimeSpan LengthOf(byte[] wav) => TimeSpan.FromSeconds(Math.Max(0, wav.Length - 44) / 32_000.0);

    private static List<string> Words(string text) =>
        [.. text.ToLowerInvariant().Split([' ', '.', ',', '!', '?', ';', ':', '-'], StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>More than four words in five the same: two microphones don't always make the same of it, but "the kitchen light" isn't "the office light".</summary>
    private static bool Alike(IReadOnlyList<string> one, IReadOnlyList<string> other)
    {
        var left = other.ToList();
        var both = one.Count(left.Remove);
        return both * 2 > (one.Count + other.Count) * 0.8;
    }
}

internal static partial class WhichSpeakerLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Heard by several speakers: {Heard}")]
    public static partial void Chosen(this ILogger logger, string heard);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't say which speaker answered, and why")]
    public static partial void NotExplained(this ILogger logger, Exception exception);
}
