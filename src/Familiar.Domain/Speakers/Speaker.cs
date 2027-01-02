namespace Familiar.Domain.Speakers;

/// <summary>
/// A speaker in a room (docs/SPEAKERS.md): a signed-in device of the home's account, where it is, and
/// how it's set. What it's set to is decided here; the speaker keeps a copy and says how far it's got.
/// </summary>
public sealed class Speaker
{
    public const int MaxName = 40;

    /// <summary>Home Assistant doesn't limit an area's name; nobody's is longer than this.</summary>
    public const int MaxRoom = 60;

    public const int MaxPerAccount = 20;

    /// <summary>It listens for all of them at once, on a small processor.</summary>
    public const int MaxWakeWords = 4;

    /// <summary>An ALSA device name ("plughw:CARD=Headset,DEV=0").</summary>
    public const int MaxDevice = 200;

    /// <summary>The Pi's own choice of microphone or loudspeaker.</summary>
    public const string DefaultDevice = "default";

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid AccountId { get; init; }

    /// <summary>Its sign-in; null once that's gone, until it's given a new one.</summary>
    public Guid? DeviceId { get; set; }

    public required string Name { get; set; }

    /// <summary>The room it's in, by Home Assistant's name for it if it has one; null until someone says.</summary>
    public string? Room { get; set; }

    /// <summary>What it listens for: built-in ones by name, uploaded ones by <see cref="WakeWord.Key"/>.</summary>
    public List<string> WakeWords { get; set; } = [];

    /// <summary>0-100.</summary>
    public int Volume { get; set; } = 100;

    /// <summary>The little tones: I'm listening, I didn't catch that.</summary>
    public bool Sounds { get; set; } = true;

    /// <summary>Listens for the answer when it asks something.</summary>
    public bool FollowUp { get; set; } = true;

    public string Microphone { get; set; } = DefaultDevice;

    public string Loudspeaker { get; set; } = DefaultDevice;

    /// <summary>Goes up with each change to how it's set.</summary>
    public int Revision { get; set; } = 1;

    public DateTimeOffset CreatedAt { get; init; }

    // What it says of itself.

    /// <summary>The <see cref="Revision"/> it's working to.</summary>
    public int AppliedRevision { get; set; }

    public string? Version { get; set; }

    /// <summary>The microphones and loudspeakers it has, as JSON (the server's SoundDevices).</summary>
    public string DevicesJson { get; set; } = "{}";

    /// <summary>What's wrong, if it couldn't do something it was set to.</summary>
    public string? Problem { get; set; }

    public DateTimeOffset? ReportedAt { get; set; }
}

/// <summary>A wake word someone uploaded for an account's speakers: a microWakeWord model.</summary>
public sealed class WakeWord
{
    public const int MaxPhrase = 40;

    /// <summary>They're 50-80 KB.</summary>
    public const int MaxModelBytes = 300 * 1024;

    public const int MaxPerAccount = 20;

    /// <summary>What an uploaded one's <see cref="Key"/> starts with, so none can pass for a built-in one.</summary>
    public const string KeyPrefix = "custom-";

    public Guid Id { get; init; } = Guid.CreateVersion7();

    public Guid AccountId { get; init; }

    public required string Phrase { get; init; }

    public required byte[] Model { get; init; }

    /// <summary>Of <see cref="Model"/>, in lower-case hex: a speaker checks what it downloaded.</summary>
    public required string Sha256 { get; init; }

    /// <summary>How sure it has to be, 0-1.</summary>
    public double Cutoff { get; init; }

    /// <summary>Over how many of the model's answers it has to be that sure.</summary>
    public int Window { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public string Key => KeyPrefix + Id.ToString("N");
}
