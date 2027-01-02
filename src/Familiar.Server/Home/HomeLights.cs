using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Familiar.Server.Home;

/// <summary>What a light is to be set to. Null is left as it is.</summary>
/// <param name="Brightness">Percent, 0 to 100; 0 is off.</param>
/// <param name="Colour">A colour, or a kind of white.</param>
public sealed record LightSetting(int? Brightness, LightColour? Colour);

/// <summary>A colour as Home Assistant takes it: red, green and blue, or for a white its warmth.</summary>
public sealed record LightColour(string Name, IReadOnlyList<int>? Rgb, int? Kelvin);

/// <summary>
/// Which lights were meant, and what they're to be. Brightness and colour are set on the lights
/// themselves rather than said to Assist, whose sentences are fixed: "turn on the lamp to 100%" isn't
/// one of them, and neither is a name in the plural.
/// </summary>
public static partial class HomeLights
{
    private static readonly Dictionary<string, int> Whites = new(StringComparer.Ordinal)
    {
        ["warm white"] = 2700, ["soft white"] = 2700, ["warm"] = 2700, ["neutral white"] = 4000,
        ["cool white"] = 5000, ["cold white"] = 5000, ["bright white"] = 5000, ["cool"] = 5000, ["daylight"] = 6500,
    };

    private static readonly string[] Digits = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];

    /// <summary>Words of a command that aren't part of a light's name or its room's.</summary>
    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "set", "turn", "switch", "make", "change", "put", "dim", "brighten", "on", "up", "down", "the", "a", "my", "all", "of", "in", "to",
        "at", "and", "please", "brightness", "colour", "color", "light", "full",
    };

    public static bool IsLight(HomeDevice device) => device.Id.StartsWith("light.", StringComparison.Ordinal);

    /// <summary>A colour by its everyday name ("red", "light blue", "warm white"); null if it isn't one.</summary>
    public static LightColour? Colour(string? said)
    {
        var name = Spaces().Replace((said ?? "").Trim().ToLowerInvariant(), " ");
        if (Whites.TryGetValue(name, out var kelvin))
        {
            return new LightColour(name, null, kelvin);
        }

        // The web's colour names, which are what Home Assistant knows too; not Windows' own ("window text").
        var colour = Color.FromName(name.Replace(" ", "", StringComparison.Ordinal));
        return name.Length > 0 && colour is { IsKnownColor: true, IsSystemColor: false, A: 255 }
            ? new LightColour(name, [colour.R, colour.G, colour.B], null)
            : null;
    }

    /// <summary>
    /// What lights are to be set to, on its own: "50%", "blue", "warm white at half brightness",
    /// "off". Null if any of it isn't understood.
    /// </summary>
    public static LightSetting? Setting(string? said)
    {
        var text = (said ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        int? brightness = null;
        if ((Percent().Match(text) is { Success: true } p ? p : BareNumber().Match(text)) is { Success: true } percent)
        {
            brightness = int.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture);
            text = text.Remove(percent.Index, percent.Length);
        }

        var words = Spaces().Split(text.Trim()).Where(w => w.Length > 0).ToList();
        foreach (var (word, amount) in ((string, int)[])[("half", 50), ("full", 100), ("maximum", 100), ("max", 100), ("off", 0)])
        {
            if (brightness is null && words.Remove(word))
            {
                brightness = amount;
            }
        }

        // "light" stays: it may be the start of "light blue".
        words.RemoveAll(w => w is "at" or "and" or "to" or "a" or "the" or "brightness" or "colour" or "color" or "on");
        var colour = Colour(string.Join(' ', words).Trim(',', ' '));
        return brightness is > 100 || (words.Count > 0 && colour is null) || (brightness is null && colour is null)
            ? null
            : new LightSetting(brightness, colour);
    }

    /// <summary>
    /// A command that only sets lights' brightness or colour ("turn on the hydra lamp to 100%"), as
    /// the lights and the setting. Null if it's anything else, or has a word nothing here accounts
    /// for: half-understood, it's better left to Assist.
    /// </summary>
    public static (IReadOnlyList<HomeDevice> Lights, LightSetting Setting)? Parse(string command, IReadOnlyList<HomeDevice> devices)
    {
        var text = command.Trim().TrimEnd('.', '!', '?');
        int? brightness = null;
        if (Percent().Match(text) is { Success: true } percent)
        {
            brightness = int.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture);
            text = Spaces().Replace(text.Remove(percent.Index, percent.Length), " ").Trim();
        }

        // The colour is what follows the last "to" ("to light blue"), or the last word ("turn it blue").
        LightColour? colour = null;
        foreach (var cut in (int[])[text.LastIndexOf(" to ", StringComparison.OrdinalIgnoreCase) + 4, text.LastIndexOf(' ') + 1])
        {
            if (cut > 3 && cut < text.Length && Colour(text[cut..]) is { } found)
            {
                colour = found;
                text = text[..cut];
                break;
            }
        }

        if (brightness is > 100 || (brightness is null && colour is null))
        {
            return null;
        }

        var lights = Find(text, devices);
        return lights.Count == 0 ? null : (lights, new LightSetting(brightness, colour));
    }

    /// <summary>
    /// The lights meant by a name, a room or part of a name ("hydra lamps" for Hydra Lamp One, Two
    /// and Three). None if some of what was said fits no light, rather than a guess.
    /// </summary>
    public static IReadOnlyList<HomeDevice> Find(string said, IReadOnlyList<HomeDevice> devices)
    {
        var words = Words(said);
        var lights = devices.Where(IsLight).ToList();

        // By name, then by room: the longest that fits, so "hydra lamp one" isn't also Hydra Lamp.
        foreach (var part in (Func<HomeDevice, string?>[])[d => d.Name, d => d.Area])
        {
            var fits = lights
                .Select(d => (Device: d, Words: Words(part(d) ?? "")))
                .Where(f => f.Words.Count > 0 && Contains(words, f.Words))
                .ToList();
            if (fits.Count == 0)
            {
                continue;
            }

            var longest = fits.Where(f => !fits.Any(o => o.Words.Count > f.Words.Count && Contains(o.Words, f.Words))).ToList();
            var known = longest.SelectMany(f => f.Words).ToHashSet(StringComparer.Ordinal);
            if (words.All(w => known.Contains(w) || Filler.Contains(w)))
            {
                return [.. longest.Select(f => f.Device)];
            }
        }

        var rest = words.Where(w => !Filler.Contains(w)).ToList();
        if (rest.Count == 0)
        {
            // Every light, but only when that's what was said.
            return words.Contains("all") && words.Contains("light") ? lights : [];
        }

        return [.. lights.Where(d => Words(d.Name) is var name && rest.All(name.Contains))];
    }

    /// <summary>With straight apostrophes: "Liz’s fan", as a model likes to write it, isn't a name Home Assistant knows.</summary>
    internal static string Plain(string text) => text.Replace('’', '\'').Replace('‘', '\'');

    /// <summary>Lower case, "one" as 1 and "lamps" as lamp, so what's heard and what's written meet.</summary>
    internal static List<string> Words(string text) =>
        [.. Word().Matches(Plain(text).ToLowerInvariant().Replace("'", "", StringComparison.Ordinal))
            .Select(m => m.Value)
            .Select(w => Array.IndexOf(Digits, w) is >= 0 and var n ? n.ToString(CultureInfo.InvariantCulture)
                : w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) ? w[..^1] : w)];

    private static bool Contains(List<string> all, List<string> run) =>
        Enumerable.Range(0, Math.Max(0, all.Count - run.Count + 1)).Any(i => all.Skip(i).Take(run.Count).SequenceEqual(run));

    [GeneratedRegex(@"(?:\b(?:to|at|and)\s+)*\b(\d{1,3})\s*(?:%|per\s?cent\b)(?:\s+brightness\b)?", RegexOptions.IgnoreCase)]
    private static partial Regex Percent();

    [GeneratedRegex(@"^\s*(\d{1,3})\s*$")]
    private static partial Regex BareNumber();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}
