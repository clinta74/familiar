using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Familiar.Agent.Llm;
using Familiar.Agent.Prompting;
using Familiar.Agent.Tools;

namespace Familiar.Server.Tools;

/// <summary>
/// Which tools the model is offered this turn (BACKLOG item 42). Every tool's definition is read with
/// every prompt, and on a phone with Home Assistant and MCP servers they came to more than the
/// model's whole window: the conversation was left out to make room, and "is there more?" after a
/// look-up had nothing to be more of. When they all fit their share of the window they're all
/// offered, as before. When they don't, a small core always is - timers, reminders, memories, the
/// shopping list, the house - and the rest in groups (the phone's, the look-ups, working things out,
/// the calendar, the MCP servers'), those that fit what was asked best, while there's room. A group
/// too big for what's left gives the tools of it that fit best, so the best fit is never passed over
/// for smaller ones.
/// </summary>
/// <remarks>
/// <para>
/// "Fit what was asked" is by meaning (embeddings, as the MCP tools are chosen) and by a few words
/// that give it away ("text", "weather", "%"): by meaning alone, the right group came first for 20 of
/// 24 test requests and second for the rest - "what's it like out?" is near enough everything.
/// </para>
/// <para>
/// The tools head the prompt, so a different set means the model reading the whole conversation
/// again. Last turn's groups count for a little more, so small talk doesn't swap them about, and the
/// tools keep their order, so the same set always reads the same.
/// </para>
/// </remarks>
public sealed partial class ToolChoice(IEnumerable<ITool> builtIn, IEmbedder embedder, ILogger<ToolChoice> logger)
{
    /// <summary>Always offered.</summary>
    public const string Core = "core";

    public const string Phone = "phone";

    public const string LookUps = "look-ups";

    public const string Reckoning = "reckoning";

    public const string Calendar = "calendar";

    /// <summary>The MCP servers' tools: already only the ones that fit what was asked (McpTools.OfferedAsync).</summary>
    public const string Mcp = "mcp";

    /// <summary>How much a giveaway word adds to a group's fit.</summary>
    internal const double WordBonus = 0.1;

    /// <summary>How much being offered last turn adds.</summary>
    internal const double StickyBonus = 0.05;

    private static readonly Dictionary<string, string> GroupOf = new(StringComparer.Ordinal)
    {
        ["send_text"] = Phone, ["call"] = Phone, ["navigate"] = Phone, ["contact_details"] = Phone, ["where_am_i"] = Phone, ["shop"] = Phone,
        ["look_up"] = LookUps, ["read_link"] = LookUps, ["define"] = LookUps, ["get_weather"] = LookUps, ["air_quality"] = LookUps,
        ["home_area"] = LookUps, ["public_holidays"] = LookUps, ["exchange_rate"] = LookUps,
        ["calculate"] = Reckoning, ["convert_units"] = Reckoning, ["dates"] = Reckoning,
        ["list_events"] = Calendar, ["create_event"] = Calendar,
    };

    /// <summary>What each group is for, in the words people use: matched with the tools' own descriptions.</summary>
    private static readonly Dictionary<string, string> Purpose = new(StringComparer.Ordinal)
    {
        [Phone] = "On their phone: text someone, send a message, call someone, ring them, directions or navigate to a place or to someone's house, a contact's phone number or address, where am I right now, open a store's app to buy or order something.",
        [LookUps] = "Look something up outside: facts about a topic, a person, a place, a plant, an animal, a tree, history, science; the weather, forecast, rain, temperature; air quality; what's near home; public holidays; what a word means; exchange rates; read a web page or link.",
        [Reckoning] = "Work something out: maths, sums, percentages, tips, convert units (miles to kilometres, cups to grams, Fahrenheit to Celsius), how many days until a date, what day of the week a date is, how long between two dates, someone's age.",
        [Calendar] = "Their calendar: what's on today or tomorrow, appointments, meetings, events, plans, when they're busy or free, adding something to the calendar.",
        [Mcp] = "Their connected services and apps.",
    };

    private readonly HashSet<string> _builtIn = builtIn.Select(t => t.Definition.Name).ToHashSet(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, IReadOnlySet<string>> _last = new();
    private readonly ConcurrentDictionary<Guid, IReadOnlySet<string>> _lastTools = new();
    private readonly ConcurrentDictionary<string, float[]> _embeddings = new();

    /// <summary>The group a tool's in: its own, the MCP servers' for one that isn't built in, else the core.</summary>
    public string GroupFor(string tool) =>
        GroupOf.GetValueOrDefault(tool) ?? (_builtIn.Contains(tool) || tool is "home" or Home.SetLightsTool.Name or Households.MessageHouseholdTool.Name ? Core : Mcp);

    /// <summary>
    /// The tools to offer, out of <paramref name="tools"/> (in their order), within <paramref name="budget"/>
    /// characters (<see cref="PromptBudget.SizeOf"/>): all of them if they fit, else the core and the
    /// groups that fit <paramref name="asked"/> best.
    /// </summary>
    public async Task<IReadOnlyList<ToolDefinition>> ChooseAsync(
        Guid accountId, string? asked, IReadOnlyList<ToolDefinition> tools, int budget, CancellationToken ct)
    {
        var groups = tools.GroupBy(t => GroupFor(t.Name)).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        if (tools.Sum(PromptBudget.SizeOf) <= budget)
        {
            _last[accountId] = groups.Keys.ToHashSet(StringComparer.Ordinal);
            _lastTools[accountId] = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            return tools;
        }

        var last = _last.GetValueOrDefault(accountId);
        var (scores, toolScores) = await ScoreAsync(groups, asked, last, ct);
        var chosen = new HashSet<string>(StringComparer.Ordinal) { Core };
        var offered = new HashSet<string>(groups.GetValueOrDefault(Core)?.Select(t => t.Name) ?? [], StringComparer.Ordinal);
        var used = groups.GetValueOrDefault(Core)?.Sum(PromptBudget.SizeOf) ?? 0;
        foreach (var (group, _) in scores.OrderByDescending(s => s.Value).ThenBy(s => s.Key, StringComparer.Ordinal))
        {
            var size = groups[group].Sum(PromptBudget.SizeOf);
            if (used + size <= budget)
            {
                chosen.Add(group);
                offered.UnionWith(groups[group].Select(t => t.Name));
                used += size;
                continue;
            }

            // Too big whole: the tools of it that fit what was asked best, as many as there's room for.
            foreach (var tool in groups[group].OrderByDescending(t => toolScores.GetValueOrDefault(t.Name)).ThenBy(t => t.Name, StringComparer.Ordinal))
            {
                if (used + PromptBudget.SizeOf(tool) <= budget)
                {
                    chosen.Add(group);
                    offered.Add(tool.Name);
                    used += PromptBudget.SizeOf(tool);
                }
            }
        }

        var previous = _lastTools.GetValueOrDefault(accountId);
        if (previous is null || !previous.SetEquals(offered))
        {
            logger.ToolGroupsOffered(string.Join(", ", chosen.Order(StringComparer.Ordinal)), groups.Count, used, budget,
                string.Join(", ", scores.OrderByDescending(s => s.Value).Select(s => $"{s.Key} {s.Value:0.00}")));
        }

        _last[accountId] = chosen;
        _lastTools[accountId] = offered;
        return [.. tools.Where(t => offered.Contains(t.Name))];
    }

    /// <summary>
    /// How well each group but the core fits what was asked - by meaning, giveaway words, and being
    /// offered last turn - and each of their tools, by meaning alone, to choose among a group's own.
    /// </summary>
    private async Task<(Dictionary<string, double> Groups, Dictionary<string, double> Tools)> ScoreAsync(
        Dictionary<string, List<ToolDefinition>> groups, string? asked, IReadOnlySet<string>? last, CancellationToken ct)
    {
        var scores = groups.Keys.Where(g => g != Core).ToDictionary(g => g, _ => 0.0, StringComparer.Ordinal);
        var toolScores = new Dictionary<string, double>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(asked))
        {
            // A picture alone: what was offered last turn, else nothing in particular.
            foreach (var group in scores.Keys.Where(g => last?.Contains(g) == true).ToList())
            {
                scores[group] = StickyBonus;
            }

            return (scores, toolScores);
        }

        var text = asked.Length > 1000 ? asked[..1000] : asked;
        float[]? query = null;
        try
        {
            query = await embedder.EmbedAsync(text, EmbeddingPurpose.Query, ct);
        }
        catch (LlmUnavailableException exception)
        {
            logger.ToolGroupsUnranked(exception.Message);
        }

        foreach (var group in scores.Keys.ToList())
        {
            var meaning = 0.0;
            if (query is not null)
            {
                meaning = Cosine(query, await EmbeddingOfAsync(Purpose.GetValueOrDefault(group) ?? group, ct));
                foreach (var tool in groups[group])
                {
                    toolScores[tool.Name] = Cosine(query, await EmbeddingOfAsync($"{tool.Name.Replace('_', ' ')}. {tool.Description}", ct));
                    meaning = Math.Max(meaning, toolScores[tool.Name]);
                }
            }

            scores[group] = meaning
                + (Giveaway(group)?.IsMatch(text) == true ? WordBonus : 0)
                + (last?.Contains(group) == true ? StickyBonus : 0);
        }

        return (scores, toolScores);
    }

    private async Task<float[]> EmbeddingOfAsync(string text, CancellationToken ct)
    {
        if (!_embeddings.TryGetValue(text, out var vector))
        {
            vector = await embedder.EmbedAsync(text, EmbeddingPurpose.Document, ct);
            _embeddings[text] = vector;
        }

        return vector;
    }

    private static Regex? Giveaway(string group) => group switch
    {
        Phone => PhoneWords(),
        LookUps => LookUpWords(),
        Reckoning => ReckoningWords(),
        Calendar => CalendarWords(),
        _ => null,
    };

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, aa = 0, bb = 0;
        for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            dot += a[i] * b[i];
            aa += a[i] * a[i];
            bb += b[i] * b[i];
        }

        return aa == 0 || bb == 0 ? 0 : dot / Math.Sqrt(aa * bb);
    }

    [GeneratedRegex(@"\b(texts?|texting|message|call|ring|phone|dial|directions?|navigate|drive to|get to|number|address|contacts?|where am i|buy|order|shop|store|amazon|target|walmart|kroger|meijer|costco)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PhoneWords();

    [GeneratedRegex(@"\b(weather|rain|raining|snow|forecast|temperature|cold|hot|warm|like out|outside|umbrella|air quality|pollen|holidays?|exchange|euros?|pounds?|yen|dollars?|define|definition|mean|meaning|who (was|is)|tell me about|facts?|history|look (it |that )?up|wikipedia|link|page|website|nearby|near me)\b|https?://", RegexOptions.IgnoreCase)]
    private static partial Regex LookUpWords();

    [GeneratedRegex(@"\d\s*(%|percent|\+|\*|x\b|times|plus|minus|divided)|\b(calculate|convert|how many|days (until|till|since)|day of the week|how old|tip)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReckoningWords();

    [GeneratedRegex(@"\b(calendar|appointments?|meetings?|events?|scheduled?|busy|free (on|at|this|next|tomorrow)|what's on|plans)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CalendarWords();
}
