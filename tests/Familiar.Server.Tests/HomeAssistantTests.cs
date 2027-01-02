using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Familiar.Agent.Llm;
using Familiar.Server.Conversation;
using Familiar.Server.Home;
using Familiar.Server.Tests.Infrastructure;
using Familiar.Server.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Familiar.Server.Tests;

/// <summary>BACKLOG item 29: the familiar works the devices exposed to Assist in Home Assistant.</summary>
[Collection(PostgresCollection.Name)]
public sealed partial class HomeAssistantTests(PostgresFixture postgres)
{
    private const string Token = "ha-test-token";

    /// <summary>
    /// A small house, as Home Assistant would answer: a kitchen light and a front door lock exposed
    /// to Assist, a heater that isn't. Assist knows the light and the lock by name.
    /// </summary>
    private sealed class House : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public List<(string Text, string? Agent)> Commands { get; } = [];
        public List<string> Lights { get; } = [];

        /// <summary>Added to Assist since: a fan, as the user would add one.</summary>
        public bool HasFan { get; set; }

        /// <summary>Whether the websocket answers at all.</summary>
        public bool Down { get; set; }

        /// <summary>How many times the exposed devices were asked for.</summary>
        public int Asked { get; private set; }

        private House(WebApplication app) => _app = app;

        public TestServer Server => _app.GetTestServer();

        public static async Task<House> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            var app = builder.Build();
            var house = new House(app);
            app.UseWebSockets();

            bool Authorized(HttpContext http) => http.Request.Headers.Authorization == $"Bearer {Token}";
            var states = new Dictionary<string, JsonObject>
            {
                ["light.kitchen"] = new() { ["id"] = "light.kitchen", ["name"] = "Kitchen light", ["area"] = "Kitchen", ["state"] = "on", ["brightness"] = 102, ["modes"] = new JsonArray("color_temp", "hs") },
                ["light.hall"] = new() { ["id"] = "light.hall", ["name"] = "Hall light", ["area"] = "Hall", ["state"] = "off", ["modes"] = new JsonArray("brightness") },
                ["light.porch"] = new() { ["id"] = "light.porch", ["name"] = "Porch light", ["area"] = "Porch", ["state"] = "off", ["modes"] = new JsonArray("onoff") },
                ["lock.front_door"] = new() { ["id"] = "lock.front_door", ["name"] = "Front door", ["area"] = "Hall", ["state"] = "locked" },
                ["fan.sams"] = new() { ["id"] = "fan.sams", ["name"] = "Sam's Fan", ["area"] = "Main Bedroom", ["state"] = "on", ["speed"] = 42, ["speed_step"] = 100.0 / 12 },
                ["switch.heater"] = new() { ["id"] = "switch.heater", ["name"] = "Heater", ["area"] = "Shed", ["state"] = "off" },
            };

            app.MapGet("/api/", (HttpContext http) => Authorized(http) ? Results.Ok(new { message = "API running." }) : Results.Unauthorized());
            app.MapPost("/api/conversation/process", async (HttpContext http) =>
            {
                if (!Authorized(http))
                {
                    return Results.Unauthorized();
                }

                var body = (await http.Request.ReadFromJsonAsync<JsonObject>())!;
                var text = body["text"]!.GetValue<string>();
                lock (house.Commands)
                {
                    house.Commands.Add((text, body["agent_id"]?.GetValue<string>()));
                }

                return text.Contains("kitchen", StringComparison.OrdinalIgnoreCase) || text.Contains("front door", StringComparison.OrdinalIgnoreCase)
                    ? Results.Json(Answer("action_done", "Done", new JsonObject { ["success"] = new JsonArray(new JsonObject { ["name"] = "Kitchen light", ["type"] = "entity" }), ["failed"] = new JsonArray() }))
                    : Results.Json(Answer("error", "Sorry, I am not aware of any device called lounge lamp", new JsonObject { ["code"] = "no_valid_targets" }));
            });

            app.MapPost("/api/services/light/{service}", async (string service, HttpContext http) =>
            {
                if (!Authorized(http))
                {
                    return Results.Unauthorized();
                }

                var body = (await http.Request.ReadFromJsonAsync<JsonObject>())!;
                lock (house.Commands)
                {
                    house.Lights.Add($"{service} {body.ToJsonString()}");
                }

                return Results.Json(new JsonArray());
            });

            // No Jinja here: the ids from the template's first line, and the shape from what it asks for.
            app.MapPost("/api/template", async (HttpContext http) =>
            {
                if (!Authorized(http))
                {
                    return Results.Unauthorized();
                }

                var template = (await http.Request.ReadFromJsonAsync<JsonObject>())!["template"]!.GetValue<string>();
                var ids = JsonNode.Parse(SetIds().Match(template).Groups[1].Value)!.AsArray().Select(i => i!.GetValue<string>()).ToHashSet();
                var wantsState = template.Contains("s.state", StringComparison.Ordinal);
                var found = new JsonArray([.. states.Values.Where(s => ids.Contains(s["id"]!.GetValue<string>())).Select(s => wantsState
                    ? new JsonObject { ["id"] = s["id"]!.DeepClone(), ["state"] = s["state"]!.DeepClone(), ["brightness"] = s["brightness"]?.DeepClone(), ["unit"] = null, ["modes"] = s["modes"]?.DeepClone(), ["speed"] = s["speed"]?.DeepClone(), ["speed_step"] = s["speed_step"]?.DeepClone() }
                    : new JsonObject { ["id"] = s["id"]!.DeepClone(), ["name"] = s["name"]!.DeepClone(), ["area"] = s["area"]!.DeepClone() })]);
                return Results.Text(found.ToJsonString(), "text/plain");
            });

            app.Map("/api/websocket", async (HttpContext http) =>
            {
                house.Asked++;
                if (house.Down)
                {
                    http.Response.StatusCode = StatusCodes.Status502BadGateway;
                    return;
                }

                using var socket = await http.WebSockets.AcceptWebSocketAsync();
                await SendAsync(socket, new JsonObject { ["type"] = "auth_required" });
                var auth = await ReceiveAsync(socket);
                if (auth["access_token"]?.GetValue<string>() != Token)
                {
                    await SendAsync(socket, new JsonObject { ["type"] = "auth_invalid" });
                    return;
                }

                await SendAsync(socket, new JsonObject { ["type"] = "auth_ok" });
                var ask = await ReceiveAsync(socket);
                await SendAsync(socket, new JsonObject
                {
                    ["id"] = ask["id"]!.DeepClone(),
                    ["type"] = "result",
                    ["success"] = true,
                    ["result"] = new JsonObject
                    {
                        ["exposed_entities"] = new JsonObject
                        {
                            ["light.kitchen"] = new JsonObject { ["conversation"] = true, ["cloud.alexa"] = false },
                            ["lock.front_door"] = new JsonObject { ["conversation"] = true },
                            ["light.hall"] = new JsonObject { ["conversation"] = true },
                            ["light.porch"] = new JsonObject { ["conversation"] = true },
                            ["fan.sams"] = new JsonObject { ["conversation"] = house.HasFan },
                            ["switch.heater"] = new JsonObject { ["conversation"] = false, ["cloud.alexa"] = true },
                        },
                    },
                });
                await socket.ReceiveAsync(new byte[1024], CancellationToken.None);
            });

            await app.StartAsync();
            return house;
        }

        private static JsonObject Answer(string type, string speech, JsonObject data) => new()
        {
            ["response"] = new JsonObject
            {
                ["speech"] = new JsonObject { ["plain"] = new JsonObject { ["speech"] = speech, ["extra_data"] = null } },
                ["response_type"] = type,
                ["data"] = data,
            },
            ["conversation_id"] = "abc",
        };

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private sealed class TestSockets(TestServer server) : HomeAssistantSockets
    {
        public override Task<WebSocket> ConnectAsync(Uri uri, CancellationToken ct) => server.CreateWebSocketClient().ConnectAsync(uri, ct);
    }

    private static Task SendAsync(WebSocket socket, JsonObject message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonObject> ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[16 * 1024];
        var received = await socket.ReceiveAsync(buffer, CancellationToken.None);
        return JsonNode.Parse(buffer.AsSpan(0, received.Count))!.AsObject();
    }

    [GeneratedRegex(@"\{% set ids = (\[.*?\]) %\}")]
    private static partial Regex SetIds();

    private static readonly HomeDevice[] Lamps =
    [
        new("light.h1", "Hydra Lamp One", "Family Room"), new("light.h2", "Hydra Lamp Two", "Family Room"), new("light.h", "Hydra Lamp", null),
        new("light.l2", "Lamp 2", "Living Room"), new("light.tall", "Tall Lamp", "Living Room"), new("light.master", "Overhead", "Master Bedroom"),
        new("light.spare", "Spare light", "Bedroom"), new("cover.l", "Living room blinds", "Living Room"),
    ];

    [Theory]
    [InlineData("turn on the hydra lamp to 100%", "light.h 100")]
    [InlineData("set Hydra Lamp 1 brightness to 40 percent", "light.h1 40")]
    [InlineData("set the hydra lamps to light blue", "light.h lightblue")]
    [InlineData("turn the living room lights red at 30%", "light.l2 light.tall 30 red")]
    [InlineData("set the living room to warm white", "light.l2 light.tall 2700")]
    [InlineData("set the master bedroom lights to 5%", "light.master 5")]
    [InlineData("set all the lights to 10%", "light.h1 light.h2 light.h light.l2 light.tall light.master light.spare 10")]
    [InlineData("set the living room blinds to 50%", null)] // Not lights.
    [InlineData("set hydra lamp one and two to 50%", null)] // Half of it isn't enough.
    [InlineData("turn off the tall lamp", null)]
    [InlineData("set the heating to 21", null)]
    public void Brightness_and_colour_are_read_however_theyre_worded(string command, string? expected)
    {
        var read = HomeLights.Parse(command, Lamps);
        var said = read is not { } r ? null : string.Join(' ', r.Lights.Select(l => l.Id)
            .Append(r.Setting.Brightness?.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(r.Setting.Colour?.Kelvin?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? r.Setting.Colour?.Name.Replace(" ", "", StringComparison.Ordinal))
            .OfType<string>());
        Assert.Equal(expected, said);
    }

    [Theory]
    [InlineData("100%", "100")]
    [InlineData("50", "50")]
    [InlineData("Light blue", "light blue")]
    [InlineData("red at 30%", "30 red")]
    [InlineData("30% red", "30 red")]
    [InlineData("warm white at half brightness", "50 warm white")]
    [InlineData("full brightness", "100")]
    [InlineData("50% brightness, green", "50 green")]
    [InlineData("off", "0")]
    [InlineData("150%", null)]
    [InlineData("sparkly", null)]
    [InlineData("window text", null)]
    [InlineData("", null)]
    public void A_setting_is_a_brightness_a_colour_or_both(string to, string? expected)
    {
        var read = HomeLights.Setting(to);
        Assert.Equal(expected, read is null ? null : $"{read.Brightness} {read.Colour?.Name}".Trim());
    }

    [Fact]
    public void Sensors_give_way_to_what_can_be_worked_in_a_long_list()
    {
        HomeDevice[] devices =
        [
            .. Enumerable.Range(1, 60).Select(i => new HomeDevice($"sensor.weather_{i}", $"Weather Station Reading {i}", "Garden")),
            new("fan.spare", "Spare Fan", "Spare Bedroom"), new("light.spare", "Spare Lamp", "Spare Bedroom"), new("switch.spare", "Spare Lamp", "Spare Bedroom"),
        ];
        Assert.Equal("Spare Bedroom: Spare Fan, Spare Lamp. Sensors, by name with check, in: Garden.", HomeTool.Rooms(devices, HomeTool.MaxListed));
        Assert.Contains("Garden: Weather Station Reading 60. ", HomeTool.Rooms(devices.Skip(59), HomeTool.MaxListed), StringComparison.Ordinal);
    }

    private static readonly HomeDevice[] Fans =
    [
        .. Lamps, new("fan.sam", "Sam's Fan", "Master Bedroom"), new("sensor.sam", "Sam's Fan Temperature", "Master Bedroom"),
        new("fan.living", "Living Room Fan", "Living Room"), new("sensor.out", "Weather Station Temperature", "Outside"),
    ];

    [Theory]
    [InlineData("what is the status of the fans", "Sam's Fan, Living Room Fan")]
    [InlineData("how fast is Sam’s fan going?", "Sam's Fan")]
    [InlineData("are there any fans in the master bedroom", "Sam's Fan")]
    [InlineData("set the tall lamp to blue", "Tall Lamp")]
    [InlineData("what does the weather station say the temperature is", "Weather Station Temperature")]
    [InlineData("what's the temperature tomorrow", null)]
    [InlineData("my family is coming back on Friday", null)]
    [InlineData("tell me a joke", null)]
    public void The_devices_a_message_is_about_are_named_beside_it(string said, string? expected)
    {
        var about = HomeMentions.In(said, Fans);
        Assert.Equal(expected, about.Count == 0 ? null : string.Join(", ", about.Select(d => d.Name)));
        Assert.Equal(expected is null, HomeMentions.Note(said, Fans) is null);
    }

    /// <summary>A device added in Home Assistant is found without anyone pressing Refresh in Settings.</summary>
    [Fact]
    public async Task A_device_added_later_is_found()
    {
        await using var house = await House.StartAsync();
        var handler = house.Server.CreateHandler();
        var clock = new SteppedClock();
        await using var app = new FamiliarAppFactory(await postgres.CreateDatabaseAsync(), clock: clock, services: s =>
        {
            s.AddHttpClient(nameof(HomeAssistant)).ConfigurePrimaryHttpMessageHandler(() => handler);
            s.AddSingleton<HomeAssistantSockets>(new TestSockets(house.Server));
        });
        app.Llm
            .ThenCall("home", """{"what": "check", "command": "main bedroom"}""").ThenSay("[relaxed:0.5] Sam's fan's on.")
            .ThenCall("home", """{"what": "check", "command": "check the status of all fans"}""").ThenSay("[relaxed:0.5] Still on.")
            .ThenSay("[relaxed:0.5] Hello.")
            .ThenSay("[relaxed:0.5] Hello again.")
            .ThenCall("home", """{"what": "do", "command": "set Sam’s fan to speed 3"}""").ThenSay("[relaxed:0.5] Trying.")
            .ThenCall("home", """{"what": "do", "command": "refresh the devices"}""").ThenSay("[relaxed:0.5] Found Sam's fan.")
            .ThenCall("home", """{"what": "check", "command": "refresh"}""").ThenSay("[sad:0.5] It didn't answer.");
        var client = app.CreateClient();
        (await client.RegisterAsync("fanowner")).EnsureSuccessStatusCode();
        await client.PutAsJsonAsync("/api/home-assistant", new HomeAssistantRequest("http://ha.test:8123", Token));
        await using var stream = await SseClient.ConnectAsync(client);
        await stream.ReadUntilAsync(EventTypes.Ready);
        async Task SayAsync(string text)
        {
            await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest(text, "UTC"));
            await stream.ReadUntilStateAsync(FamiliarState.Idle);
        }

        string Result() => app.Llm.LastPrompt!.Last(m => m.Role == ChatRole.Tool).Content;
        string Described() => app.Llm.LastTools!.Single(t => t.Name == "home").Description;

        // Added a minute after: too soon for a turn to ask again, but a check does.
        house.HasFan = true;
        clock.Step(TimeSpan.FromMinutes(1));
        await SayAsync("how's the main bedroom?");
        Assert.Contains("Sam's Fan (Main Bedroom): on, speed 5 of 12", Result(), StringComparison.Ordinal);

        // And it's known from then on, and found by the kind of thing it is, the way the model asks.
        await SayAsync("and the fans?");
        Assert.Contains("Sam's Fan", Result(), StringComparison.Ordinal);
        Assert.Contains("Main Bedroom: Sam's Fan", Described(), StringComparison.Ordinal);

        // Home Assistant goes down: the list stays, and it's asked once, not on every turn.
        house.Down = true;
        clock.Step(TimeSpan.FromMinutes(6));
        var asked = house.Asked;
        await SayAsync("hello");
        await SayAsync("hello again");
        Assert.Equal(asked + 1, house.Asked);
        Assert.Contains("Main Bedroom: Sam's Fan", Described(), StringComparison.Ordinal);

        // Back, and with the fan taken out of Assist: a turn finds that by itself.
        house.Down = false;
        house.HasFan = false;
        clock.Step(TimeSpan.FromMinutes(6));
        await SayAsync("set the fan to three");
        Assert.DoesNotContain("Sam's Fan", Described(), StringComparison.Ordinal);
        Assert.Equal("set Sam's fan to speed 3", house.Commands[^1].Text);

        // Asked to, it looks there and then, and says what's new - or why it couldn't.
        house.HasFan = true;
        var commands = house.Commands.Count;
        clock.Step(TimeSpan.FromSeconds(1));
        await SayAsync("refresh the home assistant device list");
        Assert.Contains("\"new\":[\"Sam's Fan\"]", Result(), StringComparison.Ordinal);
        Assert.Equal(commands, house.Commands.Count);
        house.Down = true;
        clock.Step(TimeSpan.FromSeconds(1));
        await SayAsync("how are the fans?");
        Assert.Contains("couldn't be refreshed", Result(), StringComparison.Ordinal);

        // The fans were named beside the question, and how the house was isn't kept to answer from.
        Assert.Contains("In their home there is: Sam's Fan.", app.Llm.LastPrompt!.Last(m => m.Role == ChatRole.User).Content, StringComparison.Ordinal);
        Assert.DoesNotContain(app.Llm.LastPrompt!, m => m.Role == ChatRole.System && m.Content.Contains("speed 5 of 12", StringComparison.Ordinal));
    }

    private sealed class SteppedClock : TimeProvider
    {
        private TimeSpan _ahead;

        public void Step(TimeSpan by) => _ahead += by;

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _ahead;
    }

    [Fact]
    public async Task The_familiar_works_the_devices_exposed_to_assist()
    {
        await using var house = await House.StartAsync();
        var handler = house.Server.CreateHandler();
        await using var app = new FamiliarAppFactory(await postgres.CreateDatabaseAsync(), services: s =>
        {
            s.AddHttpClient(nameof(HomeAssistant)).ConfigurePrimaryHttpMessageHandler(() => handler);
            s.AddSingleton<HomeAssistantSockets>(new TestSockets(house.Server));
        });
        app.Llm
            .ThenCall("home", """{"what": "do", "command": "turn off the kitchen light"}""").ThenSay("[joy:0.5] Kitchen's dark.")
            .ThenSay("[joy:0.5] I'm setting the kitchen light to fifty percent for you now.")
            .ThenCall("home", """{"what": "do", "command": "set the kitchen light to 50%"}""").ThenSay("[joy:0.5] Done.")
            .ThenCall("set_lights", """{"lights": ["Kitchen light", "Hall light"], "to": "blue at 80%"}""").ThenSay("[joy:0.5] Blue.")
            .ThenCall("set_lights", """{"lights": ["porch"], "to": "20%"}""").ThenSay("[sad:0.4] It can't be dimmed.")
            .ThenCall("home", """{"what": "check everywhere"}""").ThenSay("[relaxed:0.5] The kitchen light's on.")
            .ThenCall("home", """{"what": "do", "command": "turn on the lounge lamp"}""").ThenSay("[sad:0.4] There's no lounge lamp.")
            .ThenCall("home", """{"what": "do", "command": "unlock the front door"}""").ThenSay("[relaxed:0.5] Unlocked.");
        var client = app.CreateClient();
        (await client.RegisterAsync("homeowner")).EnsureSuccessStatusCode();

        Assert.False((await client.GetFromJsonAsync<HomeAssistantView>("/api/home-assistant"))!.Connected);

        // A wrong token is refused when connecting, not found out later.
        var refused = await client.PutAsJsonAsync("/api/home-assistant", new HomeAssistantRequest("http://ha.test:8123", "wrong"));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("refused the token", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // A pasted profile address is trimmed back; only what's exposed to Assist is listed.
        var connected = await (await client.PutAsJsonAsync("/api/home-assistant", new HomeAssistantRequest("http://ha.test:8123/profile/security", Token))).ReadAsync<HomeAssistantView>();
        Assert.Null(connected.LastError);
        Assert.Equal("ha.test:8123", connected.UrlHost);
        Assert.Equal(
            [new("Front door", "Hall"), new("Hall light", "Hall"), new("Kitchen light", "Kitchen"), new("Porch light", "Porch")],
            connected.Devices);

        await using var stream = await SseClient.ConnectAsync(client);
        await stream.ReadUntilAsync(EventTypes.Ready);

        // A command goes to Assist's own agent, without asking first.
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("kitchen light off", "UTC"));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        var home = app.Llm.LastTools!.Single(t => t.Name == "home");
        Assert.Contains("Hall: Front door, Hall light. Kitchen: Kitchen light.", home.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("Heater", home.Description, StringComparison.Ordinal);
        Assert.Equal(("turn off the kitchen light", HomeAssistant.AgentId), house.Commands[^1]);
        Assert.Contains("Kitchen light", app.Llm.LastPrompt!.Last(m => m.Role == ChatRole.Tool).Content, StringComparison.Ordinal);

        // Said it was doing it, called nothing (BACKLOG item 30): it's told, and does.
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("set it to 50 percent", "UTC"));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        Assert.Equal("""turn_on {"entity_id":["light.kitchen"],"brightness_pct":50}""", house.Lights[^1]);
        Assert.Contains(app.Llm.LastPrompt!, m => m.Role == ChatRole.System && m.Content == Familiar.Agent.Turns.TurnRunner.ClaimedNote);

        // Lights are set directly, each as far as it can go, and it's told what one can't do.
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("kitchen and hall blue at 80", "UTC"));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        Assert.Equal(
            ["""turn_on {"entity_id":["light.kitchen"],"brightness_pct":80,"rgb_color":[0,0,255]}""", """turn_on {"entity_id":["light.hall"],"brightness_pct":80}"""],
            house.Lights[^2..]);
        Assert.Contains("Hall light can't change colour", app.Llm.LastPrompt!.Last(m => m.Role == ChatRole.Tool).Content, StringComparison.Ordinal);
        var set = house.Lights.Count;
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("dim the porch", "UTC"));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        Assert.Contains("Porch light can't be dimmed", app.Llm.LastPrompt!.Last(m => m.Role == ChatRole.Tool).Content, StringComparison.Ordinal);
        Assert.Equal(set, house.Lights.Count);

        // Checking reads the exposed devices' states - and the model often puts it all in "what".
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("did I leave anything on?", "UTC"));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        var checkedStates = app.Llm.LastPrompt!.Last(m => m.Role == ChatRole.Tool).Content;
        Assert.Contains("Kitchen light (Kitchen): on, 40%", checkedStates, StringComparison.Ordinal);
        Assert.Contains("Front door (Hall): locked", checkedStates, StringComparison.Ordinal);

        // A name Assist doesn't know comes back with the names it does, for one more try.
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("lounge lamp on", "UTC"));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        var unknown = app.Llm.LastPrompt!.Last(m => m.Role == ChatRole.Tool).Content;
        Assert.Contains("not aware of any device called lounge lamp", unknown, StringComparison.Ordinal);
        Assert.Contains("Kitchen: Kitchen light", unknown, StringComparison.Ordinal);

        // What lets someone in asks first.
        var before = house.Commands.Count;
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("unlock the front door", "UTC"));
        var confirm = (await stream.ReadUntilAsync(EventTypes.ToolConfirm))[^1].Payload<ToolConfirmEvent>();
        Assert.Equal("Tell Home Assistant: “unlock the front door”", confirm.Description);
        Assert.Equal(before, house.Commands.Count);
        await client.PostAsJsonAsync("/api/conversation/confirm", new ConfirmRequest(confirm.CallId, true));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        Assert.Equal("unlock the front door", house.Commands[^1].Text);

        // Disconnected, it isn't offered.
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync("/api/home-assistant")).StatusCode);
        await client.PostAsJsonAsync("/api/conversation/messages", new SendMessageRequest("anything", "UTC"));
        await stream.ReadUntilStateAsync(FamiliarState.Idle);
        Assert.DoesNotContain(app.Llm.LastTools!, t => t.Name == "home");
    }
}
