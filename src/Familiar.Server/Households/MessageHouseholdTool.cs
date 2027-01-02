using System.Text.Json.Nodes;
using Familiar.Agent.Tools;
using Familiar.Domain.Households;
using Familiar.Domain.Tools;

namespace Familiar.Server.Households;

/// <summary>
/// message_household: "tell Sam dinner's ready". Offered to someone with others in their household,
/// who it names, so the model knows Sam is someone it can reach without the phone's contacts.
/// </summary>
public sealed class MessageHouseholdTool(HouseholdStore store, IReadOnlyList<string> others) : ITool
{
    public const string Name = "message_household";

    public ToolDefinition Definition { get; } = new(
        Name,
        $"Passes a message to someone the user lives with: {string.Join(", ", others)}. Their own familiar says it to them, or their phone " +
        "shows it. Use it for \"tell Sam…\", \"let Sam know…\", \"ask Sam…\" about anyone named here, and nobody else. Texting is something " +
        "else: if they say to text someone and you have a tool for texts, use that. It goes at once; to have them told at a time, use create_reminder. You won't hear whether they've got it, or their answer: that comes as a message from them.",
        ToolSchema.Object(
            ["to", "message"],
            ("to", ToolSchema.Enum(
                others.Count > 1
                    ? $"Who it's for. \"The family\", \"the household\" and \"everybody\" are \"{HouseholdStore.Everyone}\". Call once for each if it's for some of them."
                    : "Who it's for.",
                 others.Count > 1 ? [.. others, HouseholdStore.Everyone] : [.. others])),
            ("message", ToolSchema.String("What to tell them, as the user would say it to them: \"dinner's ready\", \"can you pick up milk?\""))),
        ToolRisk.WriteOwn);

    /// <summary>The tool for an account with others in its household; none otherwise.</summary>
    public static async Task<IReadOnlyList<ITool>> ForAsync(HouseholdStore store, Guid accountId, CancellationToken ct) =>
        await store.OthersAsync(accountId, ct) is { Count: > 0 } others ? [new MessageHouseholdTool(store, others)] : [];

    public string Describe(JsonObject arguments) => $"Tell {ToolArgs.String(arguments, "to")}: “{ToolArgs.String(arguments, "message")}”";

    public async Task<ToolResult> InvokeAsync(ToolContext context, JsonObject arguments, CancellationToken ct)
    {
        var to = ToolArgs.String(arguments, "to")?.Trim();
        var message = string.Join(' ', (ToolArgs.String(arguments, "message") ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrEmpty(to) || message.Length == 0)
        {
            return ToolResult.Failure("Say who it's for and what to tell them.");
        }

        if (message.Length > HouseholdMessage.MaxText)
        {
            return ToolResult.Failure($"That's too long for a message (over {HouseholdMessage.MaxText} characters). Make it shorter.");
        }

        try
        {
            var sent = await store.SendAsync(context.AccountId, HouseholdStore.Meant(to, context.Asked), message, ct);
            return ToolResult.Success(
                new JsonObject { ["ok"] = true, ["sent_to"] = new JsonArray([.. sent.Select(n => (JsonNode)JsonValue.Create(n))]), ["message"] = message },
                $"Told {string.Join(", ", sent)}: “{message}”");
        }
        catch (HouseholdException exception)
        {
            return ToolResult.Failure(exception.Message, "Not sent");
        }
    }
}
