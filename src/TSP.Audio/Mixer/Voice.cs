using TSP.Audio.Synth;

namespace TSP.Audio.Mixer;

internal enum VoiceKind
{
    None = 0,
    Clip = 1,
    Synth = 2,
}

/// <summary>One mixer voice. Preallocated; the audio thread owns every field during playback.</summary>
internal sealed class Voice
{
    public bool Active;
    public bool Stopping;
    public VoiceKind Kind;
    public bool IsMusic;
    public bool IsDialogue;
    public bool IsBed;
    public int BedIndex = -1;
    public int CueIndex = -1;
    public int ControlId = -1;

    public PcmClip? Clip;
    public double PlayPos;
    public bool Loop;
    public float Pitch = 1f;

    public float GainL, GainR;
    public float BaseGain = 1f;
    public float Pan;

    /// <summary>
    ///     True for one-shots on their first rendered block: snap the smoothed L/R gains straight to target instead
    ///     of the 20 ms one-pole ramp from zero (which would swallow the first few ms of a short click). Start
    ///     de-clicking is still handled by <see cref="FadeInScale" />.
    /// </summary>
    public bool GainSnap;
    public bool Spatial;
    public float RelX, RelY, RelZ;
    public float MinDistance = 5f;
    public float MaxDistance = 500f;
    public float Rolloff = 1f;

    public float FadeInScale = 1f;
    public float FadeInStep = 1f;
    public float FadeOutScale = 1f;
    public float FadeOutStep;

    public int Priority;
    public long StartFrame;

    /// <summary>Clip: stereo pass-through (Music/Voice/Ambience buses); false: mono-sum + pan.</summary>
    public bool UseStereo;

    public SynthState? Synth;
    public float SynthThrottle = 1f;
    public float SynthPressure = 1f;

    public void ResetForStart()
    {
        Active = true;
        Stopping = false;
        Kind = VoiceKind.None;
        IsMusic = false;
        IsDialogue = false;
        IsBed = false;
        BedIndex = -1;
        ControlId = -1;
        Clip = null;
        PlayPos = 0;
        Loop = false;
        Pitch = 1f;
        GainL = 0f;
        GainR = 0f;
        GainSnap = false;
        BaseGain = 1f;
        Pan = 0f;
        Spatial = false;
        RelX = RelY = RelZ = 0f;
        FadeInScale = 1f;
        FadeInStep = 1f;
        FadeOutScale = 1f;
        FadeOutStep = 0f;
        UseStereo = false;
        Synth = null;
        SynthThrottle = 1f;
        SynthPressure = 1f;
        FadeInSteps(64); // ~1.3 ms anti-click ramp unless overridden
    }

    public void FadeInSteps(int frames)
    {
        if (frames <= 0)
        {
            FadeInScale = 1f;
            FadeInStep = 1f;
        }
        else
        {
            FadeInScale = 0f;
            FadeInStep = 1f / frames;
        }
    }

    public void StartFadeOut(int frames)
    {
        Stopping = true;
        if (frames <= 0)
        {
            FadeOutScale = 0f;
            FadeOutStep = 1f;
        }
        else
        {
            FadeOutStep = 1f / frames;
        }
    }
}

/// <summary>Per-loop parameter block addressed by a main-thread control id (see AudioEngine.AcquireControl).</summary>
internal sealed class ControlSlot
{
    public bool InUse;
    public float Gain = 1f;
    public float Pitch = 1f;
    public float Throttle;
    public float Pressure = 1f;
    public float RelX, RelY, RelZ;
}

internal struct AudioCommand
{
    public int Type;
    public int A;
    public int B;
    public float F1, F2, F3, F4, F5;
}

internal static class CmdType
{
    public const int PlayOneShot = 1;
    public const int StartLoop = 2;
    public const int StopLoop = 3;
    public const int MusicSetPlaylist = 4;
    public const int MusicStop = 5;
    public const int DialoguePlay = 6;
    public const int MusicSetPlaylistAfterTrack = 7;

    /// <summary>Fade out and release every active voice (music, loops, beds, one-shots) and clear music/dialogue state.</summary>
    public const int StopAll = 8;
}
