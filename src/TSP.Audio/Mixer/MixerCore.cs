using TSP.Audio.Synth;

namespace TSP.Audio.Mixer;

/// <summary>
///     The software mixer. One instance per engine; owned and stepped by a single thread (the audio thread in
///     realtime mode, the caller in offline mode). Realtime methods on the main thread only touch the
///     command ring and a handful of volatile parameter fields — never any voice state.
/// </summary>
internal sealed class MixerCore
{
    private const int CommandCapacity = 256;
    private const float GainSmooth = 0.00104f; // 1 - exp(-1 / (48000 * 0.02)): 20 ms one-pole per sample

    // duck attenuation targets (linear)
    private const float VoiceDuckMusic = 0.501f; // -6 dB
    private const float VoiceDuckAmbience = 0.631f; // -4 dB
    private const float VoiceDuckSfx = 0.794f; // -2 dB
    private const float MenuDuckFactor = 0.501f; // -6 dB

    private readonly SoundBank _bank;
    private readonly Action<string> _log;

    private readonly Voice[] _voices = new Voice[AudioFormat.MaxVoices];
    private readonly ControlSlot[] _controls = new ControlSlot[AudioFormat.MaxControls];
    private readonly float[][] _busBuffers = new float[4][];
    private readonly float[] _scratch = new float[AudioFormat.BlockFrames];
    private readonly float[] _master = new float[AudioFormat.BlockFrames * 2];
    private readonly long[] _lastPlayFrame;

    // Command ring (single producer: main thread; single consumer: audio thread).
    private readonly AudioCommand[] _cmds = new AudioCommand[CommandCapacity];
    private int _head;
    private int _tail;
    private int _dropped;

    // Volatile settings and listener state.
    private float _volMaster = 0.8f;
    private float _volMusic = 0.6f;
    private float _volSfx = 0.8f;
    private float _volAmbience = 0.1f;
    private float _volVoice = 0.9f;
    private int _muted;
    private int _uiDuckTarget;
    private float _rightX = 1f, _rightY, _rightZ;

    // Ambience beds.
    private readonly float[] _bedWeight = new float[AudioFormat.MaxAmbienceBeds];
    private readonly float[] _bedCur = new float[AudioFormat.MaxAmbienceBeds];
    private readonly int[] _bedVoice = new int[AudioFormat.MaxAmbienceBeds];
    private readonly int _bedCount;

    // Audio-thread state.
    private long _frames;
    private float _voiceDuckCur;
    private float _menuDuckCur;
    private int _activeCount;
    private float _peak;

    // Music state.
    private int _musicPlaylist = -1;
    private int _musicTrack = -1;
    private int _musicVoice = -1;
    private bool _musicAdaptive;
    private float _musicIntensityTarget;
    private float _musicIntensityCur = 0.5f;
    private int _musicQueuedPlaylist = -1;
    private float _musicQueuedFade = 1.5f;
    private int _pubMusicPlaylist = -1;
    private int _pubMusicQueuedPlaylist = -1;

    // Global suspend (flight pause / pause menu): everything playing is faded out and released, and new music /
    // loops / beds / dialogue are ignored while suspended. One-shots (e.g. UI clicks) still play.
    private int _suspended;

    // Dialogue state.
    private readonly int[] _dlgQueueCue = new int[AudioFormat.MaxQueuedDialogue];
    private readonly int[] _dlgQueuePrio = new int[AudioFormat.MaxQueuedDialogue];
    private int _dlgQueueCount;
    private int _dlgCurrentCue = -1;
    private int _dlgVoice = -1;
    private int _dlgPriority;
    private int _pubDialogueCue = -1;
    private long _pubDialogueStartFrame = -1;
    private int _pubDialogueActive;

    public MixerCore(SoundBank bank, Action<string> log)
    {
        _bank = bank;
        _log = log;

        for (int i = 0; i < _voices.Length; i++)
            _voices[i] = new Voice();
        for (int i = 0; i < _controls.Length; i++)
            _controls[i] = new ControlSlot();
        for (int b = 0; b < _busBuffers.Length; b++)
            _busBuffers[b] = new float[AudioFormat.BlockFrames * 2];
        for (int b = 0; b < _bedVoice.Length; b++)
            _bedVoice[b] = -1;

        _lastPlayFrame = new long[Math.Max(1, bank.Cues.Count)];
        Array.Fill(_lastPlayFrame, -1_000_000L);
        _bedCount = Math.Min(AudioFormat.MaxAmbienceBeds, bank.Beds.Count);
    }

    public ControlSlot[] Controls => _controls;
    public float[] BedWeights => _bedWeight;
    public int DroppedCommands => _dropped;
    public int ActiveVoices => Volatile.Read(ref _activeCount);
    public float Peak => _peak;
    public int PubDialogueActive => Volatile.Read(ref _pubDialogueActive);
    public int PubDialogueCue => Volatile.Read(ref _pubDialogueCue);
    public long PubDialogueStartFrame => Volatile.Read(ref _pubDialogueStartFrame);

    /// <summary>Playlist currently playing / waiting for the current track to finish (published once per block; -1 = none).</summary>
    public int PubMusicPlaylist => Volatile.Read(ref _pubMusicPlaylist);

    public int PubMusicQueuedPlaylist => Volatile.Read(ref _pubMusicQueuedPlaylist);

    public void ApplyVolumes(float master, float music, float sfx, float ambience, float voice, bool muted)
    {
        Volatile.Write(ref _volMaster, master);
        Volatile.Write(ref _volMusic, music);
        Volatile.Write(ref _volSfx, sfx);
        Volatile.Write(ref _volAmbience, ambience);
        Volatile.Write(ref _volVoice, voice);
        Volatile.Write(ref _muted, muted ? 1 : 0);
    }

    public void SetListenerRight(float x, float y, float z)
    {
        Volatile.Write(ref _rightX, x);
        Volatile.Write(ref _rightY, y);
        Volatile.Write(ref _rightZ, z);
    }

    public void SetUiDuck(bool on) => Volatile.Write(ref _uiDuckTarget, on ? 1 : 0);

    public bool Suspended => Volatile.Read(ref _suspended) != 0;

    /// <summary>
    ///     Main thread: on=true fades out and releases every active voice and blocks new music / loops / beds /
    ///     dialogue until on=false. One-shots (UI clicks) still play while suspended.
    /// </summary>
    public void SetSuspended(bool on)
    {
        Volatile.Write(ref _suspended, on ? 1 : 0);
        if (on)
            Enqueue(CmdType.StopAll, 0, 0, 0.06f);
    }

    /// <summary>Target intensity (0 = calmest tier, 1 = most intense tier) for adaptive playlists; smoothed in the mixer.</summary>
    public float MusicIntensity
    {
        set => Volatile.Write(ref _musicIntensityTarget, Math.Clamp(value, 0f, 1f));
    }

    // ── Main-thread → audio-thread commands ────────────────────────────────────────────────

    public bool Enqueue(int type, int a, int b, float f1 = 0f, float f2 = 0f, float f3 = 0f, float f4 = 0f, float f5 = 0f)
    {
        int next = (_head + 1) % CommandCapacity;
        if (next == _tail)
        {
            _dropped++;
            return false;
        }

        _cmds[_head] = new AudioCommand { Type = type, A = a, B = b, F1 = f1, F2 = f2, F3 = f3, F4 = f4, F5 = f5 };
        Volatile.Write(ref _head, next);
        return true;
    }

    private void DrainCommands()
    {
        while (_tail != Volatile.Read(ref _head))
        {
            AudioCommand cmd = _cmds[_tail];
            _tail = (_tail + 1) % CommandCapacity;
            switch (cmd.Type)
            {
                case CmdType.PlayOneShot:
                    StartOneShot(cmd);
                    break;
                case CmdType.StartLoop:
                    StartLoop(cmd.A, cmd.B);
                    break;
                case CmdType.StopLoop:
                    StopLoop(cmd.A, cmd.F1);
                    break;
                case CmdType.MusicSetPlaylist:
                    MusicSetPlaylist(cmd.A, cmd.F1);
                    break;
                case CmdType.MusicStop:
                    MusicStop(cmd.F1);
                    break;
                case CmdType.MusicSetPlaylistAfterTrack:
                    MusicSetPlaylistAfterTrack(cmd.A, cmd.F1);
                    break;
                case CmdType.DialoguePlay:
                    DialoguePlay(cmd.A, cmd.B, cmd.F1 != 0f);
                    break;
                case CmdType.StopAll:
                    StopAll(cmd.F1);
                    break;
            }
        }
    }

    /// <summary>
    ///     Fades out and releases every active voice (with its last baked gain/control values so nothing jumps)
    ///     and clears the music / dialogue / bed bookkeeping, leaving the mixer silent and ready for a fresh start.
    /// </summary>
    private void StopAll(float fadeSeconds)
    {
        int fadeFrames = Math.Max(1, (int)(MathF.Max(0.005f, fadeSeconds) * AudioFormat.SampleRate));
        for (int i = 0; i < AudioFormat.MaxVoices; i++)
        {
            Voice v = _voices[i];
            if (!v.Active)
                continue;
            if (v.IsBed && v.BedIndex >= 0 && (uint)v.CueIndex < (uint)_bank.Cues.Count)
            {
                // Bake the current bed weight into the base gain before detaching from the rack.
                v.BaseGain = _bank.Cues[v.CueIndex].Gain * Math.Clamp(_bedCur[v.BedIndex], 0f, 1f);
            }

            UnbindControl(v); // bakes the control slot's last gain/pitch/throttle/pressure into the voice
            v.IsBed = false;
            v.BedIndex = -1;
            v.IsMusic = false;
            v.IsDialogue = false;
            v.StartFadeOut(fadeFrames);
        }

        for (int i = 0; i < _bedVoice.Length; i++)
        {
            _bedVoice[i] = -1;
            _bedCur[i] = 0f;
        }

        _musicPlaylist = -1;
        _musicTrack = -1;
        _musicVoice = -1;
        _musicAdaptive = false;
        _musicQueuedPlaylist = -1;

        _dlgCurrentCue = -1;
        _dlgVoice = -1;
        _dlgQueueCount = 0;
        _dlgPriority = 0;
        Volatile.Write(ref _pubDialogueActive, 0);
        Volatile.Write(ref _pubDialogueCue, -1);
        Volatile.Write(ref _pubDialogueStartFrame, -1);
    }

    // ── Block render ───────────────────────────────────────────────────────────────────────

    public void RenderBlock(float[] dst, int frames)
    {
        if (frames <= 0)
            return;

        DrainCommands();
        UpdateBeds(frames);
        UpdateMusic(frames);
        Volatile.Write(ref _pubMusicPlaylist, _musicPlaylist);
        Volatile.Write(ref _pubMusicQueuedPlaylist, _musicQueuedPlaylist);
        UpdateDialogue();

        for (int b = 0; b < 4; b++)
            Array.Clear(_busBuffers[b], 0, frames * 2);

        int active = 0;
        for (int i = 0; i < AudioFormat.MaxVoices; i++)
        {
            Voice v = _voices[i];
            if (!v.Active)
                continue;
            active++;
            RenderVoice(v, frames);
        }

        Volatile.Write(ref _activeCount, active);

        // Ducking (one-pole towards target, per block).
        float blockDt = frames / (float)AudioFormat.SampleRate;
        bool dlgActive = Volatile.Read(ref _pubDialogueActive) != 0;
        float voiceTarget = dlgActive ? 1f : 0f;
        float voiceCoef = voiceTarget > _voiceDuckCur
            ? 1f - MathF.Exp(-blockDt / 0.08f)
            : 1f - MathF.Exp(-blockDt / 0.40f);
        _voiceDuckCur += (voiceTarget - _voiceDuckCur) * voiceCoef;

        float menuTarget = Volatile.Read(ref _uiDuckTarget) != 0 ? 1f : 0f;
        float menuCoef = menuTarget > _menuDuckCur
            ? 1f - MathF.Exp(-blockDt / 0.15f)
            : 1f - MathF.Exp(-blockDt / 0.30f);
        _menuDuckCur += (menuTarget - _menuDuckCur) * menuCoef;

        float master = Volatile.Read(ref _muted) != 0 ? 0f : Square(Volatile.Read(ref _volMaster));
        float g0 = master * Square(Volatile.Read(ref _volMusic)) * Lerp(1f, VoiceDuckMusic, _voiceDuckCur) * Lerp(1f, MenuDuckFactor, _menuDuckCur);
        float g1 = master * Square(Volatile.Read(ref _volSfx)) * Lerp(1f, VoiceDuckSfx, _voiceDuckCur);
        float g2 = master * Square(Volatile.Read(ref _volAmbience)) * Lerp(1f, VoiceDuckAmbience, _voiceDuckCur) * Lerp(1f, MenuDuckFactor, _menuDuckCur);
        float g3 = master * Square(Volatile.Read(ref _volVoice));

        float[] bus0 = _busBuffers[0];
        float[] bus1 = _busBuffers[1];
        float[] bus2 = _busBuffers[2];
        float[] bus3 = _busBuffers[3];
        float peak = 0f;
        int samples = frames * 2;
        for (int i = 0; i < samples; i++)
        {
            float x = (bus0[i] * g0) + (bus1[i] * g1) + (bus2[i] * g2) + (bus3[i] * g3);
            x = SoftLimit(x);
            _master[i] = x;
            float ax = MathF.Abs(x);
            if (ax > peak)
                peak = ax;
        }

        _peak = peak;
        Array.Copy(_master, 0, dst, 0, samples);
        _frames += frames;
    }

    // ── Voice start paths ──────────────────────────────────────────────────────────────────

    private bool SetupSource(Voice v, AudioCue cue, ref Rng32 rng, uint seed)
    {
        bool useFile = cue.Source != CueSourceMode.Synth && cue.Variants.Length > 0;
        if (useFile)
        {
            int index = cue.Variants.Length == 1 ? 0 : (int)(rng.NextUInt() % (uint)cue.Variants.Length);
            v.Kind = VoiceKind.Clip;
            v.Clip = cue.Variants[index];
            return true;
        }

        if (cue.Source != CueSourceMode.File && cue.Synth != SynthRecipe.None)
        {
            v.Kind = VoiceKind.Synth;
            v.Synth ??= new SynthState();
            v.Synth.Init(cue.Synth, seed, cue.SynthPitch, cue.SynthNoise, cue.SynthFilter, cue.SynthCutoff, cue.SynthQ);
            return true;
        }

        v.Kind = VoiceKind.None;
        return false;
    }

    private int FindFreeSlot(int min, int max)
    {
        for (int i = min; i < max; i++)
        {
            if (!_voices[i].Active)
                return i;
        }

        return -1;
    }

    private int FindStealSlot(int min, int max)
    {
        int best = -1;
        int bestPriority = int.MaxValue;
        long bestStart = long.MaxValue;
        for (int i = min; i < max; i++)
        {
            Voice v = _voices[i];
            if (!v.Active || v.IsBed || v.IsMusic || v.IsDialogue)
                continue;
            if (v.Stopping)
            {
                // Voices already fading out are the preferred victims.
                if (bestPriority != int.MinValue && (best < 0 || v.StartFrame < bestStart))
                {
                    best = i;
                    bestPriority = int.MinValue;
                    bestStart = v.StartFrame;
                }

                continue;
            }

            if (bestPriority == int.MinValue)
                continue;
            if (v.Priority < bestPriority || (v.Priority == bestPriority && v.StartFrame < bestStart))
            {
                best = i;
                bestPriority = v.Priority;
                bestStart = v.StartFrame;
            }
        }

        return best;
    }

    private void StartOneShot(AudioCommand cmd)
    {
        int cueIndex = cmd.A;
        if ((uint)cueIndex >= (uint)_bank.Cues.Count)
            return;
        AudioCue cue = _bank.Cues[cueIndex];

        Rng32 rng = new((uint)(cueIndex * 2654435761u) ^ (uint)_frames ^ 0x9E3779B9u);

        if (cue.MinInterval > 0f && _lastPlayFrame[cueIndex] >= 0 &&
            _frames - _lastPlayFrame[cueIndex] < (long)(cue.MinInterval * AudioFormat.SampleRate))
            return;

        if (cue.MaxInstances > 0)
        {
            int count = 0;
            for (int i = AudioFormat.SharedVoiceStart; i < AudioFormat.MaxVoices; i++)
            {
                Voice other = _voices[i];
                if (other.Active && !other.Stopping && other.CueIndex == cueIndex)
                    count++;
            }

            if (count >= cue.MaxInstances)
                return;
        }

        int slot = FindFreeSlot(AudioFormat.SharedVoiceStart, AudioFormat.MaxVoices);
        if (slot < 0)
            slot = FindStealSlot(AudioFormat.SharedVoiceStart, AudioFormat.MaxVoices);
        if (slot < 0)
            return;

        Voice v = _voices[slot];
        v.ResetForStart();
        uint seed = rng.NextUInt();
        if (!SetupSource(v, cue, ref rng, seed))
        {
            v.Active = false;
            return;
        }

        _lastPlayFrame[cueIndex] = _frames;
        v.CueIndex = cueIndex;
        v.Priority = cue.Priority;
        v.StartFrame = _frames;
        v.BaseGain = cue.Gain * MathF.Max(0f, cmd.F1);
        v.Pan = cmd.F2;
        v.Spatial = cue.Spatial;
        v.RelX = cmd.F3;
        v.RelY = cmd.F4;
        v.RelZ = cmd.F5;
        v.MinDistance = cue.MinDistance;
        v.MaxDistance = cue.MaxDistance;
        v.Rolloff = cue.Rolloff;
        v.Loop = false;
        v.Pitch = 1f + ((rng.NextUnit() * 2f - 1f) * cue.PitchJitter);
        v.UseStereo = !cue.Spatial && (cue.Bus == AudioBus.Music || cue.Bus == AudioBus.Voice);
        v.GainSnap = true;
        if (cue.RandomStart > 0f && v.Kind == VoiceKind.Clip)
            v.PlayPos = rng.NextUnit() * cue.RandomStart * AudioFormat.SampleRate;
        v.FadeInSteps(64);
    }

    private void StartLoop(int controlId, int cueIndex)
    {
        if ((uint)controlId >= (uint)_controls.Length)
            return;
        if ((uint)cueIndex >= (uint)_bank.Cues.Count)
            return;
        if (Volatile.Read(ref _suspended) != 0)
            return; // paused: loops are not started until resumed

        for (int i = 0; i < AudioFormat.MaxVoices; i++)
        {
            Voice existing = _voices[i];
            if (existing.Active && !existing.Stopping && existing.ControlId == controlId && existing.CueIndex == cueIndex)
                return; // idempotent
        }

        // Any voice still bound to this control but pointing at another cue is faded out and unbound.
        for (int i = 0; i < AudioFormat.MaxVoices; i++)
        {
            Voice other = _voices[i];
            if (other.Active && other.ControlId == controlId)
            {
                UnbindControl(other);
                other.StartFadeOut(AudioFormat.SampleRate / 50);
            }
        }

        AudioCue cue = _bank.Cues[cueIndex];
        int slot = FindFreeSlot(AudioFormat.SharedVoiceStart, AudioFormat.MaxVoices);
        if (slot < 0)
            slot = FindStealSlot(AudioFormat.SharedVoiceStart, AudioFormat.MaxVoices);
        if (slot < 0)
            return;

        Voice v = _voices[slot];
        v.ResetForStart();
        Rng32 rng = new((uint)((controlId * 2246822519u) ^ (cueIndex * 3266489917u)) ^ 0x85EBCA6Bu);
        if (!SetupSource(v, cue, ref rng, rng.NextUInt()))
        {
            v.Active = false;
            return;
        }

        v.CueIndex = cueIndex;
        v.ControlId = controlId;
        v.Priority = cue.Priority;
        v.StartFrame = _frames;
        v.Loop = true;
        v.UseStereo = !cue.Spatial && (cue.Bus == AudioBus.Music || cue.Bus == AudioBus.Voice || cue.Bus == AudioBus.Ambience);
        v.MinDistance = cue.MinDistance;
        v.MaxDistance = cue.MaxDistance;
        v.Rolloff = cue.Rolloff;
        v.FadeInSteps((int)(MathF.Max(0f, cue.FadeIn) * AudioFormat.SampleRate));
        if (cue.RandomStart > 0f && v.Kind == VoiceKind.Clip)
            v.PlayPos = rng.NextUnit() * cue.RandomStart * AudioFormat.SampleRate;
    }

    /// <summary>
    ///     Bakes the control's current parameters into the voice before detaching it, so a voice that is fading
    ///     out keeps rendering with its last values (not the voice's default throttle/pressure/gain).
    /// </summary>
    private void UnbindControl(Voice v)
    {
        if (v.ControlId < 0)
            return;
        ControlSlot c = _controls[v.ControlId];
        v.BaseGain = _bank.Cues[v.CueIndex].Gain * MathF.Max(0f, Volatile.Read(ref c.Gain));
        v.Pitch = Volatile.Read(ref c.Pitch);
        v.SynthThrottle = Volatile.Read(ref c.Throttle);
        v.SynthPressure = Volatile.Read(ref c.Pressure);
        v.RelX = Volatile.Read(ref c.RelX);
        v.RelY = Volatile.Read(ref c.RelY);
        v.RelZ = Volatile.Read(ref c.RelZ);
        v.ControlId = -1;
    }

    private void StopLoop(int controlId, float fadeSeconds)
    {
        for (int i = 0; i < AudioFormat.MaxVoices; i++)
        {
            Voice v = _voices[i];
            if (!v.Active || v.ControlId != controlId)
                continue;
            UnbindControl(v);
            float fade = fadeSeconds >= 0f ? fadeSeconds : _bank.Cues[v.CueIndex].FadeOut;
            v.StartFadeOut((int)(MathF.Max(0.005f, fade) * AudioFormat.SampleRate));
        }
    }

    // ── Music ──────────────────────────────────────────────────────────────────────────────

    private void MusicSetPlaylist(int playlistIndex, float fade)
    {
        if (Volatile.Read(ref _suspended) != 0)
            return; // paused: music stays off; the caller re-issues the playlist on resume
        _musicQueuedPlaylist = -1;
        if (playlistIndex < 0 || playlistIndex >= _bank.Playlists.Count)
        {
            MusicStop(fade);
            return;
        }

        Playlist requested = _bank.Playlists[playlistIndex];
        if (requested.Adaptive && requested.Tracks.Length > 0)
        {
            if (_musicAdaptive && _musicPlaylist == playlistIndex && _musicVoice >= 0 &&
                _voices[_musicVoice].Active && !_voices[_musicVoice].Stopping)
            {
                _voices[_musicVoice].Loop = true; // cancel any pending after-track hold
                return;
            }

            _musicIntensityCur = Math.Clamp(Volatile.Read(ref _musicIntensityTarget), 0f, 1f);
            int tier = AdaptiveTier(requested, _musicIntensityCur, 0);
            _musicVoice = -1;
            StartAdaptiveTrack(playlistIndex, tier, fade);
            return;
        }

        if (!_musicAdaptive && _musicPlaylist == playlistIndex && _musicVoice >= 0 &&
            _voices[_musicVoice].Active && !_voices[_musicVoice].Stopping)
            return;

        StartMusicTrack(playlistIndex, 0, fade);
    }

    /// <summary>
    ///     Switch to <paramref name="playlistIndex" /> only after the track that is playing right now reaches its
    ///     end (used when a reentry cue is still playing as the vessel climbs out into space). The current voice
    ///     stops looping immediately; the queued playlist starts when it finishes. Cancelled by MusicStop or an
    ///     explicit MusicSetPlaylist.
    /// </summary>
    private void MusicSetPlaylistAfterTrack(int playlistIndex, float fade)
    {
        if (Volatile.Read(ref _suspended) != 0)
            return;
        if (playlistIndex < 0 || playlistIndex >= _bank.Playlists.Count)
        {
            MusicStop(fade);
            return;
        }

        bool alive = _musicVoice >= 0 && _voices[_musicVoice].Active && !_voices[_musicVoice].Stopping;
        if (_musicPlaylist < 0 || !alive)
        {
            MusicSetPlaylist(playlistIndex, fade);
            return;
        }

        if (_musicPlaylist == playlistIndex && !_musicAdaptive)
            return;

        _musicQueuedPlaylist = playlistIndex;
        _musicQueuedFade = fade;
        _voices[_musicVoice].Loop = false; // play the current track out once, then hand over
    }

    private void MusicStop(float fade)
    {
        int fadeFrames = Math.Max(1, (int)(MathF.Max(fade, 0.01f) * AudioFormat.SampleRate));
        for (int i = 0; i < AudioFormat.MusicVoiceCount; i++)
        {
            Voice v = _voices[i];
            if (v.Active && !v.Stopping)
                v.StartFadeOut(fadeFrames);
        }

        _musicPlaylist = -1;
        _musicTrack = -1;
        _musicVoice = -1;
        _musicAdaptive = false;
        _musicQueuedPlaylist = -1;
    }

    private static float AdaptiveThreshold(Playlist pl, int boundary)
    {
        if (boundary < pl.Thresholds.Length)
            return pl.Thresholds[boundary];
        return (boundary + 1) / (float)Math.Max(2, pl.Tracks.Length);
    }

    private static int AdaptiveTier(Playlist pl, float intensity, int current)
    {
        int last = Math.Max(0, pl.Tracks.Length - 1);
        int tier = Math.Clamp(current, 0, last);
        const float h = 0.04f;
        while (tier < last && intensity > AdaptiveThreshold(pl, tier) + h)
            tier++;
        while (tier > 0 && intensity < AdaptiveThreshold(pl, tier - 1) - h)
            tier--;
        return tier;
    }

    private void StartAdaptiveTrack(int playlistIndex, int tierIndex, float fade)
    {
        if ((uint)playlistIndex >= (uint)_bank.Playlists.Count)
            return;
        int[] cuesByTrack = _bank.PlaylistCues[playlistIndex];
        if (cuesByTrack.Length == 0)
            return;

        int tier = Math.Clamp(tierIndex, 0, cuesByTrack.Length - 1);
        int cueIndex = cuesByTrack[tier];
        int fadeFrames = Math.Max(1, (int)(MathF.Max(fade, 0.01f) * AudioFormat.SampleRate));
        if (_musicVoice >= 0 && _voices[_musicVoice].Active && !_voices[_musicVoice].Stopping)
            _voices[_musicVoice].StartFadeOut(fadeFrames);

        int newSlot = -1;
        for (int i = 0; i < AudioFormat.MusicVoiceCount; i++)
        {
            if (i != _musicVoice && !_voices[i].Active)
            {
                newSlot = i;
                break;
            }
        }

        if (newSlot < 0)
            newSlot = _musicVoice == 0 ? 1 : 0;
        if (_voices[newSlot].Active)
            _voices[newSlot].Active = false; // kill a residual fade-out to reuse the slot

        Voice v = _voices[newSlot];
        v.ResetForStart();
        v.IsMusic = true;
        v.Priority = 100;
        v.StartFrame = _frames;
        if (cueIndex >= 0)
        {
            AudioCue cue = _bank.Cues[cueIndex];
            Rng32 rng = new((uint)((cueIndex * 2654435761u) ^ (uint)_frames) ^ 0xC2B2AE35u);
            if (SetupSource(v, cue, ref rng, rng.NextUInt()))
            {
                v.CueIndex = cueIndex;
                v.BaseGain = cue.Gain;
                v.Loop = true; // each tier loops on its own until the intensity picks another tier
                v.UseStereo = true;
                v.FadeInSteps(fadeFrames);
            }
            else
            {
                v.Active = false;
            }
        }
        else
        {
            v.Active = false;
        }

        _musicPlaylist = playlistIndex;
        _musicTrack = tier;
        _musicVoice = newSlot;
        _musicAdaptive = _bank.Playlists[playlistIndex].Adaptive;
    }

    private void StartMusicTrack(int playlistIndex, int trackIndex, float fade)
    {
        if (playlistIndex < 0 || playlistIndex >= _bank.Playlists.Count)
            return;
        int[] cuesByTrack = _bank.PlaylistCues[playlistIndex];
        if (cuesByTrack.Length == 0)
            return;

        Playlist playlist = _bank.Playlists[playlistIndex];
        int track = ((trackIndex % cuesByTrack.Length) + cuesByTrack.Length) % cuesByTrack.Length;
        int cueIndex = cuesByTrack[track];

        int fadeFrames = Math.Max(1, (int)(MathF.Max(fade, 0.01f) * AudioFormat.SampleRate));
        if (_musicVoice >= 0 && _voices[_musicVoice].Active && !_voices[_musicVoice].Stopping)
            _voices[_musicVoice].StartFadeOut(fadeFrames);

        int newSlot = -1;
        for (int i = 0; i < AudioFormat.MusicVoiceCount; i++)
        {
            if (i == _musicVoice)
                continue;
            if (!_voices[i].Active)
            {
                newSlot = i;
                break;
            }
        }

        if (newSlot < 0)
        {
            for (int i = 0; i < AudioFormat.MusicVoiceCount; i++)
            {
                if (i != _musicVoice)
                {
                    newSlot = i;
                    break;
                }
            }
        }

        if (newSlot < 0)
            newSlot = 0;
        if (_voices[newSlot].Active)
            _voices[newSlot].Active = false; // kill a residual fade-out to reuse the slot

        Voice v = _voices[newSlot];
        v.ResetForStart();
        v.IsMusic = true;
        v.Priority = 100;
        v.StartFrame = _frames;

        if (cueIndex >= 0)
        {
            AudioCue cue = _bank.Cues[cueIndex];
            Rng32 rng = new((uint)((cueIndex * 2654435761u) ^ (uint)_frames) ^ 0xC2B2AE35u);
            if (SetupSource(v, cue, ref rng, rng.NextUInt()))
            {
                v.CueIndex = cueIndex;
                v.BaseGain = cue.Gain;
                v.Loop = playlist.Loop && cuesByTrack.Length == 1;
                v.UseStereo = true;
                v.FadeInSteps(fadeFrames);
            }
            else
            {
                v.Active = false;
            }
        }
        else
        {
            v.Active = false;
        }

        _musicPlaylist = playlistIndex;
        _musicTrack = track;
        _musicVoice = newSlot;
        _musicAdaptive = false;
    }

    private void UpdateMusic(int frames)
    {
        if (Volatile.Read(ref _suspended) != 0)
            return; // paused: music is stopped and not restarted until resumed
        if (_musicPlaylist < 0)
            return;

        // "Finish the current track first" hand-over (e.g. reentry music still playing when reaching space).
        if (_musicQueuedPlaylist >= 0)
        {
            if (_musicVoice >= 0 && _voices[_musicVoice].Active && !_voices[_musicVoice].Stopping)
                return;
            int queued = _musicQueuedPlaylist;
            float queuedFade = _musicQueuedFade;
            MusicSetPlaylist(queued, queuedFade);
            return;
        }

        Playlist playlist = _bank.Playlists[_musicPlaylist];
        if (playlist.Adaptive && playlist.Tracks.Length > 0)
        {
            float dt = frames / (float)AudioFormat.SampleRate;
            float target = Math.Clamp(Volatile.Read(ref _musicIntensityTarget), 0f, 1f);
            _musicIntensityCur += (target - _musicIntensityCur) * (1f - MathF.Exp(-dt / 0.9f));

            if (_musicVoice < 0 || !_voices[_musicVoice].Active || _voices[_musicVoice].Stopping)
            {
                StartAdaptiveTrack(_musicPlaylist, Math.Max(0, _musicTrack), 0.05f);
                return;
            }

            int want = AdaptiveTier(playlist, _musicIntensityCur, _musicTrack);
            if (want != _musicTrack)
                StartAdaptiveTrack(_musicPlaylist, want, playlist.Crossfade);
            return;
        }

        if (_musicVoice >= 0 && _voices[_musicVoice].Active)
            return;

        // Current track finished: advance inside the playlist.
        int[] cues = _bank.PlaylistCues[_musicPlaylist];
        int next = _musicTrack + 1;
        if (next >= cues.Length)
        {
            if (!playlist.Loop)
            {
                _musicPlaylist = -1;
                _musicTrack = -1;
                _musicVoice = -1;
                return;
            }

            next = 0;
        }

        int playlistIndex = _musicPlaylist;
        _musicVoice = -1;
        StartMusicTrack(playlistIndex, next, MathF.Min(playlist.Crossfade, 0.05f));
    }

    // ── Dialogue ───────────────────────────────────────────────────────────────────────────

    private void DialoguePlay(int cueIndex, int priority, bool interrupt)
    {
        if ((uint)cueIndex >= (uint)_bank.Cues.Count)
            return;
        if (Volatile.Read(ref _suspended) != 0)
            return;
        if (_dlgCurrentCue == cueIndex)
            return;
        for (int i = 0; i < _dlgQueueCount; i++)
        {
            if (_dlgQueueCue[i] == cueIndex)
                return;
        }

        bool currentAlive = _dlgCurrentCue >= 0 && _dlgVoice >= 0 && _voices[_dlgVoice].Active && !_voices[_dlgVoice].Stopping;
        if (!currentAlive)
        {
            _dlgCurrentCue = -1;
            _dlgVoice = -1;
            StartDialogueLine(cueIndex, priority);
            return;
        }

        if (interrupt && priority > _dlgPriority)
        {
            _voices[_dlgVoice].StartFadeOut((int)(0.08f * AudioFormat.SampleRate));
            StartDialogueLine(cueIndex, priority);
            return;
        }

        if (_dlgQueueCount < AudioFormat.MaxQueuedDialogue)
        {
            _dlgQueueCue[_dlgQueueCount] = cueIndex;
            _dlgQueuePrio[_dlgQueueCount] = priority;
            _dlgQueueCount++;
        }
    }

    private void StartDialogueLine(int cueIndex, int priority)
    {
        if ((uint)cueIndex >= (uint)_bank.Cues.Count)
            return;
        AudioCue cue = _bank.Cues[cueIndex];
        const int baseSlot = AudioFormat.MusicVoiceCount;
        int slot = -1;
        for (int i = baseSlot; i < baseSlot + AudioFormat.DialogueVoiceCount; i++)
        {
            if (!_voices[i].Active)
            {
                slot = i;
                break;
            }
        }

        if (slot < 0)
        {
            for (int i = baseSlot; i < baseSlot + AudioFormat.DialogueVoiceCount; i++)
            {
                if (i != _dlgVoice)
                {
                    slot = i;
                    break;
                }
            }
        }

        if (slot < 0)
            slot = baseSlot;
        if (_voices[slot].Active)
            _voices[slot].Active = false;

        Voice v = _voices[slot];
        v.ResetForStart();
        Rng32 rng = new((uint)((cueIndex * 2654435761u) ^ (uint)_frames) ^ 0x27D4EB2Fu);
        if (!SetupSource(v, cue, ref rng, rng.NextUInt()))
        {
            v.Active = false;
            _dlgCurrentCue = -1;
            _dlgVoice = -1;
            return;
        }

        v.IsDialogue = true;
        v.CueIndex = cueIndex;
        v.Priority = cue.Priority;
        v.BaseGain = cue.Gain;
        v.Loop = false;
        v.UseStereo = true;
        v.FadeInSteps(96);

        _dlgCurrentCue = cueIndex;
        _dlgVoice = slot;
        _dlgPriority = priority;
        Volatile.Write(ref _pubDialogueCue, cueIndex);
        Volatile.Write(ref _pubDialogueStartFrame, _frames);
    }

    private void UpdateDialogue()
    {
        if (_dlgCurrentCue >= 0)
        {
            bool alive = _dlgVoice >= 0 && _voices[_dlgVoice].Active && !_voices[_dlgVoice].Stopping;
            if (!alive)
            {
                if (_dlgQueueCount > 0)
                {
                    int nextCue = _dlgQueueCue[0];
                    int nextPrio = _dlgQueuePrio[0];
                    for (int i = 1; i < _dlgQueueCount; i++)
                    {
                        _dlgQueueCue[i - 1] = _dlgQueueCue[i];
                        _dlgQueuePrio[i - 1] = _dlgQueuePrio[i];
                    }

                    _dlgQueueCount--;
                    _dlgCurrentCue = -1;
                    _dlgVoice = -1;
                    StartDialogueLine(nextCue, nextPrio);
                }
                else
                {
                    _dlgCurrentCue = -1;
                    _dlgVoice = -1;
                    _dlgPriority = 0;
                    Volatile.Write(ref _pubDialogueCue, -1);
                    Volatile.Write(ref _pubDialogueStartFrame, -1);
                }
            }
        }

        bool active = _dlgCurrentCue >= 0 && _dlgVoice >= 0 && _voices[_dlgVoice].Active && !_voices[_dlgVoice].Stopping;
        Volatile.Write(ref _pubDialogueActive, active ? 1 : 0);
    }

    // ── Ambience beds ──────────────────────────────────────────────────────────────────────

    private void UpdateBeds(int frames)
    {
        float dt = frames / (float)AudioFormat.SampleRate;
        float k = 1f - MathF.Exp(-dt / 0.15f);

        bool suspended = Volatile.Read(ref _suspended) != 0;
        for (int i = 0; i < _bedCount; i++)
        {
            float target = suspended ? 0f : Math.Clamp(Volatile.Read(ref _bedWeight[i]), 0f, 1f);
            _bedCur[i] += (target - _bedCur[i]) * k;

            int vi = _bedVoice[i];
            bool has = vi >= 0 && _voices[vi].Active && !_voices[vi].Stopping;

            if (!has && target > 0.0005f)
            {
                int cueIndex = i < _bank.BedCues.Length ? _bank.BedCues[i] : -1;
                if (cueIndex < 0)
                    continue;
                AudioCue cue = _bank.Cues[cueIndex];
                int slot = FindFreeSlot(AudioFormat.SharedVoiceStart, AudioFormat.MaxVoices);
                if (slot < 0)
                    slot = FindStealSlot(AudioFormat.SharedVoiceStart, AudioFormat.MaxVoices);
                if (slot < 0)
                    continue;

                Voice v = _voices[slot];
                v.ResetForStart();
                Rng32 rng = new((uint)((cueIndex * 2654435761u) ^ ((i + 1) * 0x9E3779B9u)) ^ 0x51ED270Bu);
                if (!SetupSource(v, cue, ref rng, rng.NextUInt()))
                {
                    v.Active = false;
                    continue;
                }

                v.IsBed = true;
                v.BedIndex = i;
                v.CueIndex = cueIndex;
                v.Priority = cue.Priority;
                v.StartFrame = _frames;
                v.Loop = true;
                v.UseStereo = v.Kind == VoiceKind.Clip;
                v.BaseGain = cue.Gain;
                v.FadeInSteps((int)(MathF.Max(0f, cue.FadeIn) * AudioFormat.SampleRate));
                if (cue.RandomStart > 0f && v.Kind == VoiceKind.Clip)
                    v.PlayPos = rng.NextUnit() * cue.RandomStart * AudioFormat.SampleRate;
                _bedVoice[i] = slot;
            }
            else if (has && target <= 0.0005f && _bedCur[i] < 0.001f)
            {
                Voice v = _voices[vi];
                v.StartFadeOut((int)(MathF.Max(0.05f, _bank.Cues[v.CueIndex].FadeOut) * AudioFormat.SampleRate));
                _bedVoice[i] = -1;
            }
        }
    }

    // ── Per-voice render ───────────────────────────────────────────────────────────────────

    private void RenderVoice(Voice v, int frames)
    {
        AudioCue cue = _bank.Cues[v.CueIndex];

        float gainScale = v.BaseGain;
        float pan = v.Pan;
        float pitch = v.Pitch;
        float throttle = v.SynthThrottle;
        float pressure = v.SynthPressure;
        bool spatial = v.Spatial;
        float rx = v.RelX, ry = v.RelY, rz = v.RelZ;

        if (v.IsBed)
        {
            float w = _bedCur[v.BedIndex];
            gainScale = cue.Gain * w;
            pan = 0f;
            spatial = false;
            pitch = 1f;
            throttle = 1f;
            pressure = Math.Clamp(w, 0f, 1f);
        }
        else if (v.ControlId >= 0)
        {
            ControlSlot c = _controls[v.ControlId];
            gainScale = cue.Gain * MathF.Max(0f, Volatile.Read(ref c.Gain));
            pitch = Volatile.Read(ref c.Pitch);
            throttle = Volatile.Read(ref c.Throttle);
            pressure = Volatile.Read(ref c.Pressure);
            rx = Volatile.Read(ref c.RelX);
            ry = Volatile.Read(ref c.RelY);
            rz = Volatile.Read(ref c.RelZ);
            if (!spatial)
                pan = v.Pan;
        }

        float spatialGain = 1f;
        if (spatial)
        {
            ComputeSpatial(rx, ry, rz, v.MinDistance, v.MaxDistance, v.Rolloff, out spatialGain, out pan);
        }

        float targetL, targetR;
        if (v.UseStereo)
        {
            targetL = targetR = gainScale * spatialGain;
        }
        else
        {
            float theta = (Math.Clamp(pan, -1f, 1f) + 1f) * (MathF.PI * 0.25f);
            float s = gainScale * spatialGain;
            targetL = s * MathF.Cos(theta);
            targetR = s * MathF.Sin(theta);
        }

        float[] bus = _busBuffers[(int)cue.Bus];
        bool finished = false;

        if (v.GainSnap)
        {
            // One-shot: start at the target gain (the per-sample sin fade-in ramp still de-clicks the start).
            v.GainL = targetL;
            v.GainR = targetR;
            v.GainSnap = false;
        }

        if (v.Kind == VoiceKind.Clip && v.Clip is { } clip)
        {
            float[] src = clip.Samples;
            int clipFrames = clip.FrameCount;
            double pos = v.PlayPos;
            double step = Math.Clamp(pitch, 0.25f, 4.0);
            for (int s = 0; s < frames; s++)
            {
                if (v.FadeInScale < 1f)
                    v.FadeInScale = MathF.Min(1f, v.FadeInScale + v.FadeInStep);

                float fout = 1f;
                if (v.FadeOutStep > 0f)
                {
                    v.FadeOutScale -= v.FadeOutStep;
                    if (v.FadeOutScale <= 0f)
                    {
                        v.FadeOutScale = 0f;
                        finished = true;
                        break;
                    }

                    fout = MathF.Sin(v.FadeOutScale * (MathF.PI * 0.5f));
                }

                int i0 = (int)pos;
                if (v.Loop)
                {
                    if (i0 >= clipFrames)
                    {
                        pos -= clipFrames;
                        i0 = (int)pos;
                    }
                }
                else if (i0 >= clipFrames || i0 < 0)
                {
                    finished = true;
                    break;
                }

                int i1 = i0 + 1;
                if (i1 >= clipFrames)
                    i1 = v.Loop ? 0 : clipFrames - 1;
                float frac = (float)(pos - i0);
                int bi = i0 * 2;
                int bj = i1 * 2;
                float l = src[bi] + ((src[bj] - src[bi]) * frac);
                float r = src[bi + 1] + ((src[bj + 1] - src[bi + 1]) * frac);
                pos += step;

                v.GainL += (targetL - v.GainL) * GainSmooth;
                v.GainR += (targetR - v.GainR) * GainSmooth;
                float fade = MathF.Sin(v.FadeInScale * (MathF.PI * 0.5f)) * fout;
                int k = s * 2;
                if (v.UseStereo)
                {
                    bus[k] += l * v.GainL * fade;
                    bus[k + 1] += r * v.GainR * fade;
                }
                else
                {
                    float m = (l + r) * 0.5f;
                    bus[k] += m * v.GainL * fade;
                    bus[k + 1] += m * v.GainR * fade;
                }
            }

            v.PlayPos = pos;
        }
        else if (v.Kind == VoiceKind.Synth && v.Synth is { } synth)
        {
            synth.RenderMono(_scratch, 0, frames, throttle, pressure, pitch);
            bool synthFinished = synth.Finished;
            for (int s = 0; s < frames; s++)
            {
                if (v.FadeInScale < 1f)
                    v.FadeInScale = MathF.Min(1f, v.FadeInScale + v.FadeInStep);

                float fout = 1f;
                if (v.FadeOutStep > 0f)
                {
                    v.FadeOutScale -= v.FadeOutStep;
                    if (v.FadeOutScale <= 0f)
                    {
                        v.FadeOutScale = 0f;
                        finished = true;
                        break;
                    }

                    fout = MathF.Sin(v.FadeOutScale * (MathF.PI * 0.5f));
                }

                float sample = _scratch[s];
                v.GainL += (targetL - v.GainL) * GainSmooth;
                v.GainR += (targetR - v.GainR) * GainSmooth;
                float fade = MathF.Sin(v.FadeInScale * (MathF.PI * 0.5f)) * fout;
                int k = s * 2;
                bus[k] += sample * v.GainL * fade;
                bus[k + 1] += sample * v.GainR * fade;
            }

            if (synthFinished)
                finished = true; // one-shot recipe finished its tail this block
        }
        else
        {
            finished = true;
        }

        if (finished)
        {
            v.Active = false;
            v.Stopping = false;
            v.ControlId = -1;
        }
    }

    private void ComputeSpatial(float rx, float ry, float rz, float minDistance, float maxDistance, float rolloff,
        out float gain, out float pan)
    {
        float d = MathF.Sqrt((rx * rx) + (ry * ry) + (rz * rz));
        if (d >= maxDistance)
        {
            gain = 0f;
            pan = 0f;
            return;
        }

        float min = MathF.Max(minDistance, 0.01f);
        gain = 1f / (1f + (rolloff * MathF.Max(0f, d - min) / min));
        float fadeStart = maxDistance * 0.8f;
        if (d > fadeStart && maxDistance > fadeStart)
            gain *= 1f - ((d - fadeStart) / (maxDistance - fadeStart));

        float inv = d > 1e-4f ? 1f / d : 0f;
        float dot = (rx * Volatile.Read(ref _rightX)) + (ry * Volatile.Read(ref _rightY)) + (rz * Volatile.Read(ref _rightZ));
        pan = Math.Clamp(dot * inv, -1f, 1f);
    }

    private static float Square(float v) => v * v;

    private static float Lerp(float a, float b, float t) => a + ((b - a) * t);

    private static float SoftLimit(float x)
    {
        const float threshold = 0.85f;
        float a = MathF.Abs(x);
        if (a <= threshold)
            return x;
        float y = threshold + ((1f - threshold) * MathF.Tanh((a - threshold) / (1f - threshold)));
        return MathF.CopySign(y, x);
    }
}
