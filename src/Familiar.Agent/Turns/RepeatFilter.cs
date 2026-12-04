using System.Text;

namespace Familiar.Agent.Turns;

/// <summary>
/// After a tool runs, the model often says again what it said before the call ("I've set a reminder
/// for Thursday at 6:30." twice), and the user would hear it twice. A round that follows words already
/// said goes through this: its text is held a sentence at a time, and a sentence that repeats one
/// already said is dropped. Sentences that say something new pass, in order.
/// </summary>
/// <remarks>
/// Only whole repeats are dropped: a sentence that's the same once case and punctuation are set aside,
/// or a long-enough part of one already said. A sentence that adds to one said earlier ("I've set it."
/// then "I've set it for 6:30.") passes, since it says something the first didn't.
/// </remarks>
internal sealed class RepeatFilter(string saidSoFar)
{
    /// <summary>A sentence this short is only dropped when it's an exact repeat: "Done." isn't a part of anything.</summary>
    private const int MinPartWords = 4;

    private readonly List<string> _said = [.. Sentences(saidSoFar).Select(Normalize).Where(s => s.Length > 0)];
    private readonly StringBuilder _pending = new();

    /// <summary>Takes some of the round's text; returns the sentences it completed that aren't repeats.</summary>
    public IReadOnlyList<string> Feed(string text)
    {
        _pending.Append(text);
        var kept = new List<string>();
        int end;
        while ((end = SentenceEnd(_pending)) > 0)
        {
            var sentence = _pending.ToString(0, end);
            _pending.Remove(0, end);
            if (!IsRepeat(sentence))
            {
                kept.Add(sentence);
            }
        }

        return kept;
    }

    /// <summary>The round is over: what's left is its last sentence, kept unless it's a repeat.</summary>
    public string Flush()
    {
        var rest = _pending.ToString();
        _pending.Clear();
        return IsRepeat(rest) ? "" : rest;
    }

    private bool IsRepeat(string sentence)
    {
        var said = Normalize(sentence);
        if (said.Length == 0)
        {
            return false;
        }

        var words = said.Count(c => c == ' ') + 1;
        return _said.Any(earlier => earlier == said || (words >= MinPartWords && $" {earlier} ".Contains($" {said} ", StringComparison.Ordinal)));
    }

    /// <summary>The text cut after each sentence's end: ., !, ? or … followed by a space or line break.</summary>
    internal static IEnumerable<string> Sentences(string text)
    {
        var rest = new StringBuilder(text);
        int end;
        while ((end = SentenceEnd(rest)) > 0)
        {
            yield return rest.ToString(0, end);
            rest.Remove(0, end);
        }

        if (rest.Length > 0)
        {
            yield return rest.ToString();
        }
    }

    /// <summary>
    /// Where the first sentence in <paramref name="text"/> ends (after its closing punctuation and any
    /// quote or bracket), or 0 if none has yet: the next character has to be there to tell "6.30" from "6. 30".
    /// </summary>
    private static int SentenceEnd(StringBuilder text)
    {
        var sawWords = false;
        for (var i = 0; i < text.Length - 1; i++)
        {
            var c = text[i];
            if (char.IsLetterOrDigit(c))
            {
                sawWords = true;
            }

            if (!sawWords || c is not ('.' or '!' or '?' or '…'))
            {
                continue;
            }

            var after = i + 1;
            while (after < text.Length && text[after] is '.' or '!' or '?' or '…' or '"' or '\'' or '”' or '’' or ')')
            {
                after++;
            }

            if (after < text.Length && char.IsWhiteSpace(text[after]))
            {
                return after;
            }
        }

        return 0;
    }

    /// <summary>Lower case, words only: "I've set it!" and "i've set it." are the same sentence.</summary>
    internal static string Normalize(string sentence)
    {
        var words = new StringBuilder(sentence.Length);
        foreach (var c in sentence.ToLowerInvariant().Replace('’', '\''))
        {
            if (char.IsLetterOrDigit(c) || c == '\'')
            {
                words.Append(c);
            }
            else if (words.Length > 0 && words[^1] != ' ')
            {
                words.Append(' ');
            }
        }

        return words.ToString().Trim();
    }
}
