using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Familiar.Agent.Llm;
using Familiar.Domain.Conversations;
using Familiar.Domain.Memories;
using Familiar.Persistence;
using Microsoft.EntityFrameworkCore;
using ConversationRecord = Familiar.Domain.Conversations.Conversation;

namespace Familiar.Server.Memories;

public sealed class MemoryOptions
{
    public const string Section = "Memory";

    /// <summary>Picking out memories can be switched off entirely; told memories still work.</summary>
    public bool ExtractFromConversations { get; init; } = true;

    /// <summary>
    /// A conversation is read for memories once it's been quiet this long - so it doesn't compete
    /// with the user for the GPU, and sees whole exchanges rather than half of one.
    /// </summary>
    public int QuietSeconds { get; init; } = 180;

    public int PollSeconds { get; init; } = 60;
}

/// <summary>
/// The background memory pass (PLAN.md §6.6): once a conversation goes quiet, the model reads what's
/// new in it and picks out durable facts about the user, which are stored unless already known.
/// </summary>
/// <remarks>
/// The prompt was tried against familiar-chat before it went in (2026-10-02): from a conversation
/// about night shifts, a daughter and tea it kept "They are a nurse", "They have a daughter named
/// Maya", "They prefer their tea without sugar", and skipped the timer request in the middle; small
/// talk gave nothing, and facts already listed weren't repeated.
/// </remarks>
public sealed partial class MemoryExtractor(
    IDbContextFactory<FamiliarDbContext> db,
    ILlmClient llm,
    MemoryStore memories,
    MemoryOptions options,
    TimeProvider clock,
    ILogger<MemoryExtractor> logger) : BackgroundService
{
    internal const string Instructions = """
        You keep the long-term memory of a personal companion. Read the conversation and pick out
        facts about the user that will still be true and useful in weeks or months: their name, the
        people and pets in their life, their likes and dislikes, routines, work, health matters they
        mention, and plans or dates that matter to them.

        Leave out: small talk, passing moods, anything only relevant today, one-off appointments and
        plans that will soon be over (they're on the calendar), requests made to the companion
        (timers, reminders, questions), anything the companion said about itself, phone
        numbers, addresses and other contact details (they're in the phone's contacts, not for
        remembering), and anything already remembered (listed first).

        Write each fact as one short sentence about the user, in the third person: "Their daughter
        is called Maya." Write dates as dates ("on 9 October"), not "on Friday": the conversation's
        date is given. Only include what the user actually said; never guess. If nothing is worth
        remembering, return an empty list.
        """;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["facts"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
        },
        ["required"] = new JsonArray("facts"),
    };

    /// <summary>The most a single pass reads; a longer conversation is read in several.</summary>
    private const int MaxMessages = 40;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Memories saved without an embedding (in Settings, or while the model was away) get one.
                await memories.EmbedMissingAsync(stoppingToken);
                if (options.ExtractFromConversations)
                {
                    await PassAsync(stoppingToken);
                }

                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.PollSeconds)), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (LlmUnavailableException exception)
            {
                // The model is resting; the conversations will still be there when it's back.
                logger.ModelUnavailable(exception.Message);
                await Task.Delay(TimeSpan.FromMinutes(1), clock, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (Exception exception)
            {
                logger.MemoryPassFailed(exception);
                await Task.Delay(TimeSpan.FromMinutes(1), clock, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    /// <summary>Reads every quiet conversation with something new in it. Returns how many facts were stored.</summary>
    internal async Task<int> PassAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var quietSince = now - TimeSpan.FromSeconds(options.QuietSeconds);

        List<ConversationRecord> due;
        await using (var context = await db.CreateDbContextAsync(ct))
        {
            due = await context.Conversations.AsNoTracking()
                // Not what's said to a speaker: that's anyone in the room, who hasn't agreed to it.
                .Where(c => c.SpeakerId == null && c.LastMessageAt <= quietSince
                    && c.LastMessageAt > now.AddDays(-7)
                    && (c.MemoryCheckedAt == null || c.MemoryCheckedAt < c.LastMessageAt))
                .OrderBy(c => c.LastMessageAt)
                .Take(20)
                .ToListAsync(ct);
        }

        var stored = 0;
        foreach (var conversation in due)
        {
            stored += await ReadAsync(conversation, ct);
        }

        return stored;
    }

    private async Task<int> ReadAsync(ConversationRecord conversation, CancellationToken ct)
    {
        List<Message> messages;
        await using (var context = await db.CreateDbContextAsync(ct))
        {
            var after = conversation.MemoryCheckedAt ?? DateTimeOffset.MinValue;
            messages = await context.Messages.AsNoTracking()
                .Where(m => m.ConversationId == conversation.Id && m.CreatedAt > after)
                .OrderBy(m => m.CreatedAt)
                .Take(MaxMessages)
                .ToListAsync(ct);
        }

        if (messages.Count == 0)
        {
            await MarkAsync(conversation.Id, conversation.LastMessageAt, ct);
            return 0;
        }

        var stored = 0;
        var read = await WithoutContactLookupsAsync(await WithoutHouseholdMessagesAsync(messages, ct), ct);

        // Nothing to learn from a stretch where the user said nothing (announcements, greetings).
        if (read.Any(m => m.Role == MessageRole.User))
        {
            var known = await memories.ListAsync(conversation.AccountId, ct);
            // The date in UTC: conversations don't keep the user's zone, and a day out near midnight
            // is the worst that does.
            var answer = await llm.CompleteJsonAsync(Prompt(known, read, TimeZoneInfo.Utc), Schema, ct);

            foreach (var fact in (answer["facts"] as JsonArray ?? []).Select(f => f?.GetValue<string>()).OfType<string>().Take(10))
            {
                // A phone number is never a memory, however it came up.
                if (HasPhoneNumber(fact))
                {
                    continue;
                }

                if (await memories.AddAsync(conversation.AccountId, fact, MemorySource.Conversation, messages[^1].Id, ct) is not null)
                {
                    stored++;
                }
            }

            logger.MemoriesExtracted(conversation.AccountId, messages.Count, stored);
        }

        await MarkAsync(conversation.Id, messages[^1].CreatedAt, ct);
        return stored;
    }

    /// <summary>
    /// The messages without the ones the familiar passed on from someone in the household (BACKLOG
    /// item 46), messages and reminders: "Message from Sam: I'm off to the dentist" is about Sam, not them.
    /// </summary>
    private async Task<List<Message>> WithoutHouseholdMessagesAsync(List<Message> messages, CancellationToken ct)
    {
        var ids = messages.Select(m => m.Id).ToList();
        await using var context = await db.CreateDbContextAsync(ct);
        var passedOn = await context.HouseholdMessages.Where(m => ids.Contains(m.Id)).Select(m => m.Id)
            .Concat(context.ScheduledJobs.Where(j => ids.Contains(j.Id) && j.SetBy != null).Select(j => j.Id))
            .ToListAsync(ct);
        return passedOn.Count == 0 ? messages : [.. messages.Where(m => !passedOn.Contains(m.Id))];
    }

    /// <summary>
    /// The messages without any exchange where the familiar looked someone up in the phone's contacts
    /// (BACKLOG item 25): the number or address it said came from the contacts, to answer the
    /// question, not for remembering. Told to leave contact details out, the model kept them anyway.
    /// </summary>
    private async Task<List<Message>> WithoutContactLookupsAsync(List<Message> messages, CancellationToken ct)
    {
        var ids = messages.Select(m => (Guid?)m.Id).ToList();
        HashSet<Guid> lookups;
        await using (var context = await db.CreateDbContextAsync(ct))
        {
            lookups = (await context.ToolInvocations.AsNoTracking()
                .Where(t => t.Tool == "contact_details" && ids.Contains(t.ReplyId))
                .Select(t => t.ReplyId!.Value)
                .ToListAsync(ct)).ToHashSet();
        }

        if (lookups.Count == 0)
        {
            return messages;
        }

        var kept = new List<Message>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            // The reply, and the question it answered.
            var answered = i + 1 < messages.Count && lookups.Contains(messages[i + 1].Id) && messages[i].Role == MessageRole.User;
            if (!lookups.Contains(messages[i].Id) && !answered)
            {
                kept.Add(messages[i]);
            }
        }

        return kept;
    }

    /// <summary>Seven or more digits in a run, with the spaces, dashes and brackets numbers are written with - not a date.</summary>
    internal static bool HasPhoneNumber(string text) =>
        DigitRun().Matches(text).Any(m => m.Value.Count(char.IsAsciiDigit) >= 7 && !IsoDate().IsMatch(m.Value));

    [GeneratedRegex(@"\+?\d[\d\s().-]{5,}\d")]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex IsoDate();

    internal static IReadOnlyList<ChatMessage> Prompt(IReadOnlyList<MemoryFact> known, IReadOnlyList<Message> messages, TimeZoneInfo zone)
    {
        var text = new StringBuilder("Already remembered:\n");
        if (known.Count == 0)
        {
            text.Append("(nothing yet)\n");
        }

        foreach (var memory in known)
        {
            text.Append("- ").Append(memory.Text).Append('\n');
        }

        var date = TimeZoneInfo.ConvertTime(messages[0].CreatedAt, zone);
        text.Append(CultureInfo.InvariantCulture, $"\nConversation ({date:dddd d MMMM yyyy}):\n");
        foreach (var message in messages)
        {
            text.Append(message.Role == MessageRole.User ? "User: " : "Companion: ").Append(message.Content).Append('\n');
        }

        return [new ChatMessage(ChatRole.System, Instructions), new ChatMessage(ChatRole.User, text.ToString())];
    }

    private async Task MarkAsync(Guid conversationId, DateTimeOffset upTo, CancellationToken ct)
    {
        await using var context = await db.CreateDbContextAsync(ct);
        await context.Conversations
            .Where(c => c.Id == conversationId)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.MemoryCheckedAt, upTo), ct);
    }
}
