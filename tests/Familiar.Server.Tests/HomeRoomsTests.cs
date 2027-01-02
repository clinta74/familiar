using Familiar.Server.Home;

namespace Familiar.Server.Tests;

/// <summary>What "the lights" means, said to a speaker in a room (docs/SPEAKERS.md, 6).</summary>
public sealed class HomeRoomsTests
{
    private static readonly HomeDevice[] House =
    [
        new("light.h1", "Hydra Lamp One", "Living Room"), new("light.h2", "Hydra Lamp Two", "Living Room"), new("light.over", "Overhead Lights", "Living Room"),
        new("fan.tower", "Tower Fan", "Living Room"), new("light.tower", "Tower Fan Light", "Living Room"), new("media_player.tv", "TV", "Living Room"),
        new("light.kitchen", "Kitchen light", "Kitchen"), new("light.kover", "Overhead Lights", "Kitchen"), new("cover.k", "Blind", "Kitchen"),
        new("light.bed", "Bedside Lamp", "Master Bedroom"), new("fan.sam", "Sam's Fan", "Master Bedroom"), new("fan.desk", "Desk Fan", "Office"), new("fan.box", "Box Fan", "Office"),
        new("sensor.t", "Tower Fan Temperature", "Living Room"), new("switch.plug", "Kettle", "Kitchen"),
    ];

    [Theory]
    // The room's.
    [InlineData("turn on the lights", "turn on the lights in the Living Room")]
    [InlineData("Turn the lights off.", "turn off the lights in the Living Room")]
    [InlineData("switch off the light", "turn off the lights in the Living Room")]
    [InlineData("turn on lights", "turn on the lights in the Living Room")]
    [InlineData("set the lights to 50%", "set the lights in the Living Room to 50%")]
    [InlineData("turn the light blue", "turn the lights in the Living Room blue")]
    [InlineData("turn the lights light blue", "turn the lights in the Living Room light blue")]
    [InlineData("set the fan to speed 3", "set Tower Fan to speed 3")]
    [InlineData("turn off the TV", "turn off TV")]
    // The room in it already, as the model may have put it.
    [InlineData("turn on the living room lights", "turn on the lights in the Living Room")]
    [InlineData("turn off the lights in the living room", "turn off the lights in the Living Room")]
    [InlineData("turn on the living room fan", "turn on Tower Fan")]
    [InlineData("turn off all the lights in here", "turn off the lights in the Living Room")]
    // One of the room's, and the same name is in another.
    [InlineData("turn on the overhead lights", "turn on Overhead Lights in the Living Room")]
    // As said: a name, another room, a thing that isn't one of these.
    [InlineData("turn on the hydra lamp one", "turn on the hydra lamp one")]
    [InlineData("turn on the tower fan light", "turn on the tower fan light")]
    [InlineData("turn on the bedside lamp", "turn on the bedside lamp")]
    [InlineData("turn on Sam’s fan", "turn on Sam’s fan")]
    [InlineData("turn off the kitchen light", "turn off the kitchen light")]
    [InlineData("turn off the lights in the kitchen", "turn off the lights in the kitchen")]
    [InlineData("turn on the lights in the garage", "turn on the lights in the garage")]
    [InlineData("turn on the garage lights", "turn on the garage lights")]
    [InlineData("close the blinds", "close the blinds")]
    [InlineData("set the temperature to 21", "set the temperature to 21")]
    [InlineData("turn off the kettle", "turn off the kettle")]
    [InlineData("turn it off", "turn it off")]
    public void The_rooms_own_are_meant_unless_something_says_otherwise(string command, string expected) =>
        Assert.Equal(expected, string.Join(" | ", HomeRooms.Here(command, command, "living room", House).Commands));

    [Theory]
    // The user's words decide, not the model's.
    [InlineData("turn off all the lights", "turn off the lights", "turn off the lights in the Living Room")]
    [InlineData("turn off the lights", "turn off all the lights please", "turn off all the lights")]
    [InlineData("turn off the lights", "lights off everywhere", "turn off all the lights")]
    [InlineData("turn off all the lights", "turn off all the lights", "turn off all the lights")]
    [InlineData("turn off all the lights", "yes, do that", "turn off all the lights")]
    [InlineData("turn off all the lights", "turn off all the lights in here", "turn off the lights in the Living Room")]
    [InlineData("turn on the Overhead Lights and the Kitchen Light", "turn on the lights", "turn on the lights in the Living Room")]
    [InlineData("turn on the Tower Fan and Sam's Fan", "turn on the fan", "turn on Tower Fan")]
    [InlineData("set Sam's Fan to speed 3", "set the fan to speed 3", "set Tower Fan to speed 3")]
    [InlineData("turn on the kitchen light", "no, the one in the kitchen", "turn on the kitchen light")]
    [InlineData("turn on the fan", "turn on the lights and the fan", "turn on Tower Fan")]
    [InlineData("turn on the lights", "turn on the lights and the fan", "turn on the lights in the Living Room")]
    [InlineData("set the overhead lights to 30%", "dim the lights to 30%", "set the lights in the Living Room to 30%")]
    public void The_whole_house_is_only_meant_when_its_said(string command, string asked, string expected) =>
        Assert.Equal(expected, string.Join(" | ", HomeRooms.Here(command, asked, "Living Room", House).Commands));

    [Fact]
    public void With_none_here_or_several_it_asks_which()
    {
        var none = HomeRooms.Here("turn on the fan", "turn on the fan", "Kitchen", House);
        Assert.Empty(none.Commands);
        Assert.Contains("no fan in the Kitchen", none.Problem, StringComparison.Ordinal);
        Assert.Contains("Sam's Fan (Master Bedroom)", none.Problem, StringComparison.Ordinal);

        var several = HomeRooms.Here("turn on the fan", "turn on the fan", "Office", House);
        Assert.Empty(several.Commands);
        Assert.Contains("Desk Fan, Box Fan", several.Problem, StringComparison.Ordinal);
        Assert.Equal(["turn on Desk Fan", "turn on Box Fan"], HomeRooms.Here("turn on the fans", "turn on the fans", "Office", House).Commands);
    }

    [Theory]
    [InlineData("turn on the lights", "Living Room", "They mean the lights there in the Living Room: Hydra Lamp One, Hydra Lamp Two, Overhead Lights, Tower Fan Light. Use home or set_lights to work them.")]
    [InlineData("set the fan to speed 3", "Living Room", "They mean the fan there in the Living Room: Tower Fan. Use home to work it.")]
    [InlineData("turn on the fan", "Kitchen", "There's no fan in the Kitchen, where they are. There is: Tower Fan (Living Room), Sam's Fan (Master Bedroom), Desk Fan (Office), Box Fan (Office). Tell them, and ask which they mean.")]
    [InlineData("turn on the bedside lamp", "Kitchen", null)]
    [InlineData("turn off all the lights", "Kitchen", null)]
    [InlineData("tell me a joke", "Kitchen", null)]
    [InlineData("turn on the lights", null, null)]
    public void The_model_is_told_what_the_room_has(string said, string? room, string? expected) => Assert.Equal(expected, HomeRooms.Note(said, room, House));

    /// <summary>A phone or a browser, or a speaker in a room Home Assistant has nothing in.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Attic")]
    public void Anywhere_else_its_left_as_it_is(string? room)
    {
        Assert.Equal(["turn on the lights"], HomeRooms.Here("turn on the lights", "turn on the lights", room, House).Commands);
        Assert.Null(HomeRooms.Lights(["lights"], "make the lights blue", room, House));
    }

    [Theory]
    [InlineData("the lights", "make the lights blue", "light.h1 light.h2 light.over light.tower")]
    [InlineData("Living Room", "make the lights blue", "light.h1 light.h2 light.over light.tower")]
    [InlineData("all the lights", "make the lights blue", "light.h1 light.h2 light.over light.tower")]
    [InlineData("lights", "make all the lights blue", "light.h1 light.h2 light.over light.tower light.kitchen light.kover light.bed")]
    [InlineData("Overhead Lights", "make the overhead lights blue", "light.over")]
    [InlineData("Overhead Lights, Kitchen light, Bedside Lamp", "make the lights blue", "light.h1 light.h2 light.over light.tower")] // As a model answers it.
    [InlineData("Kitchen", "make the kitchen lights blue", "light.kitchen light.kover")]
    [InlineData("hydra lamps", "make the hydra lamps blue", "light.h1 light.h2")]
    [InlineData("Bedside Lamp", "make the bedside lamp blue", "light.bed")]
    [InlineData("the lights", "blue please", "light.h1 light.h2 light.over light.tower")]
    [InlineData("disco ball", "make the disco ball blue", null)]
    public void A_colour_is_for_the_rooms_lights_too(string said, string asked, string? expected) =>
        Assert.Equal(expected, HomeRooms.Lights(said.Split(", "), asked, "Living Room", House) is { } lights ? string.Join(' ', lights.Select(l => l.Id)) : null);
}
