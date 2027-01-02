using TSP.Audio.Mixer;
using TSP.Audio.Output;

namespace TSP.Audio;

public readonly record struct AudioStats(int ActiveVoices, float Peak, int DroppedCommands);

/// <summary>
///     Public façade of the audio engine. Everything here is called from the main (game) thread; it only
///     enqueues commands and writes volatile parameter fields — the mixer thread owns all voice state.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private readonly SoundBank _bank;
    private readonly MixerCore _mixer;
    private readonly Action<string> _log;
    private readonly AudioSettings _settings = new();
    private readonly bool[] _warnedMissing;
    private readonly Dictionary<string, int> _controlIds = new(StringComparer.Ordinal);
    private readonly bool[] _controlInUse = new bool[AudioFormat.MaxControls];
    private readonly float[] _offlineBlock = new float[AudioFormat.BlockFrames * AudioFormat.Channels];

    private IAudioOutput? _output;
    private AudioThread? _thread;
    private bool _disposed;

    /// <param name="bank">Loaded content.</param>
    /// <param name="log">Log sink (main thread and the audio thread on failure only).</param>
    /// <param name="openOutput">
    ///     True: open the OpenAL device and start the realtime audio thread (falls back to a silent paced
    ///     output when no device is available). False: offline mode — the caller drives <see cref="RenderOffline" />.
    /// </param>
    public AudioEngine(SoundBank bank, Action<string>? log = null, bool openOutput = true)
    {
        _bank = bank;
        _log = log ?? (_ => { });
        _mixer = new MixerCore(bank, _log);
        _warnedMissing = new bool[bank.Cues.Count];

        IsRealtime = openOutput;
        ApplySettings(_settings);

        if (!openOutput)
        {
            OutputDescription = "offline";
            return;
        }

        try
        {
            OpenAlOutput al = new();
            _output = al;
            OutputDescription = al.Description;
        }
        catch (Exception ex)
        {
            _log($"[audio] output device unavailable: {ex.Message}; running with null output");
            _output = new NullOutput();
            OutputDescription = "null (device unavailable)";
        }

        _thread = new AudioThread(RenderBlockInto, _output, _log);
    }

    public SoundBank Bank => _bank;

    /// <summary>User volume settings; mutate then call <see cref="ApplySettings" />.</summary>
    public AudioSettings Settings => _settings;

    public bool IsRealtime { get; }
    public string OutputDescription { get; private set; } = "offline";
    public AudioStats Stats => new(_mixer.ActiveVoices, _mixer.Peak, _mixer.DroppedCommands);

    public void ApplySettings(AudioSettings s) =>
        _mixer.ApplyVolumes(s.Master, s.Music, s.Sfx, s.Ambience, s.Voice, s.Muted);

    // ── One-shots ─────────────────────────────────────────────────────────────────────────

    public void PlayOneShot(int cueIndex, float gain = 1f, float pan = 0f, float relX = 0f, float relY = 0f,
        float relZ = 0f)
    {
        if ((uint)cueIndex >= (uint)_bank.Cues.Count)
            return;
        if (!_bank.Cues[cueIndex].CanPlay)
        {
            WarnMissing(cueIndex);
            return;
        }

        _mixer.Enqueue(CmdType.PlayOneShot, cueIndex, 0, gain, pan, relX, relY, relZ);
    }

    // ── Loops addressed by a control id ───────────────────────────────────────────────────

    /// <summary>Returns a stable control id for <paramref name="key" /> (e.g. "tulsat-1:engine0"). 0 = table full.</summary>
    public int AcquireControl(string key)
    {
        if (_controlIds.TryGetValue(key, out int existing))
            return existing;

        for (int i = 1; i < AudioFormat.MaxControls; i++)
        {
            if (_controlInUse[i])
                continue;
            _controlInUse[i] = true;
            _controlIds[key] = i;
            ControlSlot slot = _mixer.Controls[i];
            slot.InUse = true;
            Volatile.Write(ref slot.Gain, 1f);
            Volatile.Write(ref slot.Pitch, 1f);
            Volatile.Write(ref slot.Throttle, 0f);
            Volatile.Write(ref slot.Pressure, 1f);
            return i;
        }

        _log("[audio] control table full; loop not started");
        return 0;
    }

    public void StartLoop(int controlId, int cueIndex)
    {
        if (controlId <= 0 || (uint)cueIndex >= (uint)_bank.Cues.Count)
            return;
        if (!_bank.Cues[cueIndex].CanPlay)
        {
            WarnMissing(cueIndex);
            return;
        }

        _mixer.Enqueue(CmdType.StartLoop, controlId, cueIndex);
    }

    public void StopLoop(int controlId, float fade = -1f)
    {
        if (controlId <= 0)
            return;
        _mixer.Enqueue(CmdType.StopLoop, controlId, 0, fade);
    }

    public void SetControl(int controlId, float gain, float pitch, float throttle, float pressure)
    {
        if ((uint)controlId >= AudioFormat.MaxControls)
            return;
        ControlSlot c = _mixer.Controls[controlId];
        Volatile.Write(ref c.Gain, gain);
        Volatile.Write(ref c.Pitch, pitch);
        Volatile.Write(ref c.Throttle, throttle);
        Volatile.Write(ref c.Pressure, pressure);
    }

    public void SetControlPosition(int controlId, float relX, float relY, float relZ)
    {
        if ((uint)controlId >= AudioFormat.MaxControls)
            return;
        ControlSlot c = _mixer.Controls[controlId];
        Volatile.Write(ref c.RelX, relX);
        Volatile.Write(ref c.RelY, relY);
        Volatile.Write(ref c.RelZ, relZ);
    }

    // ── Listener & global state ───────────────────────────────────────────────────────────

    /// <summary>Listener right axis (unit vector, camera space basis) for panning of positioned voices.</summary>
    public void SetListenerRight(float x, float y, float z) => _mixer.SetListenerRight(x, y, z);

    public void SetUiDuck(bool on) => _mixer.SetUiDuck(on);

    /// <summary>
    ///     On=true (pause / pause menu): fade out and stop every voice (music, loops, beds, one-shots) and keep
    ///     music / loops / beds / dialogue silent until on=false. UI one-shot clicks still play while suspended.
    /// </summary>
    public void SetSuspended(bool on) => _mixer.SetSuspended(on);

    // ── Ambience beds ─────────────────────────────────────────────────────────────────────

    public void SetAmbienceWeight(int bedIndex, float weight)
    {
        if ((uint)bedIndex >= AudioFormat.MaxAmbienceBeds)
            return;
        Volatile.Write(ref _mixer.BedWeights[bedIndex], Math.Clamp(weight, 0f, 1f));
    }

    // ── Music ─────────────────────────────────────────────────────────────────────────────

    public void MusicSetPlaylist(int playlistIndex, float fade = 2.5f) =>
        _mixer.Enqueue(CmdType.MusicSetPlaylist, playlistIndex, 0, fade);

    public void MusicStop(float fade = 1f) => _mixer.Enqueue(CmdType.MusicStop, 0, 0, fade);

    /// <summary>
    ///     Like <see cref="MusicSetPlaylist" />, but the track that is playing right now is played out to its end
    ///     first (no loop-around) before the new playlist starts. Cancelled by MusicStop / MusicSetPlaylist.
    /// </summary>
    public void MusicSetPlaylistAfterTrack(int playlistIndex, float fade = 1.5f) =>
        _mixer.Enqueue(CmdType.MusicSetPlaylistAfterTrack, playlistIndex, 0, fade);

    /// <summary>
    ///     Intensity for adaptive playlists (0 = calmest tier, 1 = most intense tier). Smoothed in the mixer;
    ///     crossing a tier threshold crossfades to the neighbouring track.
    /// </summary>
    public void SetMusicIntensity(float intensity) => _mixer.MusicIntensity = intensity;

    /// <summary>Playlist the mixer is actually playing right now (-1 = none); published per audio block.</summary>
    public int MusicCurrentPlaylist => _mixer.PubMusicPlaylist;

    /// <summary>Playlist waiting for the current track to finish (MusicSetPlaylistAfterTrack; -1 = none).</summary>
    public int MusicQueuedPlaylist => _mixer.PubMusicQueuedPlaylist;

    // ── Dialogue ──────────────────────────────────────────────────────────────────────────

    public void PlayDialogue(int cueIndex, int priority = 5, bool interrupt = false)
    {
        if ((uint)cueIndex >= (uint)_bank.Cues.Count)
            return;
        if (!_bank.Cues[cueIndex].CanPlay)
        {
            WarnMissing(cueIndex);
            return;
        }

        _mixer.Enqueue(CmdType.DialoguePlay, cueIndex, priority, interrupt ? 1f : 0f);
    }

    public bool DialogueActive => _mixer.PubDialogueActive != 0;
    public int DialogueCurrentCue => _mixer.PubDialogueCue;
    public long DialogueStartFrame => _mixer.PubDialogueStartFrame;

    // ── Rendering ─────────────────────────────────────────────────────────────────────────

    private void RenderBlockInto(float[] dst, int frames) => _mixer.RenderBlock(dst, frames);

    /// <summary>
    ///     Offline rendering (no output device, no audio thread): pulls frames from the mixer into
    ///     <paramref name="interleavedStereo" />. The caller loops it in realtime-like steps and must not
    ///     access the engine from another thread meanwhile.
    /// </summary>
    public void RenderOffline(Span<float> interleavedStereo)
    {
        if (IsRealtime)
            throw new InvalidOperationException("RenderOffline is only available on an offline AudioEngine");
        int done = 0;
        int totalFrames = interleavedStereo.Length / AudioFormat.Channels;
        while (done < totalFrames)
        {
            int frames = Math.Min(AudioFormat.BlockFrames, totalFrames - done);
            _mixer.RenderBlock(_offlineBlock, frames);
            _offlineBlock.AsSpan(0, frames * AudioFormat.Channels).CopyTo(interleavedStereo.Slice(done * AudioFormat.Channels));
            done += frames;
        }
    }

    private void WarnMissing(int cueIndex)
    {
        if ((uint)cueIndex >= (uint)_warnedMissing.Length || _warnedMissing[cueIndex])
            return;
        _warnedMissing[cueIndex] = true;
        _log($"[audio] cue '{_bank.Cues[cueIndex].Id}' has no audio file and no synth recipe (silent)");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _thread?.StopAndJoin();
        _thread = null;
        _output?.Dispose();
        _output = null;
    }
}
