using Familiar.Domain.Conversations;
using Familiar.Domain.Familiars;
using Familiar.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Familiar.Server.Conversation;

/// <summary>
/// Conversations, messages and familiar profiles. A singleton over the context factory, because
/// turns run in the background, outside any request scope.
/// </summary>
public sealed class ConversationStore(IDbContextFactory<FamiliarDbContext> factory, TimeProvider clock)
{
    /// <summary>The account's most recently active conversation, started if there isn't one.</summary>
    public async Task<Domain.Conversations.Conversation> CurrentAsync(Guid accountId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var current = await db.Conversations.AsNoTracking()
            .Where(c => c.AccountId == accountId)
            .OrderByDescending(c => c.LastMessageAt)
            .FirstOrDefaultAsync(ct);

        return current ?? await StartAsync(accountId, ct);
    }

    public async Task<Domain.Conversations.Conversation> StartAsync(Guid accountId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow();
        var conversation = new Domain.Conversations.Conversation { AccountId = accountId, StartedAt = now, LastMessageAt = now };
        db.Conversations.Add(conversation);
        await db.SaveChangesAsync(ct);
        return conversation;
    }

    public async Task<Message> AddAsync(Message message, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Messages.Add(message);
        await db.Conversations
            .Where(c => c.Id == message.ConversationId)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.LastMessageAt, message.CreatedAt), ct);
        await db.SaveChangesAsync(ct);
        return message;
    }

    /// <summary>How many older messages drop out of the history at a time (BACKLOG item 37).</summary>
    public const int HistoryStep = 6;

    /// <summary>
    /// The messages before <paramref name="excluding"/>, oldest first: at least <paramref name="limit"/>
    /// of them, and fewer than <paramref name="limit"/> + <see cref="HistoryStep"/>. The oldest drop out
    /// <see cref="HistoryStep"/> at a time rather than one a turn, so the history's start - and so the
    /// prompt the model server has cached - stays the same for several turns (BACKLOG item 37).
    /// </summary>
    public async Task<IReadOnlyList<Message>> HistoryAsync(Guid conversationId, Guid excluding, int limit, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var messages = db.Messages.AsNoTracking().Where(m => m.ConversationId == conversationId && m.Id != excluding);
        var count = await messages.CountAsync(ct);
        var skip = count <= limit ? 0 : (count - limit) / HistoryStep * HistoryStep;
        return await messages
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .Skip(skip)
            .ToListAsync(ct);
    }

    /// <summary>
    /// What the tools found for <paramref name="history"/>'s replies, by reply id (<see cref="ToolNotes"/>),
    /// and whether anyone else's words are among them: a look-up's result, or a message or reminder
    /// from someone in the household, which counts for as many replies.
    /// </summary>
    public async Task<(IReadOnlyDictionary<Guid, string> Notes, bool Outside)> ToolNotesAsync(
        Guid accountId, IReadOnlyList<Message> history, CancellationToken ct)
    {
        var replies = history.Where(m => m.Role == MessageRole.Assistant).Select(m => (Guid?)m.Id).ToList();
        if (replies.Count == 0)
        {
            return (new Dictionary<Guid, string>(), false);
        }

        // From the first of them on: the index on (account, time) narrows it to the conversation's recent runs.
        var since = history[0].CreatedAt.AddMinutes(-5);
        await using var db = await factory.CreateDbContextAsync(ct);
        var runs = await db.ToolInvocations.AsNoTracking()
            .Where(t => t.AccountId == accountId && t.CreatedAt >= since && replies.Contains(t.ReplyId)
                && t.Outcome == Domain.Tools.ToolOutcome.Succeeded
                && (t.Risk == Domain.Tools.ToolRisk.Read || t.Risk == Domain.Tools.ToolRisk.LookUp))
            .ToListAsync(ct);
        var (notes, outside) = ToolNotes.For(history, runs);
        var latest = replies.TakeLast(ToolNotes.OutsideReplies).ToList();
        return (notes, outside
            || await db.HouseholdMessages.AnyAsync(m => m.ToAccountId == accountId && latest.Contains(m.Id), ct)
            || await db.ScheduledJobs.AnyAsync(j => j.AccountId == accountId && j.SetBy != null && latest.Contains(j.Id), ct));
    }

    /// <summary>
    /// What was read from the pictures of <paramref name="history"/>'s latest user messages (BACKLOG
    /// item 43), by message id: only those <see cref="PictureReader.Recent"/> keeps, and only read ones.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, string>> PictureReadingsAsync(Guid accountId, IReadOnlyList<Message> history, CancellationToken ct)
    {
        var recent = PictureReader.Recent(history);
        if (recent.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        var images = recent.Select(m => m.ImageId!.Value).ToList();
        await using var db = await factory.CreateDbContextAsync(ct);
        var readings = await db.MessageImages.AsNoTracking()
            .Where(i => i.AccountId == accountId && images.Contains(i.Id) && i.Reading != null)
            .Select(i => new { i.Id, i.Reading })
            .ToDictionaryAsync(i => i.Id, i => i.Reading!, ct);
        return recent.Where(m => readings.ContainsKey(m.ImageId!.Value)).ToDictionary(m => m.Id, m => readings[m.ImageId!.Value]);
    }

    /// <summary>Keeps what was read from a picture (see <see cref="MessageImage.Reading"/>).</summary>
    public async Task SetImageReadingAsync(Guid accountId, Guid imageId, string reading, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.MessageImages.Where(i => i.Id == imageId && i.AccountId == accountId)
            .ExecuteUpdateAsync(i => i.SetProperty(x => x.Reading, reading), ct);
    }

    /// <summary>A user message's words as the model was given them (see <see cref="Message.PromptText"/>).</summary>
    public async Task SetPromptTextAsync(Guid messageId, string promptText, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Messages.Where(m => m.Id == messageId).ExecuteUpdateAsync(m => m.SetProperty(x => x.PromptText, promptText), ct);
    }

    /// <summary>The current conversation's latest messages, oldest first, for a client opening the app.</summary>
    public async Task<IReadOnlyList<Message>> RecentAsync(Guid accountId, int limit, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var conversationId = await db.Conversations
            .Where(c => c.AccountId == accountId)
            .OrderByDescending(c => c.LastMessageAt)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(ct);

        if (conversationId is null)
        {
            return [];
        }

        var recent = await db.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId)
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Take(limit)
            .ToListAsync(ct);

        recent.Reverse();
        return recent;
    }

    /// <summary>
    /// Cuts a reply down to what the user heard before talking over it, and marks it interrupted.
    /// Null if there's no such reply on this account, or nothing to cut.
    /// </summary>
    public async Task<Message?> TruncateReplyAsync(Guid accountId, Guid replyId, string heard, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var reply = await db.Messages
            .Where(m => m.Id == replyId && m.Role == MessageRole.Assistant)
            .Join(db.Conversations.Where(c => c.AccountId == accountId), m => m.ConversationId, c => c.Id, (m, _) => m)
            .SingleOrDefaultAsync(ct);

        if (reply is null || HeardPart(reply.Content, heard) is not { } text)
        {
            return null;
        }

        reply.Content = text;
        reply.Interrupted = true;
        await db.SaveChangesAsync(ct);
        return reply;
    }

    /// <summary>
    /// The start of <paramref name="content"/> that was heard: as many of its words as
    /// <paramref name="heard"/> has. Counted rather than copied, because the player rebuilds what
    /// was heard from the speech's word timings, which drop punctuation and symbols ("hf_tester" is
    /// said as "hftester"); the stored reply keeps its own spelling. Null when it was all heard.
    /// </summary>
    internal static string? HeardPart(string content, string heard)
    {
        var count = heard.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        var end = 0;
        for (var word = 0; word < count; word++)
        {
            while (end < content.Length && char.IsWhiteSpace(content[end]))
            {
                end++;
            }

            if (end == content.Length)
            {
                return null;
            }

            while (end < content.Length && !char.IsWhiteSpace(content[end]))
            {
                end++;
            }
        }

        return content[end..].Trim().Length == 0 ? null : content[..end].Trim();
    }

    /// <summary>What the familiar said last in the current conversation, for the echo guard.</summary>
    public async Task<string?> LastReplyAsync(Guid accountId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Messages
            .Where(m => m.Role == MessageRole.Assistant)
            .Join(db.Conversations.Where(c => c.AccountId == accountId), m => m.ConversationId, c => c.Id, (m, _) => m)
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => m.Content)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>When the user and the familiar last exchanged anything before a moment, across conversations.</summary>
    public async Task<DateTimeOffset?> LastMessageAtAsync(Guid accountId, DateTimeOffset before, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Messages
            .Where(m => m.CreatedAt < before)
            .Join(db.Conversations.Where(c => c.AccountId == accountId), m => m.ConversationId, c => c.Id, (m, _) => m)
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => (DateTimeOffset?)m.CreatedAt)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Claims the right to greet: true for exactly one caller per <paramref name="gap"/>, however many
    /// tabs connect at once - it's a conditional update, so the database settles the race.
    /// </summary>
    public async Task<bool> TryClaimGreetingAsync(Guid accountId, DateTimeOffset now, TimeSpan gap, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = now - gap;
        return await db.FamiliarProfiles
            .Where(p => p.AccountId == accountId && p.Proactive && (p.LastGreetedAt == null || p.LastGreetedAt < since))
            .ExecuteUpdateAsync(p => p.SetProperty(x => x.LastGreetedAt, now), ct) > 0;
    }

    /// <summary>The account's familiar, created with defaults the first time.</summary>
    public async Task<FamiliarProfile> ProfileAsync(Guid accountId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (await db.FamiliarProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.AccountId == accountId, ct) is { } existing)
        {
            return existing;
        }

        var now = clock.GetUtcNow();
        var profile = new FamiliarProfile { AccountId = accountId, CreatedAt = now, UpdatedAt = now };
        db.FamiliarProfiles.Add(profile);

        try
        {
            await db.SaveChangesAsync(ct);
            return profile;
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another request created it first; theirs is the one.
            await using var retry = await factory.CreateDbContextAsync(ct);
            return await retry.FamiliarProfiles.AsNoTracking().SingleAsync(p => p.AccountId == accountId, ct);
        }
    }

    public async Task<FamiliarProfile> SaveProfileAsync(FamiliarProfile profile, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        profile.UpdatedAt = clock.GetUtcNow();
        db.FamiliarProfiles.Update(profile);
        await db.SaveChangesAsync(ct);
        return profile;
    }

    public async Task<string> CalledAsync(Guid accountId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Accounts.Where(a => a.Id == accountId)
            .Select(a => db.HouseholdMembers.Where(m => m.AccountId == accountId).Select(m => m.Name).FirstOrDefault() ?? a.Username).SingleAsync(ct);
    }

    /// <summary>A picture to send (BACKLOG item 35), kept for its owner; unsent ones over a day old go as it's added.</summary>
    public async Task<MessageImage> AddImageAsync(Guid accountId, byte[] bytes, int width, int height, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var stale = clock.GetUtcNow().AddDays(-1);
        await db.MessageImages
            .Where(i => i.AccountId == accountId && i.CreatedAt < stale && !db.Messages.Any(m => m.ImageId == i.Id))
            .ExecuteDeleteAsync(ct);

        var image = new MessageImage { AccountId = accountId, Bytes = bytes, Width = width, Height = height, CreatedAt = clock.GetUtcNow() };
        db.MessageImages.Add(image);
        await db.SaveChangesAsync(ct);
        return image;
    }

    /// <summary>Whether a picture is theirs and not yet sent with a message.</summary>
    public async Task<bool> OwnsUnsentImageAsync(Guid accountId, Guid imageId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.MessageImages.AnyAsync(i => i.Id == imageId && i.AccountId == accountId && !db.Messages.Any(m => m.ImageId == i.Id), ct);
    }

    /// <summary>A picture's bytes, if it's theirs.</summary>
    public async Task<byte[]?> ImageAsync(Guid accountId, Guid imageId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.MessageImages.Where(i => i.Id == imageId && i.AccountId == accountId).Select(i => i.Bytes).FirstOrDefaultAsync(ct);
    }
}
