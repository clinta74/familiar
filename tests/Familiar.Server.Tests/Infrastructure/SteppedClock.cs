namespace Familiar.Server.Tests.Infrastructure;

/// <summary>The real time, and as far ahead of it as a test steps.</summary>
public sealed class SteppedClock : TimeProvider
{
    private TimeSpan _ahead;

    public void Step(TimeSpan by) => _ahead += by;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _ahead;
}
