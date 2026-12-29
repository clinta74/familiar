namespace Familiar.Domain.Shopping;

/// <summary>
/// One thing on a shopping list - the household's, or an account's own: added by voice ("add milk"), on the website or in the
/// app, and ticked off when got - kept, struck through, until the ticked ones are cleared.
/// </summary>
public sealed class ShoppingItem
{
    public const int MaxText = 120;

    /// <summary>A sanity limit, not a feature: the household's list and each account's own, apart.</summary>
    public const int MaxPerList = 200;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>Whose it is, if only they see it; null when it's the household's.</summary>
    public Guid? AccountId { get; set; }

    /// <summary>The household whose list it's on, which everyone in it sees and changes; null when it's one account's own.</summary>
    public Guid? HouseholdId { get; set; }

    /// <summary>Who put it on the household's list, by the name they had then.</summary>
    public string? AddedBy { get; set; }

    /// <summary>What to get, as said: "milk", "AA batteries", "2 tins of tomatoes".</summary>
    public required string Text { get; set; }

    public DateTimeOffset AddedAt { get; init; }

    /// <summary>When it was ticked off; null while it's still to get.</summary>
    public DateTimeOffset? GotAt { get; set; }
}
