using System.Collections.Concurrent;
using Familiar.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Familiar.Server.Hooks;

/// <summary>
/// Keeps the MCP servers' tool lists current: each is asked again about once a day. A server's
/// updates are its own business, and until now a tool it added, changed or renamed was only noticed
/// when someone pressed Refresh in Settings. What's new is only listed: the user switches it on.
/// </summary>
public sealed class McpRefresher(
    IDbContextFactory<FamiliarDbContext> db, McpTools mcp, TimeProvider clock, ILogger<McpRefresher> logger) : BackgroundService
{
    /// <summary>How old a list gets before it's asked for again.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromHours(24);

    /// <summary>How long a server that didn't answer is left before another try.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _tried = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // First, so a server starting up has the minute to itself.
            await Task.Delay(TimeSpan.FromMinutes(1), clock, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await RefreshDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.McpRefreshFailed(exception);
            }
        }
    }

    /// <summary>Asks every server whose list has got old, but one waiting to be signed in to.</summary>
    internal async Task RefreshDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var old = now - Every;
        List<Guid> due;
        await using (var context = await db.CreateDbContextAsync(ct))
        {
            due = await context.McpServers
                .Where(s => !s.SignInNeeded && (s.RefreshedAt == null || s.RefreshedAt < old))
                .Select(s => s.Id)
                .ToListAsync(ct);
        }

        foreach (var id in due.Where(id => !_tried.TryGetValue(id, out var at) || now - at >= Retry))
        {
            _tried[id] = now;
            await mcp.RefreshAsync(id, ct);
        }
    }
}
