using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Familiar.Server.Conversation;

/// <summary>One server-sent event, already framed for the wire.</summary>
public sealed record ServerSentEvent(string Id, string Type, string Frame);

/// <summary>
/// Where a conversation is had (docs/SPEAKERS.md): an account's phones and browsers are one place,
/// wherever they are, and each of its speakers is another.
/// </summary>
/// <param name="AccountId">Whose familiar.</param>
/// <param name="SpeakerId">The speaker, if it's one.</param>
public readonly record struct Place(Guid AccountId, Guid? SpeakerId = null);

/// <summary>
/// Every open event stream, grouped by place (PLAN.md §3.1). A turn publishes to its place's channel
/// once, and everything open there receives it: a question in the kitchen doesn't cut off the answer
/// in the living room.
/// </summary>
public sealed class ConversationHub
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly ConcurrentDictionary<Place, PlaceChannel> _places = new();

    // Event ids carry the process's epoch, so a Last-Event-ID from before a restart is recognised
    // as unknown (and the client told to resync) instead of being mistaken for a recent one.
    private readonly string _epoch = Guid.NewGuid().ToString("N")[..8];

    public PlaceChannel For(Place place) => _places.GetOrAdd(place, _ => new PlaceChannel(_epoch));

    /// <summary>The account's phones and browsers.</summary>
    public PlaceChannel For(Guid accountId) => For(new Place(accountId));

    /// <summary>The account's speakers that are there to say something.</summary>
    public IReadOnlyList<Guid> Speakers(Guid accountId) =>
        [.. _places.Where(p => p.Key.AccountId == accountId && p.Key.SpeakerId is not null && p.Value.Here).Select(p => p.Key.SpeakerId!.Value)];

    /// <summary>The account's speakers that are connected at this moment.</summary>
    public IReadOnlyList<Guid> ListeningSpeakers(Guid accountId) =>
        [.. _places.Where(p => p.Key.AccountId == accountId && p.Key.SpeakerId is not null && p.Value.Listening).Select(p => p.Key.SpeakerId!.Value)];

    /// <summary>Whether anything of the account's is open anywhere: a tab, the app, a speaker.</summary>
    public bool Listening(Guid accountId) => _places.Any(p => p.Key.AccountId == accountId && p.Value.Listening);

    /// <summary>Tells every place something that's the account's, not one conversation's: its timers, its shopping list.</summary>
    public void Publish(Guid accountId, string type, object payload)
    {
        foreach (var place in _places.Where(p => p.Key.AccountId == accountId))
        {
            place.Value.Publish(type, payload);
        }
    }

    /// <summary>Frames an event that belongs to one connection only (no id, so it's never replayed).</summary>
    public static string Frame(string type, object payload) =>
        $"event: {type}\ndata: {JsonSerializer.Serialize(payload, Json)}\n\n";
}

/// <summary>
/// One place's live conversation: its subscribers, a replay buffer for reconnects, and the turn
/// that's currently running.
/// </summary>
public sealed class PlaceChannel(string epoch)
{
    /// <summary>
    /// Events kept for replay. A reply is a few hundred deltas, so this covers a reconnect in the
    /// middle of a long one; anything further behind gets a resync.
    /// </summary>
    private const int ReplayCapacity = 1024;

    /// <summary>
    /// A subscriber this far behind isn't reading; it's dropped and its client reconnects and
    /// replays, rather than the server buffering without bound.
    /// </summary>
    private const int SubscriberBuffer = 2048;

    private readonly Lock _gate = new();
    private readonly Queue<ServerSentEvent> _replay = new();
    private readonly List<Channel<ServerSentEvent>> _subscribers = [];
    private long _sequence;

    /// <summary>A speaker gone for less than this has only lost its connection, and hears what it missed when it's back.</summary>
    private static readonly TimeSpan Away = TimeSpan.FromMinutes(1);

    private long? _leftAt;

    /// <summary>Whether it's open now, or was a moment ago.</summary>
    internal bool Here
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count > 0 || (_leftAt is { } left && Stopwatch.GetElapsedTime(left) < Away);
            }
        }
    }

    /// <summary>Whether anything has the conversation open: a tab, the app, a speaker.</summary>
    public bool Listening
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count > 0;
            }
        }
    }

    /// <summary>Serialises turn starts and interrupts here.</summary>
    internal SemaphoreSlim TurnGate { get; } = new(1, 1);

    internal CancellationTokenSource? TurnCancellation { get; set; }

    internal Task? TurnTask { get; set; }

    public void Publish(string type, object payload)
    {
        var data = JsonSerializer.Serialize(payload, ConversationHub.Json);

        lock (_gate)
        {
            var id = $"{epoch}-{++_sequence}";
            var item = new ServerSentEvent(id, type, $"id: {id}\nevent: {type}\ndata: {data}\n\n");

            _replay.Enqueue(item);
            if (_replay.Count > ReplayCapacity)
            {
                _replay.Dequeue();
            }

            for (var i = _subscribers.Count - 1; i >= 0; i--)
            {
                if (!_subscribers[i].Writer.TryWrite(item))
                {
                    _subscribers[i].Writer.TryComplete();
                    _subscribers.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// Starts receiving events. With a <paramref name="lastEventId"/> (a reconnect), the events
    /// after it are replayed first - or, if they're no longer held, the subscription asks for a resync.
    /// </summary>
    public Subscription Subscribe(string? lastEventId)
    {
        var channel = Channel.CreateBounded<ServerSentEvent>(new BoundedChannelOptions(SubscriberBuffer)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        lock (_gate)
        {
            List<ServerSentEvent> replay = [];
            var resync = false;

            if (!string.IsNullOrEmpty(lastEventId))
            {
                if (!TryParseId(lastEventId, out var sequence))
                {
                    // From before a restart, or not ours: nothing it refers to is still held.
                    resync = true;
                }
                else if (sequence < _sequence)
                {
                    // Missed something. Replayable only if the buffer still reaches back that far.
                    if (_replay.Count > 0 && SequenceOf(_replay.Peek()) <= sequence + 1)
                    {
                        replay.AddRange(_replay.Where(e => SequenceOf(e) > sequence));
                    }
                    else
                    {
                        resync = true;
                    }
                }
            }

            _subscribers.Add(channel);
            return new Subscription(this, channel, replay, resync);
        }
    }

    internal void Unsubscribe(Channel<ServerSentEvent> channel)
    {
        lock (_gate)
        {
            _subscribers.Remove(channel);
            _leftAt = Stopwatch.GetTimestamp();
        }

        channel.Writer.TryComplete();
    }

    private bool TryParseId(string id, out long sequence)
    {
        sequence = 0;
        var dash = id.IndexOf('-', StringComparison.Ordinal);
        return dash > 0
            && id.AsSpan(0, dash).SequenceEqual(epoch)
            && long.TryParse(id.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
    }

    private static long SequenceOf(ServerSentEvent e) =>
        long.Parse(e.Id.AsSpan(e.Id.IndexOf('-', StringComparison.Ordinal) + 1), CultureInfo.InvariantCulture);
}

public sealed class Subscription(
    PlaceChannel owner,
    Channel<ServerSentEvent> channel,
    IReadOnlyList<ServerSentEvent> replay,
    bool resync) : IDisposable
{
    public ChannelReader<ServerSentEvent> Reader => channel.Reader;

    /// <summary>Events the client missed while disconnected, to send before anything new.</summary>
    public IReadOnlyList<ServerSentEvent> Replay { get; } = replay;

    /// <summary>The client missed more than can be replayed; it should reload history.</summary>
    public bool Resync { get; } = resync;

    public void Dispose() => owner.Unsubscribe(channel);
}
