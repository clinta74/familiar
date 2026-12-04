using Familiar.Agent.Llm;
using Familiar.Agent.Tools;

namespace Familiar.Agent.Prompting;

/// <summary>
/// Keeps a prompt inside the model's window. Ollama doesn't refuse a prompt that's too long: it
/// fills the window and cuts the reply off (on the NAS, mid tool call). The window holds the tools,
/// the prompt and the reply, so the history gives way, oldest first - but never the last exchange
/// (BACKLOG item 42): "is there more?" has to have something to be more of.
/// </summary>
public static class PromptBudget
{
    /// <summary>
    /// Characters per token before the model has said how many it counted (<see cref="PromptCalibration"/>),
    /// on the low side so the estimate errs long: gemma's are nearer four for English, but JSON
    /// schemas and names run shorter.
    /// </summary>
    public const double CharsPerToken = 3.0;

    /// <summary>What a picture costs, near enough (gemma's encoder gives each a fixed number of tokens).</summary>
    public const int TokensPerImage = 300;

    /// <summary>What the estimate counts: the messages and the tools, with a margin each for the chat formatting around them.</summary>
    public static int Characters(IReadOnlyList<ChatMessage> prompt, IReadOnlyList<ToolDefinition>? tools) =>
        prompt.Sum(m => m.Content.Length + 10) + (tools?.Sum(SizeOf) ?? 0);

    /// <summary>What a tool's definition costs the prompt, in characters: its name, description and schema, and the formatting around them.</summary>
    public static int SizeOf(ToolDefinition tool) => tool.Name.Length + tool.Description.Length + tool.Parameters.ToJsonString().Length + 40;

    /// <summary>A rough count of the tokens a prompt and its tools take: chat formatting included, by a margin.</summary>
    public static int Estimate(IReadOnlyList<ChatMessage> prompt, IReadOnlyList<ToolDefinition>? tools, double charsPerToken = CharsPerToken)
    {
        var images = prompt.Sum(m => m.Images?.Count ?? 0);
        return (int)Math.Ceiling(Characters(prompt, tools) / charsPerToken) + (images * TokensPerImage);
    }

    /// <summary>
    /// The history to build the prompt from: all of it if it fits <paramref name="budget"/> tokens with
    /// the tools, else without its oldest messages, <paramref name="step"/> at a time (as the history is
    /// already trimmed, so its start, and the model server's cache of it, holds still for a while).
    /// The newest message and the system prompt always stay.
    /// </summary>
    /// <returns>The history kept, the prompt built from it, and how many messages were left out.</returns>
    public static (IReadOnlyList<T> History, IReadOnlyList<ChatMessage> Prompt, int Dropped) Fit<T>(
        IReadOnlyList<T> history, Func<IReadOnlyList<T>, IReadOnlyList<ChatMessage>> build, IReadOnlyList<ToolDefinition>? tools, int budget, int step)
    {
        var fitted = Fit(history, (kept, _) => build(kept), tools, budget, step, [0]);
        return (fitted.History, fitted.Prompt, fitted.Dropped);
    }

    /// <summary>
    /// The same, in stages, leaner each time (BACKLOG item 42): at stage n the prompt is built as lean as
    /// <paramref name="build"/>'s second argument says (n: fewer memories, say), and the oldest history
    /// goes, a step at a time, down to <paramref name="floors"/>[n] messages and no further. The first
    /// stage that fits is used; if none does, the last, as small as it gets. So what matters least gives
    /// way first: a stage can keep more history than the next and less of something else.
    /// </summary>
    /// <returns>The history kept, the prompt, how many messages were left out, the stage used, and whether it fits.</returns>
    public static Fitted<T> Fit<T>(
        IReadOnlyList<T> history,
        Func<IReadOnlyList<T>, int, IReadOnlyList<ChatMessage>> build,
        IReadOnlyList<ToolDefinition>? tools,
        int budget,
        int step,
        IReadOnlyList<int> floors,
        double charsPerToken = CharsPerToken)
    {
        var kept = history;
        IReadOnlyList<ChatMessage> prompt = [];
        var fits = false;
        var lean = 0;
        for (; lean < floors.Count; lean++)
        {
            prompt = build(kept, lean);
            fits = Estimate(prompt, tools, charsPerToken) <= budget;
            while (!fits && kept.Count > floors[lean])
            {
                kept = [.. kept.Skip(Math.Min(step, kept.Count - floors[lean]))];
                prompt = build(kept, lean);
                fits = Estimate(prompt, tools, charsPerToken) <= budget;
            }

            if (fits)
            {
                break;
            }
        }

        return new Fitted<T>(kept, prompt, history.Count - kept.Count, Math.Min(lean, floors.Count - 1), fits);
    }
}

/// <summary>What <see cref="PromptBudget.Fit{T}(IReadOnlyList{T}, Func{IReadOnlyList{T}, int, IReadOnlyList{ChatMessage}}, IReadOnlyList{ToolDefinition}?, int, int, IReadOnlyList{int}, double)"/> settled on.</summary>
public sealed record Fitted<T>(IReadOnlyList<T> History, IReadOnlyList<ChatMessage> Prompt, int Dropped, int Lean, bool Fits);

/// <summary>
/// How many characters the model's tokens really come to (BACKLOG item 42), learned from the counts
/// it reports after each prompt. The fixed guess (<see cref="PromptBudget.CharsPerToken"/>) erred long
/// by about a quarter, so prompts were trimmed that would have fitted: on a busy account, the whole
/// conversation. Starts at the guess; a single odd prompt moves it only a little.
/// </summary>
public sealed class PromptCalibration
{
    /// <summary>Where it's kept between: never so low it wastes the window, never so high it overfills it.</summary>
    public const double Lowest = 2.5;

    public const double Highest = 4.5;

    /// <summary>What the estimate keeps in hand, as a share: the learned rate, made this much shorter.</summary>
    public const double Margin = 0.05;

    /// <summary>How far one prompt moves it.</summary>
    private const double Weight = 0.25;

    /// <summary>Too short a prompt says little about the rate, mostly formatting.</summary>
    private const int MinCharacters = 2000;

    private readonly Lock _lock = new();
    private double _learned = PromptBudget.CharsPerToken;
    private bool _seen;

    /// <summary>The characters a token comes to, less the margin, to the nearest tenth (so it doesn't jitter): what to estimate with.</summary>
    public double CharsPerToken
    {
        get
        {
            lock (_lock)
            {
                return _seen ? Math.Round(Math.Clamp(_learned * (1 - Margin), Lowest, Highest), 1) : PromptBudget.CharsPerToken;
            }
        }
    }

    /// <summary>
    /// A prompt of <paramref name="characters"/> (as <see cref="PromptBudget.Characters"/> counts them)
    /// with <paramref name="images"/> pictures came to <paramref name="tokens"/>, by the model's count.
    /// </summary>
    public void Observe(int characters, int images, int tokens)
    {
        var text = tokens - (images * PromptBudget.TokensPerImage);
        if (characters < MinCharacters || text <= 0)
        {
            return;
        }

        var rate = Math.Clamp((double)characters / text, Lowest, Highest + 1);
        lock (_lock)
        {
            _learned = _seen ? (_learned * (1 - Weight)) + (rate * Weight) : rate;
            _seen = true;
        }
    }
}
