using System.Collections.Concurrent;
using Familiar.Domain.Expression;
using Familiar.Server.Conversation;
using Familiar.Server.Notifications;

namespace Familiar.Server.Households;

/// <summary>
/// Has each recipient's familiar say the messages sent to them, word for word, and tells their
/// browsers and phones. In the background, never in the turn that sent it: saying something waits for
/// the reply in progress there, and two people messaging each other mid-reply would each wait for the
/// other for good. What's waiting is in the database, so a restart doesn't lose it.
/// </summary>
public sealed class HouseholdDelivery(
    HouseholdStore store, ConversationStore conversations, ConversationTurns turns, ConversationHub hub, PushSender push, TimeProvider clock, ILogger<HouseholdDelivery> logger) : BackgroundService
{
    private static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, Task> _delivering = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var tidied = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (clock.GetUtcNow() - tidied > TimeSpan.FromDays(1))
                {
                    await store.ForgetOldAsync(stoppingToken);
                    await conversations.ForgetRoomsAsync(stoppingToken);
                    tidied = clock.GetUtcNow();
                }

                // Each on its own: one person's long reply doesn't hold up anyone else's messages.
                foreach (var accountId in await store.WaitingForAsync(stoppingToken))
                {
                    if (!_delivering.TryGetValue(accountId, out var running) || running.IsCompleted)
                    {
                        _delivering[accountId] = Task.Run(() => DeliverAsync(accountId, stoppingToken), CancellationToken.None);
                    }
                }

                await store.WaitAsync(LookAgain, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.HouseholdDeliveryFailed(exception);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private async Task DeliverAsync(Guid accountId, CancellationToken ct)
    {
        try
        {
            while (await store.WaitingAsync(accountId, ct) is { Count: > 0 } waiting)
            {
                foreach (var message in waiting)
                {
                    await turns.AnnounceAsync(
                        new Announcement(accountId, Said(message), Emotion.Relaxed, 0.6, Gesture.Nod,
                            new NotifyEvent(message.Id, NotifyKinds.Announcement, message.From, message.Text))
                        {
                            ReplyId = message.Id,
                        }, ct);
                    await store.DeliveredAsync(message.Id, hub.Listening(accountId), ct);
                    await push.NotifyAsync(accountId, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: what's left is said after the restart.
        }
        catch (Exception exception)
        {
            // Tried again when the loop next looks.
            logger.HouseholdDeliveryFailed(exception);
        }
    }

    /// <summary>"Message from Sam: dinner's ready." Whose words they are comes first, so they're never the familiar's own.</summary>
    internal static string Said(WaitingMessage message) =>
        $"Message from {message.From}: {message.Text}{(char.IsPunctuation(message.Text[^1]) ? "" : ".")}";
}
