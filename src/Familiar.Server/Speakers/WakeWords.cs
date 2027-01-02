using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Familiar.Domain.Speakers;

namespace Familiar.Server.Speakers;

/// <summary>The wake words every speaker's program comes with, and what's checked of an uploaded one.</summary>
public static partial class WakeWords
{
    /// <summary>By name, with the phrase: microWakeWord's own, and ours in speaker/familiar_speaker/wake_words.</summary>
    public static readonly IReadOnlyDictionary<string, string> BuiltIn = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hey_jarvis"] = "Hey Jarvis",
        ["okay_computer"] = "Okay Computer",
        ["hey_familiar"] = "Hey Familiar",
        ["okay_nabu"] = "Okay Nabu",
        ["hey_mycroft"] = "Hey Mycroft",
        ["alexa"] = "Alexa",
    };

    /// <summary>
    /// A model and the .json that comes with it, checked: that it's a TensorFlow Lite file, a microWakeWord
    /// one, and that what it says of itself makes sense. Nothing else in the .json is kept.
    /// </summary>
    public static WakeWord Read(Guid accountId, string? manifest, string? model, DateTimeOffset now)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(model ?? "");
        }
        catch (FormatException)
        {
            throw new SpeakerException("The model didn't arrive whole. Try again.");
        }

        if (bytes.Length > WakeWord.MaxModelBytes)
        {
            throw new SpeakerException($"That model is too big: a wake word's is under {WakeWord.MaxModelBytes / 1024} KB.");
        }

        // A flatbuffer's file identifier is its fifth to eighth bytes.
        if (bytes.Length < 1024 || !bytes.AsSpan(4, 4).SequenceEqual("TFL3"u8))
        {
            throw new SpeakerException("That isn't a wake word model. Choose its .tflite file.");
        }

        JsonObject? about;
        try
        {
            about = JsonNode.Parse(manifest ?? "") as JsonObject;
        }
        catch (JsonException)
        {
            about = null;
        }

        if (about?["micro"] is not JsonObject micro || Text(about["type"]) != "micro")
        {
            throw new SpeakerException("That .json isn't a microWakeWord model's.");
        }

        var phrase = Text(about["wake_word"])?.Trim() ?? "";
        if (phrase.Length is 0 or > WakeWord.MaxPhrase || !Phrase().IsMatch(phrase))
        {
            throw new SpeakerException("The .json has to say the phrase (wake_word), in plain letters.");
        }

        if (Number(micro["probability_cutoff"]) is not (> 0 and < 1) || Number(micro["sliding_window_size"]) is not (>= 1 and <= 50))
        {
            throw new SpeakerException("The .json's probability_cutoff or sliding_window_size doesn't make sense.");
        }

        return new WakeWord
        {
            AccountId = accountId,
            Phrase = phrase,
            Model = bytes,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Cutoff = Number(micro["probability_cutoff"])!.Value,
            Window = (int)Number(micro["sliding_window_size"])!.Value,
            CreatedAt = now,
        };
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double? Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{M}\p{N} .'’-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Phrase();
}
