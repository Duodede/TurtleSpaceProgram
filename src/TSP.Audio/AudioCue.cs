namespace TSP.Audio;

/// <summary>
///     A sound definition: which bus it plays on, where its audio comes from (file variants or a procedural
///     recipe), and the tuning knobs shared by every trigger of this cue.
/// </summary>
public sealed class AudioCue
{
    public string Id = "";
    public int Index;
    public AudioBus Bus = AudioBus.Sfx;

    // --- source ---
    public CueSourceMode Source = CueSourceMode.Auto;
    public SynthRecipe Synth = SynthRecipe.None;

    /// <summary>True: bake the recipe into a seamless looping PcmClip at load instead of running it live.</summary>
    public bool SynthBaked;

    public float SynthSeconds = 4f;
    public float SynthPitch = 1f;
    public NoiseColour SynthNoise = NoiseColour.Pink;
    public SynthFilterType SynthFilter = SynthFilterType.LowPass;
    public float SynthCutoff = 600f;
    public float SynthQ = 0.707f;

    /// <summary>Decoded files for this cue. The audio thread picks one per trigger (deterministic PRNG).</summary>
    public PcmClip[] Variants = [];

    // --- playback ---
    /// <summary>Linear gain (converted from the cfg <c>volume</c> in dB).</summary>
    public float Gain = 1f;

    public float PitchJitter;
    public float MinInterval;
    public int MaxInstances = 16;
    public int Priority = 5;
    public bool Loop;
    public float RandomStart;
    public bool Spatial;
    public float MinDistance = 5f;
    public float MaxDistance = 500f;
    public float Rolloff = 1f;

    /// <summary>Fade-in / fade-out (seconds) for loops and stopping voices.</summary>
    public float FadeIn = 0.04f;

    public float FadeOut = 0.2f;

    // --- dialogue ---
    public string Speaker = "";
    public string Text = "";

    /// <summary>True when this cue can produce audio right now (a file variant or a usable recipe).</summary>
    public bool CanPlay => Variants.Length > 0 || (Source != CueSourceMode.File && Synth != SynthRecipe.None);
}

/// <summary>A BGM playlist: sequential tracks with crossfades. Track ids are cue ids on the Music bus.</summary>
public sealed class Playlist
{
    public string Id = "";
    public string[] Tracks = [];
    public bool Loop = true;
    public float Crossfade = 2.5f;

    /// <summary>
    ///     True: Tracks are intensity tiers ordered calm → intense. The mixer crossfades between tiers
    ///     according to SetMusicIntensity (0..1) instead of playing the list sequentially.
    /// </summary>
    public bool Adaptive;

    /// <summary>Rising intensity boundaries between tiers (length = Tracks.Length - 1); empty = evenly spaced.</summary>
    public float[] Thresholds = [];
}

/// <summary>An ambience bed: a named loop whose gain follows a game-state weight.</summary>
public sealed class AmbienceBed
{
    public string Id = "";
    public string Cue = "";
}

/// <summary>User-facing volume settings (0..1 each). Applied to the engine immediately; persisted by the Viewer.</summary>
public sealed class AudioSettings
{
    public float Master = 0.8f;
    public float Music = 0.6f;
    public float Sfx = 0.8f;

    /// <summary>Ambience beds are kept at 10% by default (user: 0.3 → 0.25 → 0.1 = 10%). Wind lives on Sfx and stays louder.</summary>
    public float Ambience = 0.1f;

    public float Voice = 0.9f;
    public bool Muted;

    public AudioSettings Clone() => (AudioSettings)MemberwiseClone();
}
