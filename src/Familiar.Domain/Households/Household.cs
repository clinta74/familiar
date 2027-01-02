namespace Familiar.Domain.Households;

/// <summary>
/// The people who live together, each with an account and a familiar of their own (BACKLOG item 46).
/// What they share hangs off it: sending each other messages, the family calendar
/// and the shopping list.
/// </summary>
public sealed class Household
{
    public const int MaxName = 40;

    /// <summary>A sanity limit, not a feature. Invitations count towards it.</summary>
    public const int MaxMembers = 20;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public required string Name { get; set; }

    /// <summary>
    /// The member whose account is the home's: its speakers are theirs, and everyone in the household
    /// can look after them (docs/SPEAKERS.md). An admin in the household makes it, or picks it. Null until then.
    /// </summary>
    public Guid? HomeAccountId { get; set; }

    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// Someone in a household. An account is in one at a time, so the account is the key. Whoever has
/// been in it longest looks after it: only they can remove someone else. That's worked out, not
/// stored, so there's always one, whoever leaves. Someone whose account is disabled, or the home's
/// account, which nobody signs in as from day to day, only does if there's nobody else.
/// </summary>
public sealed class HouseholdMember
{
    public const int MaxName = 24;

    public Guid AccountId { get; init; }

    public Guid HouseholdId { get; init; }

    /// <summary>What the others call them ("Sam", "Mum"): who messages are to and from. Unique in the household, whatever its case.</summary>
    public required string Name { get; set; }

    public DateTimeOffset JoinedAt { get; init; }
}

/// <summary>Someone asked to join a household, until they say yes or no: nobody is put in one.</summary>
public sealed class HouseholdInvitation
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid HouseholdId { get; init; }

    public Guid AccountId { get; init; }

    /// <summary>Who asked, by the name they had in the household.</summary>
    public required string InvitedBy { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When they were told of it, out loud or by a browser or phone; until then it's offered as a notification.</summary>
    public DateTimeOffset? NotifiedAt { get; set; }
}

/// <summary>
/// An event on the family calendar. It's the household's, not whoever added it: it stays if they
/// leave, and anyone in the household can take it off.
/// </summary>
public sealed class HouseholdEvent
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid HouseholdId { get; init; }

    /// <summary>Who added it; null once their account is gone.</summary>
    public Guid? AddedByAccountId { get; init; }

    /// <summary>Their name when they did.</summary>
    public required string AddedBy { get; init; }

    public required string Title { get; init; }

    public DateTimeOffset StartsAt { get; init; }

    public DateTimeOffset EndsAt { get; init; }

    /// <summary>A whole-day event; its times are UTC midnight to midnight of its date, as on any calendar here.</summary>
    public bool AllDay { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// A message from one member to another: their familiar says it, and it waits until it has. One to
/// everyone is one of these for each.
/// </summary>
public sealed class HouseholdMessage
{
    public const int MaxText = 500;

    /// <summary>Also the id of the reply that says it in the recipient's conversation, so the two can be matched.</summary>
    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>Null once their account is gone.</summary>
    public Guid? FromAccountId { get; init; }

    /// <summary>Their name when they sent it.</summary>
    public required string FromName { get; init; }

    public Guid ToAccountId { get; init; }

    public required string Text { get; init; }

    public DateTimeOffset SentAt { get; init; }

    /// <summary>When the recipient's familiar was given it to say; null while it waits.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>
    /// When it was said with somewhere open to hear it, or a browser or phone was told of it; until
    /// then it's offered as a notification, however late.
    /// </summary>
    public DateTimeOffset? NotifiedAt { get; set; }
}
