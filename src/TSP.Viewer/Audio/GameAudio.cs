using TSP.Audio;
using TSP.Audio.Output;
using TSP.Core.Numerics;
using TSP.Core.Parts;
using TSP.Core.Physics;
using TSP.Core.Terrain;
using TSP.Core.Vessels;
using TSP.Core.World;
using TSP.Render;

/// <summary>
///     Game-side audio glue: maps TSP events to cues and game state to ambience weights / music context.
///     Lives in the global namespace (like Program.cs) so it can take ViewerCamera directly.
/// </summary>
internal sealed class GameAudio : IDisposable
{
    private readonly AudioEngine _engine;
    private readonly Action<string> _log;
    private readonly bool _verbose;

    private readonly int _cueEngineLoop;
    private readonly int _cueEngineIgnite;
    private readonly int _cueAeroWind;
    private readonly int _cueReactor;
    private readonly int _cueUiClick;
    private readonly int _cueUiStage;
    private readonly int _cueVabPick;
    private readonly int _cueVabSnap;
    private readonly int _cueVabCancel;
    private readonly int _cueDecouple;
    private readonly int _cueImpact;
    private readonly int _cueTouchdown;
    private readonly int _cueSplash;
    private readonly int _bedWind;
    private readonly int _bedSurf;
    private readonly int _bedReentry;
    private readonly int _bedVab;
    private readonly int _playlistFlight;
    private readonly int _playlistVab;
    private readonly int _playlistSpace;
    private readonly int _playlistReentry;
    private bool _reentryMusicActive;
    private float _reentryMusicIntensity;
    private bool _surfAudible;

    private readonly Dictionary<string, MemberEngineControls> _memberEngines = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ReactorState> _reactors = new(StringComparer.Ordinal);
    private string _musicContext = "";
    private int _musicMismatchFrames;
    private bool _menuDuck;
    private bool _audioPaused;
    private readonly string _outputLabel;

    private sealed class ReactorState
    {
        public int Control;
        public bool Running;
    }

    private sealed class MemberEngineControls
    {
        public int[] Controls = [];
        public bool[] Running = [];
        public bool[] IgniteSkip = [];
        public int EngineCount;
        public int WindControl;
        public bool WindRunning;
    }

    public GameAudio(string[] args, Action<string> log)
    {
        _log = log;
        bool noAudio = Array.IndexOf(args, "--no-audio") >= 0;
        _verbose = Array.IndexOf(args, "--audio-log") >= 0;
        bool mute = Array.IndexOf(args, "--mute") >= 0;

        string? dir = SoundBank.FindAudioDirectory();
        SoundBank bank = SoundBank.Load(dir, msg => log(msg));
        AudioSettingsStore.Load(out AudioSettings loaded);

        _engine = new AudioEngine(bank, msg => log(msg), openOutput: !noAudio);
        _engine.Settings.Master = loaded.Master;
        _engine.Settings.Music = loaded.Music;
        _engine.Settings.Sfx = loaded.Sfx;
        _engine.Settings.Ambience = loaded.Ambience;
        _engine.Settings.Voice = loaded.Voice;
        _engine.Settings.Muted = loaded.Muted || mute;
        _engine.ApplySettings(_engine.Settings);

        _outputLabel = noAudio ? "disabled (--no-audio)" : _engine.OutputDescription;
        log($"[audio] cues={bank.Cues.Count} clips={bank.LoadedClips} failed={bank.FailedFiles} " +
            $"pcm={(bank.PcmBytes / (1024.0 * 1024.0)):F1}MB dir={dir ?? "(none)"} " +
            $"output={_outputLabel}");

        _cueEngineLoop = bank.FindCue("engine_loop");
        _cueEngineIgnite = bank.FindCue("engine_ignite");
        _cueAeroWind = bank.FindCue("aero_wind");
        _cueReactor = bank.FindCue("reactor_loop");
        _cueUiClick = bank.FindCue("ui.click");
        _cueUiStage = bank.FindCue("ui.stage");
        _cueVabPick = bank.FindCue("vab.pick");
        _cueVabSnap = bank.FindCue("vab.snap");
        _cueVabCancel = bank.FindCue("vab.cancel");
        _cueDecouple = bank.FindCue("decouple");
        _cueImpact = bank.FindCue("impact");
        _cueTouchdown = bank.FindCue("touchdown");
        _cueSplash = bank.FindCue("splash");
        _bedWind = bank.FindBed("wind");
        _bedSurf = bank.FindBed("surf");
        _bedReentry = bank.FindBed("reentry");
        _bedVab = bank.FindBed("vab");
        _playlistFlight = bank.FindPlaylist("flight");
        _playlistVab = bank.FindPlaylist("vab");
        _playlistSpace = bank.FindPlaylist("space");
        _playlistReentry = bank.FindPlaylist("reentry");
    }

    public AudioSettings Settings => _engine.Settings;

    public void ApplySettings() => _engine.ApplySettings(_engine.Settings);

    public void SaveSettings()
    {
        try
        {
            AudioSettingsStore.Save(_engine.Settings);
        }
        catch (Exception ex)
        {
            _log($"[audio] failed to save settings: {ex.Message}");
        }
    }

    // ── Per-frame update (normal flight/map frame) ─────────────────────────────────────────

    /// <summary>
    ///     Pause state of the flight view (the `/` pause or the ESC pause menu; VAB is NOT paused for audio).
    ///     On pause every playing voice stops immediately — music, engine loops, aero wind, ambience beds and
    ///     one-shots — and nothing restarts while paused. On resume music re-arms for the current context and
    ///     engine / wind loops restart on the next frame (engine ignition boom is not replayed).
    /// </summary>
    public void SetPaused(bool paused)
    {
        if (_audioPaused == paused)
            return;
        _audioPaused = paused;
        _musicContext = "";
        _musicMismatchFrames = 0;
        if (paused)
        {
            _engine.SetSuspended(true);
            _reentryMusicActive = false;
            _reentryMusicIntensity = 0f;
            foreach (MemberEngineControls set in _memberEngines.Values)
            {
                for (int i = 0; i < set.EngineCount; i++)
                {
                    if (!set.Running[i])
                        continue;
                    set.Running[i] = false;
                    set.IgniteSkip[i] = true; // resumed loop restarts silently (no ignition boom replay)
                }

                set.WindRunning = false;
            }

            if (_verbose)
                _log("[audio] paused: all voices stopped");
        }
        else
        {
            _engine.SetSuspended(false);
            if (_verbose)
                _log("[audio] resumed: audio re-arms");
        }
    }

    public void UpdateFrame(double cameraAltitude, float atmosphereDensity, double entryStrength, ViewerCamera camera,
        bool menuOpen, TerrainSurface? surface = null, CelestialBody? body = null, double simTime = 0.0)
    {
        _engine.SetListenerRight((float)camera.Right.X, (float)camera.Right.Y, (float)camera.Right.Z);

        if (_audioPaused)
        {
            // Paused: SetPaused already stopped everything; keep beds/music off while frozen.
            _engine.SetAmbienceWeight(_bedWind, 0f);
            _engine.SetAmbienceWeight(_bedSurf, 0f);
            _engine.SetAmbienceWeight(_bedReentry, 0f);
            _engine.SetAmbienceWeight(_bedVab, 0f);
            return;
        }

        if (menuOpen != _menuDuck)
        {
            _menuDuck = menuOpen;
            _engine.SetUiDuck(menuOpen);
        }

        // Ambience beds: only the ocean surf bed is active — it fades in over the sea or near the coast
        // (see UpdateSurfBed). Ground wind / reentry / VAB beds stay off for now.
        _engine.SetAmbienceWeight(_bedWind, 0f);
        UpdateSurfBed(cameraAltitude, camera, surface, body, simTime);
        _engine.SetAmbienceWeight(_bedReentry, 0f);
        _engine.SetAmbienceWeight(_bedVab, 0f);

        // Music context: reentry (adaptive orchestral intensity from speed/heating) > space (orbit/vacuum) > flight (silent).
        bool reentry = _reentryMusicActive;
        float reentryIntensity = _reentryMusicIntensity;
        _reentryMusicActive = false;
        _reentryMusicIntensity = 0f;
        bool inSpace = atmosphereDensity <= 0.01f || cameraAltitude > 90000.0;
        if (reentry)
        {
            _engine.SetMusicIntensity(reentryIntensity);
            SetMusicContext("reentry");
        }
        else
        {
            SetMusicContext(inSpace ? "space" : "flight");
        }
    }

    /// <summary>Per-frame update for the VAB branch (frozen sim; no continuous ambience for now).</summary>
    public void UpdateVabFrame()
    {
        // Entering the VAB from the pause menu: the VAB is an active scene again, so audio resumes (only the
        // VAB music context; the paused flight's engine/wind loops stay stopped while the flight is frozen).
        if (_audioPaused)
        {
            _audioPaused = false;
            _engine.SetSuspended(false);
            _musicContext = "";
            _musicMismatchFrames = 0;
        }

        if (_menuDuck)
        {
            _menuDuck = false;
            _engine.SetUiDuck(false);
        }

        _engine.SetAmbienceWeight(_bedWind, 0f);
        _engine.SetAmbienceWeight(_bedSurf, 0f);
        _engine.SetAmbienceWeight(_bedReentry, 0f);
        _engine.SetAmbienceWeight(_bedVab, 0f);
        _reentryMusicActive = false;
        _reentryMusicIntensity = 0f;
        SetMusicContext("vab");
    }

    /// <summary>
    ///     Music context of the current frame ("vab" / "space" / "reentry" / "flight"). Called every frame:
    ///     a context CHANGE issues the playlist switch; in steady state it checks the mixer's published music
    ///     state and re-issues the switch if the mixer is not on (or queued for) the wanted playlist after a
    ///     short grace window — so a dropped command or a desynced state can never leave an old BGM (e.g. the
    ///     space track after entering the VAB) playing indefinitely.
    /// </summary>
    private void SetMusicContext(string context)
    {
        bool changed = _musicContext != context;
        string previous = _musicContext;
        if (changed)
        {
            _musicContext = context;
            _musicMismatchFrames = 0;
        }

        int playlist = context == "vab" ? _playlistVab
            : context == "space" ? _playlistSpace
            : context == "reentry" ? _playlistReentry
            : _playlistFlight;

        if (changed)
        {
            // Climbing out into space while a reentry track is still playing: let that track finish, then switch.
            if (context == "space" && previous == "reentry")
            {
                if (playlist >= 0)
                {
                    _engine.MusicSetPlaylistAfterTrack(playlist, 2.5f);
                    if (_verbose)
                        _log($"[audio] music context -> space after reentry track ends (playlist {_engine.Bank.Playlists[playlist].Id})");
                }
                else
                {
                    _engine.MusicStop(1.5f);
                }

                return;
            }

            if (playlist >= 0)
            {
                _engine.MusicSetPlaylist(playlist, 2.5f);
                if (_verbose)
                    _log($"[audio] music context -> {context} (playlist {_engine.Bank.Playlists[playlist].Id})");
            }
            else
            {
                _engine.MusicStop(1.5f);
            }

            return;
        }

        // Steady state: the mixer must be playing (or have queued) the playlist this context wants.
        bool satisfied = playlist >= 0
            ? _engine.MusicCurrentPlaylist == playlist || _engine.MusicQueuedPlaylist == playlist
            : _engine.MusicCurrentPlaylist < 0 && _engine.MusicQueuedPlaylist < 0;
        if (satisfied)
        {
            _musicMismatchFrames = 0;
            return;
        }

        // The mixer state lags a command by one audio block (~11 ms); give it ~20 frames before resyncing.
        if (++_musicMismatchFrames < 20)
            return;
        _musicMismatchFrames = 0;
        if (playlist >= 0)
        {
            _engine.MusicSetPlaylist(playlist, 2.5f);
            if (_verbose)
                _log($"[audio] music context resync -> {context} (playlist {_engine.Bank.Playlists[playlist].Id})");
        }
        else
        {
            _engine.MusicStop(1.5f);
            if (_verbose)
                _log($"[audio] music context {context}: stop (resync)");
        }
    }

    // ── Engines ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    ///     Per-vessel engine voices: one loop per active engine (procedural rocket noise by default),
    ///     driven by the vessel throttle and the local ambient pressure ratio.
    /// </summary>
    public void UpdateMemberEngines(string memberId, Vessel vessel, VesselAssembly assembly, Double3 baseWorld,
        Quat orientation, Double3 cameraEye, double altitude, float atmosphereDensityScale)
    {
        if (_audioPaused)
            return; // paused: no engine/wind loops may start or update

        if (!_memberEngines.TryGetValue(memberId, out MemberEngineControls? set))
        {
            set = new MemberEngineControls();
            _memberEngines[memberId] = set;
        }

        // Aerodynamic wind rush: speed inside atmosphere (independent of whether any engine exists).
        UpdateAeroWind(memberId, vessel, set, atmosphereDensityScale);
        UpdateReentryMusic(vessel, atmosphereDensityScale);

        int count = assembly.Engines.Count;
        if (count == 0)
            return;

        if (set.EngineCount != count)
        {
            set.Controls = new int[count];
            set.Running = new bool[count];
            set.IgniteSkip = new bool[count];
            set.EngineCount = count;
        }

        float pressure = Math.Clamp(SkyModel.PressureAtAltitude(altitude) * atmosphereDensityScale, 0f, 1f);
        float throttle = (float)Math.Clamp(vessel.EffectiveThrottle, 0.0, 1.0);
        // Engines only sound while active AND the throttle is above zero; throttle 0 is strictly silent.
        bool burning = throttle > 1.0e-4f;

        for (int i = 0; i < count; i++)
        {
            EngineMount engine = assembly.Engines[i];
            bool active = burning && vessel.IsEngineActive(engine.PartIndex);
            if (!active)
            {
                set.IgniteSkip[i] = false;
                if (set.Running[i])
                {
                    set.Running[i] = false;
                    // Force throttle 0 first so the fade-out bakes silence into the voice (no burst).
                    _engine.SetControl(set.Controls[i], 1f, 1f, 0f, pressure);
                    _engine.StopLoop(set.Controls[i], 0.12f);
                    if (_verbose)
                        _log($"[audio] engine stop {memberId}:engine{i}");
                }

                continue;
            }

            int control = set.Controls[i];
            if (control == 0)
            {
                control = _engine.AcquireControl($"{memberId}:engine{i}");
                if (control == 0)
                    continue;
                set.Controls[i] = control;
            }

            Double3 nozzleWorld = baseWorld + orientation.Rotate(engine.NozzlePosition);
            Double3 rel = nozzleWorld - cameraEye;
            _engine.SetControl(control, 1f, 1f, throttle, pressure);
            _engine.SetControlPosition(control, (float)rel.X, (float)rel.Y, (float)rel.Z);

            if (!set.Running[i])
            {
                set.Running[i] = true;
                _engine.StartLoop(control, _cueEngineLoop);
                if (set.IgniteSkip[i])
                {
                    set.IgniteSkip[i] = false; // restarted after a pause: no ignition boom
                }
                else
                {
                    _engine.PlayOneShot(_cueEngineIgnite, 1f, 0f, (float)rel.X, (float)rel.Y, (float)rel.Z);
                }

                if (_verbose)
                    _log($"[audio] engine start {memberId}:engine{i} throttle={throttle:F2} pressure={pressure:F2}");
            }
        }
    }

    /// <summary>
    ///     Ocean surf ambience weight: 1 when the camera sits over open sea, up to ~0.8 near a coastline (sampled
    ///     on rings 2 km and 6 km around the sub-camera point) and 0 inland. Fades out with altitude above the
    ///     surface (~200 m full, gone by ~6.5 km).
    /// </summary>
    private void UpdateSurfBed(double cameraAltitude, ViewerCamera camera, TerrainSurface? surface, CelestialBody? body,
        double simTime)
    {
        float weight = 0f;
        if (surface is not null && surface.HasSea && body is not null)
        {
            double alt = Math.Max(0.0, cameraAltitude);
            float altFade = Math.Clamp((float)(1.0 - ((alt - 200.0) / 6000.0)), 0f, 1f);
            if (altFade > 0f)
            {
                Double3 center = body.AbsolutePositionAt(simTime);
                Double3 worldDir = camera.Eye - center;
                if (worldDir.LengthSquared > 1e-6)
                {
                    Double3 dir = body.DirectionToBody(worldDir.Normalized, simTime).Normalized;
                    (Double3 east, Double3 north) = TerrainSurface.TangentBasis(dir);
                    float oceanness;
                    if (IsOcean(surface, dir))
                    {
                        oceanness = 1f;
                    }
                    else
                    {
                        float nearFrac = OceanRingFraction(surface, dir, east, north, 2000.0);
                        float farFrac = OceanRingFraction(surface, dir, east, north, 6000.0);
                        oceanness = Math.Clamp((nearFrac * 0.85f) + (farFrac * 0.40f), 0f, 1f);
                    }

                    weight = oceanness * altFade;
                }
            }
        }

        _engine.SetAmbienceWeight(_bedSurf, weight);
        if (_verbose && (weight > 0.05f) != _surfAudible)
        {
            _surfAudible = weight > 0.05f;
            _log($"[audio] surf bed {(_surfAudible ? "on" : "off")} weight={weight:F2}");
        }
    }

    private static bool IsOcean(TerrainSurface surface, Double3 direction) =>
        surface.RawHeightAt(direction) < surface.SeaLevel;

    private static float OceanRingFraction(TerrainSurface surface, Double3 dir, Double3 east, Double3 north,
        double radiusMetres)
    {
        const int samples = 12;
        double sinTheta = Math.Min(1.0, radiusMetres / surface.MeanRadius);
        double cosTheta = Math.Sqrt(Math.Max(0.0, 1.0 - (sinTheta * sinTheta)));
        int ocean = 0;
        for (int i = 0; i < samples; i++)
        {
            double phi = (2.0 * Math.PI) / samples * i;
            Double3 tangent = (east * Math.Cos(phi)) + (north * Math.Sin(phi));
            Double3 sample = ((dir * cosTheta) + (tangent * sinTheta)).Normalized;
            if (IsOcean(surface, sample))
                ocean++;
        }

        return ocean / (float)samples;
    }

    /// <summary>
    ///     Adaptive reentry music driver: while a vessel is inside the atmosphere at high speed / high heating,
    ///     the intensity (0..1) rises with air speed and entry heating; the adaptive playlist crossfades
    ///     between its calm and intense tiers. Slower = calmer; leaving the atmosphere ends the context.
    /// </summary>
    private void UpdateReentryMusic(Vessel vessel, float atmosphereDensityScale)
    {
        AirData air = vessel.AirData;
        if (!air.Valid || atmosphereDensityScale <= 0.01f)
            return;
        float density = Math.Clamp(SkyModel.DensityRatio(air.Altitude) * atmosphereDensityScale, 0f, 1f);
        if (density <= 0f)
            return; // above the atmosphere top: not a reentry

        float speed = (float)air.RelativeAirVelocity.Length;
        float speedN = Math.Clamp(speed / 6000f, 0f, 1f);
        float heatN = Math.Clamp((float)(vessel.Thermal.EntryStrength / 0.5), 0f, 1f);
        if (speedN < 0.10f && heatN < 0.10f)
            return; // slow atmospheric flight: no reentry music

        float intensity = Math.Clamp((0.7f * speedN) + (0.3f * heatN), 0f, 1f);
        _reentryMusicActive = true;
        if (intensity > _reentryMusicIntensity)
            _reentryMusicIntensity = intensity;
    }

    /// <summary>
    ///     Procedural wind rush for a vessel moving through atmosphere: intensity mainly from relative air speed
    ///     (density only trims it slightly), brightness from density. Silence when parked or outside an atmosphere.
    /// </summary>
    private void UpdateAeroWind(string memberId, Vessel vessel, MemberEngineControls set, float atmosphereDensityScale)
    {
        AirData air = vessel.AirData;
        float pressure = 0f;
        float intensity = 0f;
        if (atmosphereDensityScale > 0.01f)
        {
            // Do NOT gate on AirData.Valid: it turns false at the atmosphere model's hard 90 km ceiling
            // (density 0 -> Vacuum), which used to cut the wind off instantly at 90 km. RelativeAirVelocity is
            // still meaningful in Vacuum, so the wind fades smoothly and reaches exactly zero AT 90 km.
            double altitude = air.Altitude;
            pressure = Math.Clamp((float)SkyModel.DensityRatio(altitude) * atmosphereDensityScale, 0f, 1f);
            double speed = air.RelativeAirVelocity.Length;
            // Speed is the main driver; density only trims the loudness slightly (user: at 70–76 km a fast,
            // plasma-hot vehicle should still get a big wind roar). Full strength up to 75 km, then a smooth
            // (smoothstep) fade to exactly zero at 90 km — no abrupt cut at the atmosphere boundary.
            float altitudeFade = Math.Clamp((float)((90000.0 - altitude) / 15000.0), 0f, 1f);
            altitudeFade = altitudeFade * altitudeFade * (3f - (2f * altitudeFade));
            float densityWeight = (0.70f + (0.30f * MathF.Pow(pressure, 0.25f))) * altitudeFade;
            intensity = Math.Clamp((float)(speed / 200.0), 0f, 1f) * densityWeight;
        }

        if (intensity > 0.02f)
        {
            if (set.WindControl == 0)
            {
                int c = _engine.AcquireControl($"{memberId}:aero_wind");
                if (c == 0)
                    return;
                set.WindControl = c;
            }

            _engine.SetControl(set.WindControl, 1f, 1f, Math.Clamp(intensity, 0f, 1f), pressure);
            _engine.SetControlPosition(set.WindControl, 0f, 0f, 0f);
            if (!set.WindRunning)
            {
                set.WindRunning = true;
                _engine.StartLoop(set.WindControl, _cueAeroWind);
                if (_verbose)
                    _log($"[audio] aero wind start {memberId} intensity={intensity:F2} pressure={pressure:F2}");
            }
        }
        else if (set.WindRunning)
        {
            set.WindRunning = false;
            _engine.SetControl(set.WindControl, 1f, 1f, 0f, pressure);
            _engine.StopLoop(set.WindControl, 0.35f);
            if (_verbose)
                _log($"[audio] aero wind stop {memberId}");
        }
    }

    /// <summary>
    ///     Reactor loop driver: procedural hollow air-vibration pulses while the reactor is running.
    ///     Ready for the future reactor part module (no reactor part exists yet — call this per vessel when one lands).
    /// </summary>
    public void UpdateReactor(string memberId, bool running, float power, Double3 worldPos, Double3 cameraEye)
    {
        if (!_reactors.TryGetValue(memberId, out ReactorState? state))
        {
            state = new ReactorState();
            _reactors[memberId] = state;
        }

        bool on = running && power > 1.0e-4f;
        if (on)
        {
            if (state.Control == 0)
            {
                int c = _engine.AcquireControl($"{memberId}:reactor0");
                if (c == 0)
                    return;
                state.Control = c;
            }

            Double3 rel = worldPos - cameraEye;
            _engine.SetControl(state.Control, 1f, 1f, Math.Clamp(power, 0f, 1f), 1f);
            _engine.SetControlPosition(state.Control, (float)rel.X, (float)rel.Y, (float)rel.Z);
            if (!state.Running)
            {
                state.Running = true;
                _engine.StartLoop(state.Control, _cueReactor);
                if (_verbose)
                    _log($"[audio] reactor start {memberId} power={power:F2}");
            }
        }
        else if (state.Running)
        {
            state.Running = false;
            _engine.SetControl(state.Control, 1f, 1f, 0f, 1f);
            _engine.StopLoop(state.Control, 0.25f);
            if (_verbose)
                _log($"[audio] reactor stop {memberId}");
        }
    }

    // ── One-shot events ────────────────────────────────────────────────────────────────────

    public void PlayUiClick() => _engine.PlayOneShot(_cueUiClick, 1f);

    public void PlayStage() => _engine.PlayOneShot(_cueUiStage, 1f);

    /// <summary>VAB: a part was picked up (from the sidebar or the craft) and is now carried.</summary>
    public void PlayVabPick() => _engine.PlayOneShot(_cueVabPick, 1f);

    /// <summary>VAB: a carried part seated onto a stack node (or placed directly into an empty craft).</summary>
    public void PlayVabSnap() => _engine.PlayOneShot(_cueVabSnap, 1f);

    /// <summary>VAB: carry cancelled / part discarded into the delete zone.</summary>
    public void PlayVabCancel() => _engine.PlayOneShot(_cueVabCancel, 1f);

    public void PlayDecouple() => _engine.PlayOneShot(_cueDecouple, 1f);

    public void PlayImpact(double strength) => _engine.PlayOneShot(_cueImpact, Math.Clamp((float)strength, 0.3f, 1.5f));

    public void PlayTouchdown(double strength) => _engine.PlayOneShot(_cueTouchdown, Math.Clamp((float)strength, 0.3f, 1.5f));

    /// <summary>
    ///     Big-object splashdown: louder and heavier for faster impacts and larger hulls
    ///     (gain ≈ 0.9 at a soft 6 m/s touch-down up to 2.4 for a hard 20+ m/s impact of a big vessel).
    /// </summary>
    public void PlaySplash(double impactSpeed = 12.0, double hullRadius = 1.5)
    {
        float impact = Math.Clamp((float)(impactSpeed / 12.0), 0.8f, 2.0f);
        float size = Math.Clamp((float)(hullRadius / 1.5), 0.8f, 1.6f);
        _engine.PlayOneShot(_cueSplash, Math.Clamp(impact * size, 0.9f, 2.4f));
    }

    public void PlayDialogue(int cueIndex, int priority, bool interrupt) => _engine.PlayDialogue(cueIndex, priority, interrupt);

    private void PlayAt(int cueIndex, Double3 worldPos, Double3 cameraEye, float gain)
    {
        Double3 rel = worldPos - cameraEye;
        _engine.PlayOneShot(cueIndex, gain, 0f, (float)rel.X, (float)rel.Y, (float)rel.Z);
    }

    // ── Self-test & offline render ─────────────────────────────────────────────────────────

    /// <summary>--audio-test: arms the procedural engine loop and wind bed through the realtime path.</summary>
    public void RunSelfTest()
    {
        int control = _engine.AcquireControl("audio-test:engine0");
        if (control > 0 && _cueEngineLoop >= 0)
        {
            _engine.SetControl(control, 1f, 1f, 0.85f, 1f);
            _engine.SetControlPosition(control, 0f, 0f, 0f);
            _engine.StartLoop(control, _cueEngineLoop);
        }

        // The only continuous flight wind is the speed-driven aero_wind loop; arm it for the self-test too.
        if (_cueAeroWind >= 0)
        {
            int wind = _engine.AcquireControl("audio-test:aero_wind");
            if (wind > 0)
            {
                _engine.SetControl(wind, 1f, 1f, 0.6f, 0.8f);
                _engine.SetControlPosition(wind, 0f, 0f, 0f);
                _engine.StartLoop(wind, _cueAeroWind);
            }
        }

        _engine.PlayOneShot(_cueUiClick, 1f);
        if (_cueReactor >= 0)
        {
            int reactor = _engine.AcquireControl("audio-test:reactor0");
            if (reactor > 0)
            {
                _engine.SetControl(reactor, 1f, 1f, 0.6f, 1f);
                _engine.SetControlPosition(reactor, 0f, 0f, 0f);
                _engine.StartLoop(reactor, _cueReactor);
            }
        }

        bool pass = _cueEngineLoop >= 0 && _engine.Bank.Cues[_cueEngineLoop].CanPlay && control > 0;
        _log($"[audio-test] {(pass ? "PASS" : "FAIL")} backend={_outputLabel} cues={_engine.Bank.Cues.Count}");
    }

    /// <summary>
    ///     --audio-render &lt;wav&gt;: renders the procedural engine loop (throttle up / hold / down) offline,
    ///     without opening a window or an audio device.
    /// </summary>
    public static void RenderOfflineScript(string outputPath, float seconds, Action<string> log)
    {
        SoundBank bank = SoundBank.Load(SoundBank.FindAudioDirectory(), log);
        using AudioEngine engine = new(bank, log, openOutput: false);
        engine.Settings.Master = 1f;
        engine.Settings.Music = 0f;
        engine.Settings.Sfx = 1f;
        engine.Settings.Ambience = 0.9f;
        engine.Settings.Voice = 0f;
        engine.ApplySettings(engine.Settings);

        int cueEngine = bank.FindCue("engine_loop");
        int cueStage = bank.FindCue("ui.stage");
        int control = engine.AcquireControl("render:engine0");
        float total = MathF.Max(1f, seconds);
        int frames = (int)(total * AudioFormat.SampleRate);
        float[] output = new float[frames * 2];
        float[] block = new float[AudioFormat.BlockFrames * 2];
        double start = 0.25;
        double ramp = 0.4;
        bool started = false;
        bool stageFired = false;

        int done = 0;
        while (done < frames)
        {
            int n = Math.Min(AudioFormat.BlockFrames, frames - done);
            float t = done / (float)AudioFormat.SampleRate;
            if (!started && t >= start)
            {
                started = true;
                engine.StartLoop(control, cueEngine);
                log($"[audio-render] engine start at t={t:F2}s (cue engine_loop index={cueEngine})");
            }

            float throttle = 0f;
            if (started)
            {
                float up = Math.Clamp((float)((t - start) / ramp), 0f, 1f);
                float down = Math.Clamp((float)((total - 0.6 - t) / 0.5), 0f, 1f);
                throttle = MathF.Min(up, down);
            }

            engine.SetControl(control, 1f, 1f, throttle, 1f);
            engine.SetControlPosition(control, 0f, 0f, 0f);
            if (!stageFired && t >= start + ramp + 0.3)
            {
                stageFired = true;
                engine.PlayOneShot(cueStage, 1f);
            }

            engine.RenderOffline(block.AsSpan(0, n * 2));
            Array.Copy(block, 0, output, done * 2, n * 2);
            done += n;
        }

        WavWriter.Write(outputPath, output);
        log($"[audio-render] wrote {outputPath} ({total:F1}s, {frames} frames)");
    }

    public void Dispose() => _engine.Dispose();
}
