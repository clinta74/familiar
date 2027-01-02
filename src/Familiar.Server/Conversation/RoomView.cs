using Familiar.Agent.Tools;
using Familiar.Domain.Conversations;
using Familiar.Server.Tools;

namespace Familiar.Server.Conversation;

/// <summary>
/// What's said to a speaker and what it does about it, shown in the chat of the account it belongs to
/// (docs/SPEAKERS.md): a room can't show its own. Only shown: it isn't said there, isn't part of
/// that conversation, and interrupts nothing.
/// </summary>
public sealed class RoomView(PlaceChannel chat, SpokenThrough through, TimeProvider clock)
{
    private readonly List<ToolUseView> _did = [];
    private MessageView? _reply;
    private bool _over;

    public void Said(Message message) => Show(MessageView.From(message), done: true);

    /// <summary>Something to know about that isn't a message: it woke, and nobody said anything.</summary>
    public void Note(string text) => Show(Blank(Guid.CreateVersion7()) with { Text = $"({text})" }, done: true);

    /// <summary>It's working on a reply.</summary>
    public void Thinking(Guid replyId) => Update(_reply = Blank(replyId), done: false);

    public void Started(string callId, string tool)
    {
        _did.Add(new ToolUseView(callId, tool, Running: true, Ok: false, null));
        Update(_reply, done: false);
    }

    public void Finished(string callId, string tool, bool ok, string? summary)
    {
        _did.RemoveAll(t => t.CallId == callId);
        _did.Add(new ToolUseView(callId, tool, Running: false, ok, summary));
        Update(_reply, done: false);
    }

    public void Replied(Message reply)
    {
        Update(MessageView.From(reply), done: true);
        _over = true;
    }

    /// <summary>Nothing more is coming, if nothing said so yet: it was cut off, or couldn't answer, and <paramref name="why"/>.</summary>
    public void Over(string? why = null)
    {
        if (!_over && _reply is not null)
        {
            Update(why is null ? _reply : _reply with { Text = $"({why})" }, done: true);
            _over = true;
        }
    }

    private MessageView Blank(Guid id) => new(id, MessageRole.Assistant, "", null, null, false, clock.GetUtcNow());

    private void Update(MessageView? reply, bool done)
    {
        if (reply is not null)
        {
            Show(reply with { Tools = _did.Count > 0 ? [.. _did] : null }, done);
        }
    }

    private void Show(MessageView message, bool done) =>
        chat.Publish(EventTypes.Room, new RoomEvent(message with { Room = through.Where }, done));
}
