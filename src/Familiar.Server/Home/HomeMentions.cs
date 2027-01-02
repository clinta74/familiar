namespace Familiar.Server.Home;

/// <summary>
/// Which devices a message is about, for a note beside it. The device list is in the tool's
/// description, but the conversation is nearer: having once said there were no fans - there weren't
/// yet - the model went on saying so for every question after, without looking, and said it had
/// checked. Named next to the question, they're looked at.
/// </summary>
public static class HomeMentions
{
    /// <summary>At most this many are named: "the lights" can be most of the house.</summary>
    public const int MaxNamed = 8;

    /// <summary>Words of devices' names that people mostly say about something else, as <see cref="HomeLights.Words"/> has them.</summary>
    private static readonly HashSet<string> Everyday = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "off", "room", "home", "house", "family", "like", "feel", "back", "point", "current", "auto", "sound",
        "level", "mode", "time", "day", "new", "set", "turn", "all", "with", "display", "power", "station",
    };

    /// <summary>The devices <paramref name="said"/> seems to be about, best fit only; none if it isn't about any.</summary>
    public static IReadOnlyList<HomeDevice> In(string said, IReadOnlyList<HomeDevice> devices)
    {
        var words = HomeLights.Words(said).Where(w => w.Length > 2 && !Everyday.Contains(w)).ToHashSet(StringComparer.Ordinal);
        if (words.Count == 0)
        {
            return [];
        }

        // By a word of its name; its room only says which of them.
        var found = devices
            .Select(d => (Device: d, Name: HomeLights.Words(d.Name), Area: HomeLights.Words(d.Area ?? "")))
            .Where(d => d.Name.Any(words.Contains))
            .Select(d => (d.Device, Fit: d.Name.Concat(d.Area).Distinct().Count(words.Contains)))
            // A sensor takes two: "what's the temperature tomorrow" isn't about the one in the fan.
            .Where(d => d.Fit > 1 || !HomeTool.IsSensor(d.Device))
            .ToList();
        var things = found.Where(d => !HomeTool.IsSensor(d.Device)).ToList();
        found = things.Count > 0 ? things : found;
        return found.Count == 0 ? [] : [.. found.Where(d => d.Fit == found.Max(f => f.Fit)).Select(d => d.Device).DistinctBy(d => d.Name)];
    }

    /// <summary>The note for the prompt, or null.</summary>
    public static string? Note(string said, IReadOnlyList<HomeDevice> devices)
    {
        var about = In(said, devices);
        if (about.Count == 0)
        {
            return null;
        }

        var names = string.Join(", ", about.Take(MaxNamed).Select(d => d.Name)) + (about.Count > MaxNamed ? " and more" : "");
        var work = about.Any(HomeLights.IsLight) ? $"home or {SetLightsTool.Name} to work" : "work";
        return about.Count == 1
            ? $"In their home there is: {names}. Use home to see how it is or {work} it."
            : $"In their home there are: {names}. Use home to see how they are or {work} them.";
    }
}
