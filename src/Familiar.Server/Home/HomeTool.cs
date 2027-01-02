using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Familiar.Agent.Tools;
using Familiar.Domain.Hooks;
using Familiar.Domain.Tools;
using Familiar.Server.Tools;

namespace Familiar.Server.Home;

/// <summary>
/// home: the user's smart home, through Home Assistant's Assist (BACKLOG item 29). "do" hands over
/// a command in plain words; "check" reads how the exposed devices are now. The description names
/// the devices, so the model knows the kettle is something it can switch.
/// </summary>
/// <remarks>
/// Doing doesn't ask first - "lights off" shouldn't need a yes - except for what lets someone in:
/// unlocking, opening a door or the garage, disarming an alarm. And like the familiar's other
/// changes, it asks after a look-up, when outside text has been in the conversation.
/// </remarks>
public sealed partial class HomeTool(HomeAssistant home, HomeAssistantLink link) : ITool, IRiskPerCall
{
    /// <summary>At most this much of the device list goes into the description, which every turn pays for.</summary>
    public const int MaxListed = 1200;

    private static readonly string[] Whats = ["do", "check"];

    private IReadOnlyList<HomeDevice> _devices = HomeAssistant.DevicesOf(link);

    public ToolDefinition Definition => new(
        "home",
        "Works the user's smart home through Home Assistant: switches lights, plugs and fans on and off, sets a light's " +
        "brightness or colour or a fan's speed, sets the heating, opens and closes blinds, locks doors, plays and pauses media, and " +
        "reads its sensors - temperatures inside and out, a weather station, humidity, doors and windows. Never guess " +
        "how anything in the house is - a temperature, whether something's on - ask it; and when the user asks what " +
        "Home Assistant or a sensor says, check before ever saying you can't see it. " +
        "do: say the command simply, as you would to a smart speaker, naming the device or room (\"turn off the " +
        "kitchen light\", \"set the temperature in the hall to 21\", \"set the office fan to speed 3\", \"is the garage door open\"); " +
        "each change is a new call, and say the device's name, never \"it\". check: how things are " +
        "now, in a room or the whole house. Devices get added, and this list of them can be out of date: check also looks for new ones. So " +
        "never say from the list, or from what you said before, that something isn't there: check first, every time it's asked. " +
        "Asked to refresh the devices, check \"refresh\"." + Listed(),
        ToolSchema.Object(
            ["what", "command"],
            ("what", ToolSchema.Enum("do: a command or question for the home; check: how the devices are now.", Whats)),
            ("command", ToolSchema.String("do: the command, in plain words, with the device or room by name. check: a room or device, or \"everything\"."))),
        ToolRisk.WriteOwn);

    public ToolRisk RiskOf(JsonObject arguments) => Read(arguments) switch
    {
        (true, _) => ToolRisk.Read,
        (false, var command) when LetsSomeoneIn().IsMatch(command ?? "") => ToolRisk.WriteExternal,
        _ => ToolRisk.WriteOwn,
    };

    public string Describe(JsonObject arguments) => Read(arguments) switch
    {
        (true, _) => "Check the house",
        (false, var command) => $"Tell Home Assistant: “{command}”",
    };

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        try
        {
            var (check, text) = Read(arguments);
            if (text is not null && Refresh().IsMatch(text))
            {
                return await RefreshAsync(ct);
            }

            return check ? await CheckAsync(text, ct) : await DoHereAsync(context, text, ct);
        }
        catch (HomeAssistantException exception)
        {
            return ToolResult.Failure($"{exception.Message} Tell the user it didn't work.", "Home Assistant didn't answer");
        }
    }

    /// <summary>As meant where it was said: to a speaker in the living room, "the lights" are the living room's.</summary>
    private async Task<ToolResult> DoHereAsync(ToolContext context, string? command, CancellationToken ct)
    {
        var meant = string.IsNullOrEmpty(command) ? null : HomeRooms.Here(command, context.Asked, context.Through?.Room, _devices);
        if (meant?.Problem is { } problem)
        {
            return ToolResult.Failure(problem, "Which one?");
        }

        if (meant is null || meant.Commands.Count == 1)
        {
            var did = await DoAsync(meant?.Commands[0] ?? command, ct);
            // Seen later in the account's chat, "Turned on the lights" doesn't say whose: what was sent does.
            return context.Through is null || meant is null || !did.Ok ? did : did with { Summary = $"{did.Summary} (“{meant.Commands[0]}”)" };
        }

        // One each for several of them: what worked is said too, if one doesn't.
        var said = new List<string>();
        foreach (var one in meant.Commands)
        {
            var result = await DoAsync(one, ct);
            if (!result.Ok)
            {
                result.Data["already_done"] = string.Join("; ", said);
                return result;
            }

            said.Add(one);
        }

        return ToolResult.Success(new JsonObject { ["ok"] = true, ["done"] = new JsonArray([.. said.Select(s => JsonValue.Create(s))]) }, $"Home: “{string.Join("”, “", said)}”");
    }

    private async Task<ToolResult> DoAsync(string? command, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(command))
        {
            return ToolResult.Failure("Say the command, e.g. \"turn off the kitchen light\".");
        }

        // Lights' brightness and colour are set directly, however it's worded.
        if (HomeLights.Parse(command, _devices) is { } lights)
        {
            return await new SetLightsTool(home, link).SetAsync(lights.Lights, lights.Setting, ct);
        }

        var answer = await home.AssistAsync(link, command, ct);
        if (!answer.Ok)
        {
            // A name it didn't know, or wording it doesn't: say what there is and how Assist likes to
            // be asked, so one more try can get it right.
            var hint = answer.Code switch
            {
                "no_valid_targets" when _devices.Count > 0 =>
                    $" It knows these: {string.Join("; ", Rooms(_devices))}. If one of them is what the user meant, call home again now with its name; if none is, tell the user.",
                "no_intent_match" =>
                    " It didn't follow the wording. Call home again now, worded its way: \"turn on the <device>\", " +
                    "\"set the temperature in the <room> to 21\", \"is the <device> on\"" + (_devices.Count > 0 ? $". Its devices: {string.Join("; ", Rooms(_devices))}." : "."),
                _ => " Tell the user it didn't work.",
            };
            return ToolResult.Failure($"Home Assistant said: “{answer.Speech}”.{hint}", "Home Assistant didn't understand");
        }

        var data = new JsonObject { ["ok"] = true, ["said"] = answer.Speech };
        if (answer.Done.Count > 0)
        {
            data["done"] = new JsonArray([.. answer.Done.Select(n => JsonValue.Create(n))]);
        }

        if (answer.Failed.Count > 0)
        {
            data["failed"] = new JsonArray([.. answer.Failed.Select(n => JsonValue.Create(n))]);
        }

        return ToolResult.Success(data, $"Home: {answer.Speech}");
    }

    /// <summary>Asks Home Assistant for its devices again, and says how that went: it can't be seen from a speaker.</summary>
    private async Task<ToolResult> RefreshAsync(CancellationToken ct)
    {
        var fresh = await home.LinkAsync(link.AccountId, TimeSpan.Zero, ct, patience: TimeSpan.FromSeconds(10));
        if (fresh is null || fresh.LastError is not null || fresh.RefreshedAt == link.RefreshedAt)
        {
            return ToolResult.Failure($"{fresh?.LastError ?? "Home Assistant didn't answer in time."} Tell the user the devices couldn't be refreshed, and why.", "Couldn't refresh the devices");
        }

        var before = _devices.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
        _devices = HomeAssistant.DevicesOf(fresh);
        return ToolResult.Success(
            new JsonObject
            {
                ["ok"] = true,
                ["refreshed"] = Count(_devices.Count),
                ["new"] = new JsonArray([.. _devices.Where(d => !before.Contains(d.Id)).Select(d => JsonValue.Create(d.Name))]),
                ["devices"] = Rooms(_devices, MaxListed),
            },
            $"Refreshed {Count(_devices.Count)}");
    }

    private async Task<ToolResult> CheckAsync(string? room, CancellationToken ct)
    {
        // Read out as all there is, so it has to be: a fan added a moment ago is one of them.
        if (await home.LinkAsync(link.AccountId, HomeAssistant.FreshForCheck, ct) is { } fresh)
        {
            _devices = HomeAssistant.DevicesOf(fresh);
        }

        if (_devices.Count == 0)
        {
            return ToolResult.Failure("Familiar can't see which devices are exposed. Use do with a question instead, e.g. \"is the kitchen light on\".");
        }

        var devices = string.IsNullOrEmpty(room) || Everywhere().IsMatch(room)
            ? _devices
            : [.. _devices.Where(d => Mentions(d.Area, room) || Mentions(d.Name, room) || Fits(d, room))];
        if (devices.Count == 0)
        {
            return ToolResult.Failure($"No room or device called “{room}”. The rooms are: {string.Join(", ", _devices.Select(d => d.Area ?? "no room").Distinct())}.");
        }

        var states = (await home.StatesAsync(link, devices, ct)).ToDictionary(s => s["id"]!.GetValue<string>());
        var lines = new JsonArray();
        foreach (var device in devices)
        {
            if (states.TryGetValue(device.Id, out var state))
            {
                lines.Add($"{device.Name}{(device.Area is { } area ? $" ({area})" : "")}: {Say(state)}");
            }
        }

        return ToolResult.Success(new JsonObject { ["ok"] = true, ["devices"] = lines }, $"Checked {Count(lines.Count)}");
    }

    /// <summary>A device's state as said: "on, 40%", "21 °C", "heat, set to 20, 19.5 now".</summary>
    private static string Say(JsonObject state)
    {
        // "playing The News", not "playing, playing The News".
        var playing = state["playing"]?.GetValue<string>();
        var now = state["state"]?.GetValue<string>() ?? "unknown";
        var say = new StringBuilder(playing is not null && now == "playing" ? $"playing {playing}" : now);
        if (state["unit"]?.GetValue<string>() is { } unit)
        {
            say.Append(' ').Append(unit);
        }

        if (state["brightness"] is JsonValue brightness && brightness.TryGetValue<double>(out var b))
        {
            say.Append($", {Math.Round(b / 255 * 100)}%");
        }

        // Off, a fan still says the speed it was last at. In steps, which is how they're numbered and asked for.
        if (now == "on" && state["speed"] is JsonValue speed && speed.TryGetValue<double>(out var at))
        {
            var speeds = state["speed_step"] is JsonValue each && each.TryGetValue<double>(out var step) && step > 0 ? (int)Math.Round(100 / step) : 0;
            say.Append(speeds is > 1 and < 100 ? $", speed {Math.Round(at * speeds / 100)} of {speeds}" : $", {Math.Round(at)}%");
        }

        if (state["target"] is JsonValue target)
        {
            say.Append($", set to {target}");
        }

        if (state["current"] is JsonValue current)
        {
            say.Append($", {current} now");
        }

        if (state["position"] is JsonValue position)
        {
            say.Append($", {position}% open");
        }

        if (playing is not null && now != "playing")
        {
            say.Append($", {playing}");
        }

        return say.ToString();
    }

    /// <summary>
    /// Whether it's a check, and the command or room. The model often puts it all in "what" -
    /// "check TV", "do, is the TV on?" - so what follows do or check is read as the rest.
    /// </summary>
    private static (bool Check, string? Text) Read(JsonObject arguments)
    {
        var what = ToolArgs.String(arguments, "what") ?? "";
        var command = ToolArgs.String(arguments, "command");
        var room = ToolArgs.String(arguments, "room");
        var said = DoOrCheck().Match(what);
        var check = said.Success
            ? said.Groups[1].Value.Equals("check", StringComparison.OrdinalIgnoreCase)
            : command is null && room is not null;
        var rest = said.Success ? said.Groups[2].Value.Trim() : what;
        return check
            ? (true, room ?? command ?? (rest.Length > 0 ? rest : null))
            : (false, command ?? (rest.Length > 0 ? rest : null));
    }

    private static bool Mentions(string? name, string said) =>
        name is not null && (name.Contains(said, StringComparison.OrdinalIgnoreCase) || said.Contains(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Words of a check that don't say what to check, in <see cref="HomeLights.Words"/>' form ("status" as statu).</summary>
    private static readonly HashSet<string> CheckFiller = new(StringComparer.Ordinal)
    {
        "the", "a", "my", "our", "of", "in", "on", "at", "for", "and", "all", "any", "every", "each", "check", "get", "read", "what", "how", "is", "are",
        "status", "statu", "statuse", "state", "speed", "setting", "level", "current", "currently", "now", "device", "house", "home",
    };

    /// <summary>Every word that says anything is in its name or room: "fans", "the status of all the bedroom lamps".</summary>
    private static bool Fits(HomeDevice device, string said)
    {
        var words = HomeLights.Words(said).Where(w => !CheckFiller.Contains(w)).ToList();
        var known = HomeLights.Words($"{device.Name} {device.Area}");
        return words.Count > 0 && words.All(known.Contains);
    }

    private static string Count(int n) => n == 1 ? "1 device" : $"{n} devices";

    /// <summary>The devices by room: "Kitchen: Kitchen light, Kettle".</summary>
    private static IEnumerable<string> Rooms(IEnumerable<HomeDevice> devices) =>
        devices.GroupBy(d => d.Area).Select(g => $"{g.Key ?? "Elsewhere"}: {string.Join(", ", g.Select(d => d.Name).Distinct())}");

    private string Listed() => _devices.Count == 0 ? "" : $" Its devices when last looked: {Rooms(_devices, MaxListed)}";

    internal static bool IsSensor(HomeDevice device) =>
        device.Id.StartsWith("sensor.", StringComparison.Ordinal) || device.Id.StartsWith("binary_sensor.", StringComparison.Ordinal);

    /// <summary>
    /// The devices by room, for a description: as many rooms as fit in <paramref name="max"/>. When they
    /// don't all, sensors are the first to go, leaving only where they are: a house has dozens, and
    /// a fan pushed off the end by them is a fan the model says isn't there.
    /// </summary>
    internal static string Rooms(IEnumerable<HomeDevice> devices, int max)
    {
        var all = devices.ToList();
        var sensors = all.Where(IsSensor).ToList();
        if (sensors.Count > 0 && Rooms(all).Sum(r => r.Length + 2) > max)
        {
            var places = $"Sensors, by name with check, in: {string.Join(", ", sensors.Select(s => s.Area ?? "no room").Distinct())}.";
            return $"{Rooms(all.Except(sensors), Math.Max(0, max - places.Length - 1))} {places}".Trim();
        }

        devices = all;
        var listed = new StringBuilder();
        foreach (var room in Rooms(devices))
        {
            if (listed.Length + room.Length > max)
            {
                // Rooms past the cut - and devices in no room, listed last - are still there by name.
                listed.Append("And more not listed here, found by name. ");
                break;
            }

            listed.Append(room).Append(". ");
        }

        return listed.ToString().TrimEnd();
    }

    [GeneratedRegex(@"^\s*(do|check)\b[\s,:;-]*(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DoOrCheck();

    /// <summary>"refresh", "refresh the home assistant device list", but not "refresh rate" of something.</summary>
    [GeneratedRegex(@"^\W*(please )?(refresh|reload|update|rescan)( (the|my|all|list|of|home|assistant|smart|house|devices?|everything))*\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex Refresh();

    [GeneratedRegex(@"^(the )?(everything|everywhere|all|any|anything|anywhere|whole house|house|home|all rooms)$", RegexOptions.IgnoreCase)]
    private static partial Regex Everywhere();

    [GeneratedRegex(@"\b(unlock|disarm)|\bopen\b.*\b(door|garage|gate)|\b(door|garage|gate)\b.*\bopen\b", RegexOptions.IgnoreCase)]
    private static partial Regex LetsSomeoneIn();
}
