using System.Text.Json.Nodes;
using Familiar.Agent.Prompting;
using Familiar.Agent.Tools;
using Familiar.Domain.Tools;
using Familiar.Server.Tests.Infrastructure;
using Familiar.Server.Tools;
using Microsoft.Extensions.Logging.Abstractions;

namespace Familiar.Server.Tests;

/// <summary>Which tools a turn is offered when they don't all fit (BACKLOG item 42).</summary>
public sealed class ToolChoiceTests
{
    private static readonly string[] BuiltIn = ["set_timer", "shopping_list", "send_text", "call", "get_weather", "look_up", "calculate", "list_events"];

    private static ToolDefinition Tool(string name) => new(name, $"{name.Replace('_', ' ')}. " + new string('.', 180), [], ToolRisk.Read);

    private static readonly IReadOnlyList<ToolDefinition> Everything =
        [.. BuiltIn.Select(Tool), Tool("home"), Tool("github_search_issues")];

    private static ToolChoice Chooser() => new(BuiltIn.Select(n => (ITool)new Stub(Tool(n))), new FakeEmbedder(), NullLogger<ToolChoice>.Instance);

    /// <summary>The core (set_timer, shopping_list, home) and room for about one group of two more.</summary>
    private static readonly int Budget = (Everything.Take(2).Sum(PromptBudget.SizeOf) * 2) + PromptBudget.SizeOf(Tool("home")) + 10;

    private static async Task<List<string>> Offered(ToolChoice chooser, string? asked, Guid? account = null) =>
        [.. (await chooser.ChooseAsync(account ?? Guid.NewGuid(), asked, Everything, Budget, default)).Select(t => t.Name)];

    [Fact]
    public async Task When_they_all_fit_they_are_all_offered_in_their_order()
    {
        var all = await Chooser().ChooseAsync(Guid.NewGuid(), "hello", Everything, int.MaxValue, default);
        Assert.Equal(Everything, all);
    }

    [Fact]
    public void Each_tool_has_its_group()
    {
        var chooser = Chooser();
        Assert.Equal(
            [ToolChoice.Core, ToolChoice.Core, ToolChoice.Phone, ToolChoice.LookUps, ToolChoice.Reckoning, ToolChoice.Calendar, ToolChoice.Core, ToolChoice.Mcp],
            new[] { "set_timer", "shopping_list", "send_text", "get_weather", "calculate", "list_events", "home", "github_search_issues" }.Select(chooser.GroupFor));
    }

    [Theory]
    [InlineData("text Jo that I'm running late", "send_text")]
    [InlineData("is it going to rain tomorrow?", "get_weather")]
    [InlineData("15% of 80 please", "calculate")]
    [InlineData("what's on my calendar Saturday", "list_events")]
    public async Task The_core_and_the_group_that_fits_what_was_asked(string asked, string expected)
    {
        var offered = await Offered(Chooser(), asked);
        Assert.Contains(expected, offered);
        Assert.Contains("set_timer", offered);
        Assert.Contains("home", offered);
        Assert.True(offered.Count < Everything.Count);
    }

    [Fact]
    public async Task The_best_fit_too_big_whole_still_gives_its_best_tools()
    {
        // Room after the core for one tool: the look-ups fit best, and the weather is the one of them asked about.
        var core = Everything.Where(t => t.Name is "set_timer" or "shopping_list" or "home").Sum(PromptBudget.SizeOf);
        var offered = (await Chooser().ChooseAsync(Guid.NewGuid(), "the weather tomorrow please", Everything, core + PromptBudget.SizeOf(Tool("get_weather")) + 20, default))
            .Select(t => t.Name).ToList();

        Assert.Equal(["set_timer", "shopping_list", "get_weather", "home"], offered);
    }

    [Fact]
    public async Task Small_talk_keeps_last_turns_tools()
    {
        var chooser = Chooser();
        var account = Guid.NewGuid();
        var weather = await Offered(chooser, "is it going to rain tomorrow?", account);
        Assert.Equal(weather, await Offered(chooser, "thanks!", account));
        Assert.Equal(weather, await Offered(chooser, null, account));
    }

    private sealed class Stub(ToolDefinition definition) : ITool
    {
        public ToolDefinition Definition => definition;

        public Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct) =>
            Task.FromResult(ToolResult.Success([], "ok"));
    }
}
