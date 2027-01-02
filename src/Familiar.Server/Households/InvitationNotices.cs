using Familiar.Domain.Expression;
using Familiar.Server.Conversation;
using Familiar.Server.Notifications;

namespace Familiar.Server.Households;

/// <summary>
/// Tells someone they've been asked to join a household: nothing else did, unless they happened to
/// open that page of Settings. Their familiar says it, and it's a notification where nothing's open.
/// </summary>
public sealed class InvitationNotices(
    HouseholdStore store, ConversationTurns turns, ConversationHub hub, PushSender push, IHostApplicationLifetime lifetime, ILogger<InvitationNotices> logger)
{
    /// <summary>In the background: it waits for a reply in progress there, and whoever asked shouldn't.</summary>
    public void Tell(Guid accountId, HouseholdInvitationView invitation) =>
        _ = Task.Run(() => TellAsync(accountId, invitation, lifetime.ApplicationStopping), CancellationToken.None);

    private async Task TellAsync(Guid accountId, HouseholdInvitationView invitation, CancellationToken ct)
    {
        try
        {
            // With nowhere open to hear it, it's for a notification, not for finding in the conversation later.
            if (hub.For(accountId).Listening && await store.IsWaitingAsync(invitation.Id, ct))
            {
                await turns.AnnounceAsync(
                    new Announcement(accountId, $"{Title(invitation)}. {Body}", Emotion.Joy, 0.5, Gesture.Nod,
                        new NotifyEvent(invitation.Id, NotifyKinds.Announcement, invitation.InvitedBy, $"{Title(invitation)}.")), ct);
                await store.InvitationHeardAsync(invitation.Id, ct);
            }

            await push.NotifyAsync(accountId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: it's still in Settings, and a notification when they next look.
        }
        catch (Exception exception)
        {
            logger.HouseholdDeliveryFailed(exception);
        }
    }

    /// <summary>Both names are plain ones (<see cref="HouseholdStore"/>), so they can't be read as anything else.</summary>
    internal static string Title(HouseholdInvitationView invitation) => $"{invitation.InvitedBy} has asked you to join {invitation.Household}";

    internal const string Body = "You can say yes in Settings, under Household.";
}
