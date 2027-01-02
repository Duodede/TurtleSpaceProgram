namespace TSP.Audio;

/// <summary>
///     The single digital format the whole audio engine runs at. Clips are resampled to it at load time, the
///     mixer renders blocks of it, and the output backend streams it without conversion (OpenAL
///     <c>AL_FORMAT_STEREO_FLOAT32</c>).
/// </summary>
public static class AudioFormat
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BlockFrames = 512;
    public const int MaxVoices = 64;
    public const int MaxControls = 256;

    /// <summary>Voices 0..1 are reserved for music crossfades; 2..3 for dialogue; 4..63 are shared SFX / ambience.</summary>
    public const int MusicVoiceCount = 2;

    public const int DialogueVoiceCount = 2;

    public const int SharedVoiceStart = MusicVoiceCount + DialogueVoiceCount;
    public const int MaxAmbienceBeds = 8;
    public const int MaxPlaylists = 32;
    public const int MaxQueuedDialogue = 8;

    public static float BlockSeconds => BlockFrames / (float)SampleRate;
}

/// <summary>The four layers of the audio system. Each one is a mix bus and a voice group with its own rules.</summary>
public enum AudioBus
{
    Music = 0,
    Sfx = 1,
    Ambience = 2,
    Voice = 3,
}

/// <summary>Where a cue's audio comes from: a file (when present), a procedural recipe, or either.</summary>
public enum CueSourceMode
{
    /// <summary>File first; when no file is loaded for the cue and a recipe is set, use the recipe.</summary>
    Auto = 0,
    File = 1,

    /// <summary>Always the procedural recipe; any files are ignored.</summary>
    Synth = 2,
}

/// <summary>Built-in procedural recipes (see Synth/).</summary>
public enum SynthRecipe
{
    None = 0,

    /// <summary>Rocket engine noise: rumble + roar + pressure-dependent crackle. Live-synthesized per block.</summary>
    EngineRocket = 1,

    /// <summary>Coloured noise through a configurable low/band/high-pass filter. Used for wind / reentry beds.</summary>
    FilteredNoise = 2,

    /// <summary>One-shot ignition explosion: pitch-swept thump + blast + crackle (~1.4 s).</summary>
    IgnitionBoom = 3,

    /// <summary>Reactor loop: rhythmic hollow air-column pulses ("flicking a plastic tube").</summary>
    ReactorPulse = 4,

    /// <summary>One-shot UI button press: a quiet, dry tactile click (~90 ms).</summary>
    UiClick = 5,

    /// <summary>One-shot staging: a small explosive-bolt pop (detonator crack + pressure thump + brief blast ~0.36 s).</summary>
    StageBolt = 6,

    /// <summary>One-shot VAB part pick-up: a light hollow metal/plastic pop (~90 ms).</summary>
    PartPick = 7,

    /// <summary>One-shot VAB part attach: a firm latching clunk with a second seating click (~170 ms).</summary>
    PartSnap = 8,

    /// <summary>One-shot VAB cancel / discard: a soft dull tok (~110 ms).</summary>
    PartCancel = 9,
}

/// <summary>Noise colour for the procedural generators.</summary>
public enum NoiseColour
{
    White = 0,
    Pink = 1,
    Brown = 2,
}

/// <summary>Filter shape for <see cref="SynthRecipe.FilteredNoise" />.</summary>
public enum SynthFilterType
{
    LowPass = 0,
    BandPass = 1,
    HighPass = 2,
}
