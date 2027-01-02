using System.Text.Json.Nodes;
using Familiar.Agent.Tools;
using Familiar.Domain.Hooks;
using Familiar.Domain.Tools;

namespace Familiar.Server.Home;

/// <summary>
/// Sets lights' brightness and colour, by name or room. Its own tool rather than part of
/// <see cref="HomeTool"/>, with everything it needs required: offered as choices to leave out, the
/// model left them out, or told the user it could only turn lights on and off.
/// </summary>
public sealed class SetLightsTool(HomeAssistant home, HomeAssistantLink link) : ITool
{
    public const string Name = "set_lights";

    private readonly IReadOnlyList<HomeDevice> _devices = HomeAssistant.DevicesOf(link);

    public ToolDefinition Definition => new(
        Name,
        "Sets lights to any brightness from 1 to 100%, any colour, or both, turning them on if they're off. Use this, not " +
        $"home, for a light's brightness or colour; home still turns lights on and off. The lights: {HomeTool.Rooms(_devices.Where(HomeLights.IsLight), HomeTool.MaxListed)}",
        ToolSchema.Object(
            ["lights", "to"],
            ("lights", ToolSchema.StringList("Each light by name, or a room for all of its lights.")),
            ("to", ToolSchema.String("What to set them to, in English: \"100%\", \"blue\", \"warm white\", \"red at 30%\"."))),
        ToolRisk.WriteOwn);

    public string Describe(JsonObject arguments) =>
        $"Set the lights ({string.Join(", ", ToolArgs.Strings(arguments, "lights"))}) to {ToolArgs.String(arguments, "to")}";

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        var to = ToolArgs.String(arguments, "to");
        if (HomeLights.Setting(to) is not { } setting)
        {
            return ToolResult.Failure($"“{to}” isn't a brightness or colour it knows, so nothing was changed. Call it again now with a percentage, " +
                "a plain colour (red, orange, yellow, green, blue, purple, pink, warm white, cool white), or both, like \"red at 30%\".");
        }

        var names = ToolArgs.Strings(arguments, "lights");
        var here = HomeRooms.Lights(names, context.Asked, context.Through?.Room, _devices);
        if (here is { Count: 0 } && names.Count > 0)
        {
            return ToolResult.Failure(HomeRooms.None("light", context.Through!.Room!, _devices.Where(HomeLights.IsLight)), "Which light?");
        }

        var lights = new List<HomeDevice>(here ?? []);
        foreach (var name in here is null ? names : [])
        {
            var found = HomeLights.Find(name, _devices);
            if (found.Count == 0)
            {
                return ToolResult.Failure($"No light called “{name}”, so nothing was changed. If one of those listed is what the user meant, call it again now with its name; if none is, tell the user.");
            }

            lights.AddRange(found);
        }

        if (lights.Count == 0)
        {
            return ToolResult.Failure("Say which lights.");
        }

        try
        {
            return await SetAsync([.. lights.Distinct()], setting, ct);
        }
        catch (HomeAssistantException exception)
        {
            return ToolResult.Failure($"{exception.Message} Tell the user it didn't work.", "Home Assistant didn't answer");
        }
    }

    /// <summary>
    /// Sets them, each only as far as it can go: Home Assistant takes a colour for a light that has
    /// none without a word, and the familiar would then say it had turned green.
    /// </summary>
    internal async Task<ToolResult> SetAsync(IReadOnlyList<HomeDevice> lights, LightSetting setting, CancellationToken ct)
    {
        var states = (await home.StatesAsync(link, lights, ct)).ToDictionary(s => s["id"]!.GetValue<string>());
        var problems = new List<string>();
        var done = new List<string>();
        var plans = new List<(HomeDevice Light, LightSetting Setting)>();
        foreach (var light in lights)
        {
            if (!states.TryGetValue(light.Id, out var state) || state["state"]?.GetValue<string>() == "unavailable")
            {
                problems.Add($"{light.Name} isn't answering: it may be off at the wall");
                continue;
            }

            HashSet<string> modes = state["modes"] is JsonArray list ? [.. list.Select(m => m?.GetValue<string>()).OfType<string>()] : [];
            var coloured = modes.Overlaps(["hs", "rgb", "rgbw", "rgbww", "xy"]);
            var can = new LightSetting(
                setting.Brightness is 0 || modes.Any(m => m is not ("onoff" or "unknown")) ? setting.Brightness : null,
                coloured || (setting.Colour?.Kelvin is not null && modes.Contains("color_temp")) ? setting.Colour : null);
            if (can.Brightness != setting.Brightness)
            {
                problems.Add($"{light.Name} can't be dimmed, only turned on and off");
            }
            else if (can.Colour != setting.Colour)
            {
                problems.Add($"{light.Name} can't change colour");
            }

            if (can.Brightness is not null || can.Colour is not null)
            {
                plans.Add((light, can));
            }
        }

        foreach (var plan in plans.GroupBy(p => p.Setting, p => p.Light))
        {
            await home.SetLightsAsync(link, [.. plan], plan.Key, ct);
            done.Add($"{string.Join(", ", plan.Select(l => l.Name))}: {Say(plan.Key)}");
        }

        if (done.Count == 0)
        {
            return ToolResult.Failure($"Nothing was changed. {string.Join(". ", problems)}. Tell the user.", "The lights can't do that");
        }

        var data = new JsonObject { ["ok"] = true, ["set"] = new JsonArray([.. done.Select(d => JsonValue.Create(d))]) };
        if (problems.Count > 0)
        {
            data["not_done"] = new JsonArray([.. problems.Select(p => JsonValue.Create(p))]);
        }

        return ToolResult.Success(data, $"Home: {string.Join("; ", done)}");
    }

    private static string Say(LightSetting setting) => setting.Brightness == 0
        ? "off"
        : string.Join(", ", new[] { setting.Colour?.Name, setting.Brightness is { } b ? $"{b}%" : null }.OfType<string>());
}
