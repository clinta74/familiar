using System.Text.RegularExpressions;

namespace Familiar.Server.Home;

/// <summary>
/// "The lights", said to a speaker in the living room, are the living room's (docs/SPEAKERS.md, 6).
/// Home Assistant knows a room only for its own voice devices, so the room is put in the words. From
/// the words and the device list, not left to the model; and nothing that says which it means - a
/// room, a device's name, the whole house - is changed.
/// </summary>
public static partial class HomeRooms
{
    /// <summary>What's said to Home Assistant; or nothing, and what to tell the model instead.</summary>
    public sealed record Meant(IReadOnlyList<string> Commands, string? Problem = null);

    /// <param name="Words">What it's called, as <see cref="HomeLights.Words"/> has it.</param>
    /// <param name="Domain">Its entity ids start with this.</param>
    /// <param name="Everyday">There's one in most rooms: with none here, which one has to be asked.</param>
    private sealed record Kind(string[] Words, string Domain, bool Everyday)
    {
        public bool Has(HomeDevice device) => device.Id.StartsWith(Domain, StringComparison.Ordinal);
    }

    private static readonly Kind Light = new(["light", "lamp", "bulb"], "light.", true);

    private static readonly Kind[] Kinds =
    [
        Light,
        new(["fan"], "fan.", true),
        new(["blind", "shade", "curtain", "shutter"], "cover.", false),
        new(["tv", "television", "telly"], "media_player.", false),
    ];

    /// <summary>Words before a kind of thing that don't say which one: a name stops at them.</summary>
    private static readonly HashSet<string> Plain = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "my", "our", "your", "this", "that", "these", "those", "some", "any", "all", "every", "each", "both", "other", "of", "and",
        "to", "in", "on", "off", "up", "down", "at", "with", "for", "is", "are", "turn", "switch", "set", "dim", "brighten", "put", "make", "change",
        "open", "close", "shut", "raise", "lower", "start", "stop", "play", "pause", "please", "can", "you", "just", "now", "out", "kill", "get", "me", "it",
    };

    private static readonly HashSet<string> Whole = new(StringComparer.Ordinal)
    {
        "all", "every", "each", "everywhere", "everything", "whole", "house", "entire", "upstair", "downstair",
    };

    /// <summary>A word of what was said: as it's compared, and where it is.</summary>
    private sealed record Token(string Word, int Start, int End);

    /// <summary>What of the room's was meant: the lights, or the ones of them that were.</summary>
    /// <param name="Kind">The kind of thing.</param>
    /// <param name="Word">What they called it: "fan", "lamp".</param>
    /// <param name="These">Those in the room; empty if there are none.</param>
    /// <param name="All">It's every one in the room, none having been singled out.</param>
    /// <param name="Several">They said "fans", not "fan".</param>
    private sealed record Target(Kind Kind, string Word, IReadOnlyList<HomeDevice> These, bool All, bool Several);

    /// <summary>What <paramref name="command"/> means, said in <paramref name="room"/>.</summary>
    /// <param name="command">What the model would tell Home Assistant.</param>
    /// <param name="asked">
    /// What the user said. Their words decide, when they're about such things: for "turn on the lights" a
    /// model names every light in the house as readily as the room's.
    /// </param>
    /// <param name="room">Where they are; null if that's not known.</param>
    /// <param name="devices">What there is.</param>
    public static Meant Here(string command, string? asked, string? room, IReadOnlyList<HomeDevice> devices)
    {
        var asIs = new Meant([command]);
        if (room is null || Known(room, devices) is not { } here)
        {
            return asIs;
        }

        var (text, saidHere) = WithoutRoom(command, here);
        var tokens = Tokens(text);
        var (kind, at) = Find(tokens);
        kind ??= Kinds.FirstOrDefault(k => devices.Any(d => k.Has(d) && Names(tokens, d)));
        if (kind is null)
        {
            return asIs;
        }

        if ((asked is null ? null : Meaning(asked, asked, kind, here, devices)) is not { } target)
        {
            if (at >= 0 && !saidHere && !ElsewhereThan(here, tokens, devices) && MeansAll(tokens, asked, here))
            {
                return Said(tokens, Whole) ? asIs : new Meant([$"{text[..Phrase(tokens, at, 0).Start]}all the {text[tokens[at].Start..]}"]);
            }

            if (Meaning(command, asked, kind, here, devices) is not { } own)
            {
                return asIs;
            }

            target = own;
        }

        if (target.These.Count == 0)
        {
            return kind.Everyday ? new Meant([], None(target.Word, here, devices.Where(kind.Has))) : asIs;
        }

        if (Span(tokens, kind, devices) is not { } span)
        {
            return asIs;
        }

        if (kind == Light && target.All)
        {
            // "Are the lights on?" has no wording for a room that's sure to be followed; check answers it.
            return Question().IsMatch(text) ? asIs
                : new Meant([OnOrOff(tokens, span) is { } way ? $"turn {way} the lights in the {here}" : With(text, span, $"the lights in the {here}")]);
        }

        // By name: a speed or a position can only be set by name. With the room, if another has one called the same.
        return target.All && target.These.Count > 1 && !target.Several
            ? new Meant([], $"There's more than one {target.Word} in the {here}, where they are: {string.Join(", ", target.These.Select(d => d.Name))}. Nothing was done. Ask which they mean.")
            : new Meant([.. target.These.Select(d => With(text, span, devices.Count(o => o.Name.Equals(d.Name, StringComparison.OrdinalIgnoreCase) && kind.Has(o)) > 1 ? $"{d.Name} in the {here}" : d.Name))]);
    }

    /// <summary>
    /// The lights <c>set_lights</c> is to set, said in <paramref name="room"/>, when it isn't for
    /// <see cref="HomeLights.Find"/> to say: null then. None if there are none here.
    /// </summary>
    public static IReadOnlyList<HomeDevice>? Lights(IReadOnlyList<string> names, string? asked, string? room, IReadOnlyList<HomeDevice> devices)
    {
        if (room is null || Known(room, devices) is not { } here)
        {
            return null;
        }

        if (asked is not null && Meaning(asked, asked, Light, here, devices) is { } target)
        {
            return target.These;
        }

        // Not in what they said this time ("yes, blue"), so in what the model makes of it.
        var found = new List<HomeDevice>();
        foreach (var name in names)
        {
            var (text, saidHere) = WithoutRoom(name, here);
            var tokens = Tokens(text);
            if (tokens.All(t => Plain.Contains(t.Word) || Whole.Contains(t.Word) || Light.Words.Contains(t.Word)))
            {
                found.AddRange(devices.Where(d => HomeLights.IsLight(d) && (IsIn(d, here) || (!saidHere && MeansAll(tokens, asked, here)))));
            }
            else if (HomeLights.Find(name, devices) is { Count: > 0 } lights)
            {
                var these = lights.Where(d => IsIn(d, here)).ToList();
                found.AddRange(these.Count > 0 ? these : lights);
            }
            else
            {
                return null;
            }
        }

        return [.. found.Distinct()];
    }

    /// <summary>
    /// The note for the prompt about what in the room a message is about, or null for
    /// <see cref="HomeMentions.Note"/> to say: told of every fan in the house, the model works them all.
    /// </summary>
    public static string? Note(string said, string? room, IReadOnlyList<HomeDevice> devices)
    {
        if (room is null || Known(room, devices) is not { } here)
        {
            return null;
        }

        var notes = Kinds.Select(k => Meaning(said, said, k, here, devices)).OfType<Target>().Where(t => t.These.Count > 0 || t.Kind.Everyday).Select(t => t.These.Count == 0
            ? None(t.Word, here, devices.Where(t.Kind.Has)).Replace(", so nothing was done", "", StringComparison.Ordinal)
            : $"They mean the {(t.These.Count > 1 || t.Kind == Light ? t.Word + "s" : t.Word)} there in the {here}: {string.Join(", ", t.These.Take(HomeMentions.MaxNamed).Select(d => d.Name))}. "
                + (t.Kind == Light ? $"Use home or {SetLightsTool.Name} to work them." : "Use home to work it.")).ToList();
        return notes.Count == 0 ? null : string.Join(' ', notes);
    }

    /// <summary>
    /// Which of the room's <paramref name="kind"/> is meant by <paramref name="said"/>. Null when it
    /// isn't about them, or says itself which it's about: another room, a name, the whole house.
    /// </summary>
    private static Target? Meaning(string said, string? asked, Kind kind, string here, IReadOnlyList<HomeDevice> devices)
    {
        var (text, saidHere) = WithoutRoom(said, here);
        var tokens = Tokens(text);
        var at = Find(tokens, kind);
        if (at < 0 || ElsewhereThan(here, tokens, devices) || SomewhereElse().IsMatch(text) || (!saidHere && MeansAll(tokens, asked, here)))
        {
            return null;
        }

        // Every device whose whole name is in it, or whose name has every word said of it: "bedside lamp".
        var ours = devices.Where(kind.Has).ToList();
        var first = at;
        while (first > 0 && !Plain.Contains(tokens[first - 1].Word) && !int.TryParse(tokens[first - 1].Word, out _))
        {
            first--;
        }

        var word = tokens[at].Word;
        var several = text[tokens[at].Start..tokens[at].End].EndsWith('s');
        var named = devices.Where(d => Names(tokens, d)).ToList();
        var saying = tokens[first..at].Select(t => t.Word).ToList();
        // A lamp is a light, but where something's called one, it's that.
        if (saying.Count == 0 && kind == Light && word != "light" && ours.Any(d => IsIn(d, here) && HomeLights.Words(d.Name).Contains(word)))
        {
            saying = [word];
        }

        if (named.Count == 0 && saying.Count == 0)
        {
            return new Target(kind, word, [.. ours.Where(d => IsIn(d, here))], true, several);
        }

        // Two rooms with overhead lights: this one's.
        var fits = named.Count > 0 ? named : [.. ours.Where(d => saying.All(HomeLights.Words(d.Name).Contains))];
        var these = fits.Where(d => IsIn(d, here)).ToList();
        return these.Count == 0 || these.Count == fits.Count || (named.Count > 0 && named.DistinctBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Count() > 1)
            ? null
            : new Target(kind, word, these, false, several);
    }

    /// <summary>Where a command says what it's for, from the first light named to the last: "the overhead lights and the kitchen light".</summary>
    private static (int Start, int End)? Span(List<Token> tokens, Kind kind, IReadOnlyList<HomeDevice> devices)
    {
        var spans = new List<(int Start, int End)>();
        foreach (var name in devices.Where(kind.Has).Select(d => HomeLights.Words(d.Name)).Where(n => n.Count > 0))
        {
            for (var i = 0; i + name.Count <= tokens.Count; i++)
            {
                if (tokens.Skip(i).Take(name.Count).Select(t => t.Word).SequenceEqual(name))
                {
                    spans.Add(Phrase(tokens, i + name.Count - 1, name.Count - 1));
                }
            }
        }

        if (Find(tokens, kind) is >= 0 and var at)
        {
            var first = at;
            while (first > 0 && !Plain.Contains(tokens[first - 1].Word))
            {
                first--;
            }

            spans.Add(Phrase(tokens, at, at - first));
        }

        return spans.Count == 0 ? null : (spans.Min(s => s.Start), spans.Max(s => s.End));
    }

    /// <summary>What to say when there are no lights, or fans, where they are.</summary>
    internal static string None(string what, string room, IEnumerable<HomeDevice> elsewhere)
    {
        var others = elsewhere.Take(HomeMentions.MaxNamed).Select(d => d.Area is { } area ? $"{d.Name} ({area})" : d.Name).ToList();
        return $"There's no {what} in the {room}, where they are, so nothing was done. "
            + (others.Count > 0 ? $"There is: {string.Join(", ", others)}. Tell them, and ask which they mean." : "Tell them.");
    }

    /// <summary>The room as the device list has it; null if nothing's in it, when there's nothing to go by.</summary>
    private static string? Known(string room, IReadOnlyList<HomeDevice> devices) =>
        devices.Select(d => d.Area).FirstOrDefault(a => a is not null && Same(a, room));

    private static bool Same(string area, string room) => HomeLights.Words(area).SequenceEqual(HomeLights.Words(room));

    private static bool IsIn(HomeDevice device, string room) => device.Area is { } area && Same(area, room);

    /// <summary>Without the room they're in, which the model may have put in itself, and whether it was there: "in here" too.</summary>
    private static (string Text, bool Said) WithoutRoom(string command, string room)
    {
        var name = string.Join(@"\s+", room.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape));
        var text = Regex.Replace(HomeLights.Plain(command).TrimEnd('.', '!', ' '), $@"\s*\b(?:in|of|from)\s+(?:the\s+|my\s+|our\s+)?{name}\b|\b{name}(?:'s)?\b", "", RegexOptions.IgnoreCase);
        text = InHere().Replace(text, "");
        return (Gaps().Replace(text, " ").Trim(), text.Length != HomeLights.Plain(command).TrimEnd('.', '!', ' ').Length);
    }

    /// <summary>
    /// Whether the whole house was meant. By the user's own words if they were about such things: told
    /// "turn off the lights", a model may well say "turn off all the lights". Otherwise - "yes, do" - by the command.
    /// </summary>
    private static bool MeansAll(List<Token> command, string? asked, string room)
    {
        if (asked is null)
        {
            return Said(command, Whole);
        }

        var (text, here) = WithoutRoom(asked, room);
        var said = Tokens(text);
        return Find(said).Kind is null ? Said(said, Whole) || Said(command, Whole) : !here && Said(said, Whole);
    }

    private static bool Said(List<Token> tokens, HashSet<string> words) => tokens.Any(t => words.Contains(t.Word));

    /// <summary>The last kind of thing named, so that "the fan light" is a light.</summary>
    private static (Kind? Kind, int At) Find(List<Token> tokens) =>
        Kinds.Select(k => ((Kind?)k, At: Find(tokens, k))).Where(f => f.At >= 0).OrderByDescending(f => f.At).FirstOrDefault((null, -1));

    /// <summary>Where a kind of thing is last named; but in "the lamp light blue", the light is a blue.</summary>
    private static int Find(List<Token> tokens, Kind kind)
    {
        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            if (kind.Words.Contains(tokens[i].Word)
                && !(i > 0 && i + 1 < tokens.Count && tokens[i].End - tokens[i].Start == "light".Length && tokens[i].Word == "light"
                    && tokens[i - 1].Word is not ("the" or "my" or "our" or "this" or "that") && HomeLights.Colour($"light {tokens[i + 1].Word}") is not null))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Another of the house's rooms is named.</summary>
    private static bool ElsewhereThan(string room, List<Token> tokens, IReadOnlyList<HomeDevice> devices) =>
        devices.Select(d => d.Area).OfType<string>().Distinct().Any(a => !Same(a, room) && Has(tokens, HomeLights.Words(a)));

    /// <summary>A device by its whole name; "Fan" or "Light" isn't one.</summary>
    private static bool Names(List<Token> tokens, HomeDevice device)
    {
        var name = HomeLights.Words(device.Name);
        return name.Any(w => !Plain.Contains(w) && !Kinds.Any(k => k.Words.Contains(w))) && Has(tokens, name);
    }

    private static bool Has(List<Token> tokens, List<string> words) =>
        words.Count > 0 && Enumerable.Range(0, Math.Max(0, tokens.Count - words.Count + 1)).Any(i => tokens.Skip(i).Take(words.Count).Select(t => t.Word).SequenceEqual(words));

    /// <summary>"The bedside lamp", with its "the", from a word <paramref name="before"/> the kind of thing.</summary>
    private static (int Start, int End) Phrase(List<Token> tokens, int at, int before)
    {
        var first = at - before;
        while (first > 0 && tokens[first - 1].Word is "the" or "my" or "our" or "all" or "of" or "both" or "every" or "each" or "this" or "that" or "these" or "those")
        {
            first--;
        }

        return (tokens[first].Start, tokens[at].End);
    }

    private static string With(string text, (int Start, int End) span, string name) => text[..span.Start] + name + text[span.End..];

    /// <summary>Only turning lights on or off, however it's put: said the way Home Assistant likes it.</summary>
    private static string? OnOrOff(List<Token> tokens, (int Start, int End) span)
    {
        var rest = tokens.Where(t => t.Start < span.Start || t.Start >= span.End).Select(t => t.Word).ToList();
        return rest.All(w => w is "turn" or "switch" or "put" or "please" or "on" or "off") && rest.Contains("on") != rest.Contains("off")
            ? rest.Contains("on") ? "on" : "off"
            : null;
    }

    private static List<Token> Tokens(string text) =>
        [.. Word().Matches(text).Select(m => new Token(HomeLights.Words(m.Value) is [var word, ..] ? word : "", m.Index, m.Index + m.Length)).Where(t => t.Word.Length > 0)];

    [GeneratedRegex(@"\s*\b(?:in|around)\s+(?:here|this\s+room)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InHere();

    /// <summary>"In the garage", when nothing there is known: still not here.</summary>
    [GeneratedRegex(@"\bin\s+(?:the\s+|my\s+|our\s+)?\p{L}", RegexOptions.IgnoreCase)]
    private static partial Regex SomewhereElse();

    [GeneratedRegex(@"^(?:is|are|what|which|how)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Question();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Gaps();

    [GeneratedRegex(@"[\p{L}\p{N}']+")]
    private static partial Regex Word();
}
