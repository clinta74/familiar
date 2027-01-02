namespace Familiar.Domain.Conversations;

/// <summary>A stretch of talk between an account and its familiar.</summary>
public sealed class Conversation
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid AccountId { get; init; }

    /// <summary>The speaker in a room it's with; null for the one the account's phones and browsers share.</summary>
    public Guid? SpeakerId { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset LastMessageAt { get; set; }

    /// <summary>
    /// How far the memory pass has read: messages created after this haven't been looked at for
    /// things worth remembering yet.
    /// </summary>
    public DateTimeOffset? MemoryCheckedAt { get; set; }

    public List<Message> Messages { get; } = [];
}
