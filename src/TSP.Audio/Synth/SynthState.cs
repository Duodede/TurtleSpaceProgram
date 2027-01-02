namespace TSP.Audio.Synth;

/// <summary>
///     Per-voice procedural generator state. Lives in the voice slot; the audio thread calls
///     <see cref="RenderMono" /> once per block so filter / oscillator state carries across block boundaries
///     (no seams). The main thread never touches this object.
/// </summary>
public sealed class SynthState
{
    public SynthRecipe Recipe = SynthRecipe.None;

    // Recipe configuration (from the cue).
    public float ConfigPitch = 1f;
    public float BaseCutoff = 600f;
    public float Q = 0.707f;
    public NoiseColour NoiseColour = NoiseColour.Pink;
    public SynthFilterType FilterType = SynthFilterType.LowPass;

    /// <summary>True once a one-shot recipe (e.g. <see cref="SynthRecipe.IgnitionBoom" />) has finished its tail.</summary>
    public bool Finished { get; private set; }

    private NoiseGenerator _rumble, _roar, _hiss, _single, _blast;
    private Biquad _lpRumble, _bpRoar, _hpCrackle, _filter, _blastLp;
    private Biquad _pulseRing, _pulseAir;
    private Rng32 _crackleRng, _popRng, _pulseRng;
    private float _crackleEnv;
    private float _popEnv, _popPhase;
    private float _throttleSm, _pressureSm, _pitchSm, _modPhase;

    private long _elapsedFrames;
    private float _boomPhase;

    private float _pulsePhase, _pulseEnv, _pulseOscPhase, _humPhase;
    private float _triPhase1, _triPhase2;

    public void Init(SynthRecipe recipe, uint seed, float pitch, NoiseColour noise, SynthFilterType filter,
        float cutoff, float q)
    {
        Recipe = recipe;
        ConfigPitch = pitch > 0.01f ? pitch : 1f;
        NoiseColour = noise;
        FilterType = filter;
        BaseCutoff = cutoff > 0f ? cutoff : 600f;
        Q = q > 0.05f ? q : 0.707f;
        Finished = false;

        uint s = seed == 0 ? 0x1234567u : seed;
        _rumble.Init(NoiseColour.Brown, s ^ 0xA341316Cu);
        _roar.Init(NoiseColour.Pink, s ^ 0xC8013EA4u);
        _hiss.Init(NoiseColour.White, s ^ 0xAD90777Du);
        _single.Init(noise, s ^ 0x7E95761Eu);
        _blast.Init(NoiseColour.Pink, s ^ 0x68E31DA4u);
        _crackleRng = new Rng32(s ^ 0x5BD1E995u);
        _popRng = new Rng32(s ^ 0x27D4EB2Fu);
        _pulseRng = new Rng32(s ^ 0x165667B1u);

        _lpRumble.Clear();
        _bpRoar.Clear();
        _hpCrackle.Clear();
        _filter.Clear();
        _blastLp.Clear();
        _pulseRing.Clear();
        _pulseAir.Clear();

        _crackleEnv = 0f;
        _popEnv = 0f;
        _popPhase = 0f;
        _modPhase = 0f;
        _throttleSm = 0f;
        _pressureSm = 1f;
        _pitchSm = ConfigPitch;
        _elapsedFrames = 0;
        _boomPhase = 0f;
        _pulsePhase = 0.999f; // fire the first pulse immediately
        _pulseEnv = 0f;
        _pulseOscPhase = 0f;
        _humPhase = 0f;
        _triPhase1 = 0.13f;
        _triPhase2 = 0.61f;
    }

    public void RenderMono(float[] dst, int offset, int frames, float throttle, float pressure, float pitch)
    {
        if (Recipe == SynthRecipe.None)
        {
            Array.Clear(dst, offset, frames);
            return;
        }

        if (Recipe == SynthRecipe.IgnitionBoom)
        {
            RenderIgnitionBoom(dst, offset, frames);
            return;
        }

        if (Recipe == SynthRecipe.StageBolt)
        {
            // Staging fires explosive bolts: a small pyrotechnic pop rather than a mechanical switch.
            RenderStageBolt(dst, offset, frames, pitch);
            return;
        }

        if (Recipe >= SynthRecipe.UiClick)
        {
            // Mechanical one-shots (UI clicks, VAB part handling). They use the raw voice pitch (pitchJitter)
            // directly — a 90 ms click must not wait for the 50 ms smoothing ramp.
            RenderClick(dst, offset, frames, pitch);
            return;
        }

        float blockSeconds = frames / (float)AudioFormat.SampleRate;
        float throttleTarget = Math.Clamp(throttle, 0f, 1f);
        float pressureTarget = Math.Clamp(pressure, 0f, 1f);
        float pitchTarget = Math.Clamp(pitch * ConfigPitch, 0.25f, 4f);

        if (throttleTarget <= 0f)
        {
            // Zero throttle is strictly silent: a short 20 ms de-click ramp, then a hard zero.
            _throttleSm = MathF.Max(0f, _throttleSm - (blockSeconds / 0.02f));
            if (_throttleSm <= 1e-4f)
                _throttleSm = 0f;
        }
        else
        {
            _throttleSm = Smooth(_throttleSm, throttleTarget, blockSeconds, 0.09f);
        }

        _pressureSm = Smooth(_pressureSm, pressureTarget, blockSeconds, 0.25f);
        _pitchSm = Smooth(_pitchSm, pitchTarget, blockSeconds, 0.05f);

        switch (Recipe)
        {
            case SynthRecipe.EngineRocket:
                RenderEngineRocket(dst, offset, frames);
                break;
            case SynthRecipe.ReactorPulse:
                RenderReactorPulse(dst, offset, frames);
                break;
            default:
                RenderFilteredNoise(dst, offset, frames);
                break;
        }
    }

    // ── Rocket engine: heavy rumble + roar + crackle + periodic shock pops ─────────────────

    private void RenderEngineRocket(float[] dst, int offset, int frames)
    {
        float th = _throttleSm;
        if (th <= 0f)
        {
            Array.Clear(dst, offset, frames);
            return;
        }

        float pr = _pressureSm;
        float pitch = _pitchSm;

        _lpRumble.SetLowPass(MathF.Min(220f * pitch, 520f), 0.9f);
        _filter.SetBandPass(170f * pitch, 0.60f); // low-mid punch: carries the "rumble" on small speakers
        _bpRoar.SetBandPass(520f * pitch, 0.55f);
        _hpCrackle.SetHighPass(1800f * pitch, 0.7f);
        _pulseRing.SetBandPass(300f * pitch, 2.8f); // hollow air-column ring

        float modInc = 2f * MathF.PI * 11f * pitch / AudioFormat.SampleRate;
        float roarGain = 0.50f + (0.50f * pr);
        float hissGain = pr * pr;
        // Solid-borne sound survives in vacuum at a tiny fraction; in air the engine is scaled by pressure.
        float airScale = 0.02f + (0.98f * MathF.Pow(pr, 0.65f));
        // Drive sits below heavy tanh saturation so throttle changes still read as loudness changes;
        // the punch comes from the cue gain (engine_loop Gain 2.15).
        float level = th * 0.48f * airScale;
        float pulseInc = (2.6f * pitch) / AudioFormat.SampleRate;
        float triInc1 = 88f * pitch / AudioFormat.SampleRate;
        float triInc2 = 137f * pitch / AudioFormat.SampleRate;

        for (int i = 0; i < frames; i++)
        {
            float rumble = _lpRumble.Process(_rumble.Next());
            float punch = _filter.Process(_roar.Next());
            float roar = _bpRoar.Process(_single.Next());
            float hiss = _hpCrackle.Process(_hiss.Next());

            // Two detuned triangle waves: a steady "底噪" floor so random noise dips never make the
            // engine sound choppy / intermittent.
            _triPhase1 += triInc1;
            if (_triPhase1 >= 1f)
                _triPhase1 -= 1f;
            _triPhase2 += triInc2;
            if (_triPhase2 >= 1f)
                _triPhase2 -= 1f;
            float tri1 = (4f * MathF.Abs(_triPhase1 - 0.5f)) - 1f;
            float tri2 = (4f * MathF.Abs(_triPhase2 - 0.5f)) - 1f;

            // Fast crackle sparks (the "tearing" edge of a big rocket).
            _crackleEnv *= 0.992f;
            if (_crackleRng.NextUnit() < 0.0032f)
                _crackleEnv = 1f;
            hiss *= 0.25f + (0.75f * _crackleEnv);

            // Occasional shock-wave pops (sonic-boom style thumps riding on the roar).
            _popEnv *= 0.988f;
            if (_popRng.NextUnit() < 0.00016f)
                _popEnv = 0.7f + (0.3f * _popRng.NextUnit());
            _popPhase += 2f * MathF.PI * (78f + (45f * _popEnv)) * pitch / AudioFormat.SampleRate;
            if (_popPhase > 2f * MathF.PI)
                _popPhase -= 2f * MathF.PI;
            float pop = MathF.Sin(_popPhase) * _popEnv;

            // Hollow air-column pulses ("flicking a plastic tube"): rhythmic thump + resonant ring.
            _pulsePhase += pulseInc;
            if (_pulsePhase >= 1f)
            {
                _pulsePhase -= 1f;
                _pulseEnv = 0.8f + (0.2f * _pulseRng.NextUnit());
            }

            _pulseEnv *= 0.99958f; // ~50 ms hollow decay
            _pulseOscPhase += 2f * MathF.PI * 165f * (1f + (0.55f * _pulseEnv)) * pitch / AudioFormat.SampleRate;
            if (_pulseOscPhase > 2f * MathF.PI * 8f)
                _pulseOscPhase -= 2f * MathF.PI * 8f;
            float airThump = MathF.Sin(_pulseOscPhase) * _pulseEnv;
            float airRing = _pulseRing.Process(_blast.Next()) * _pulseEnv;

            _modPhase += modInc;
            if (_modPhase > 2f * MathF.PI)
                _modPhase -= 2f * MathF.PI;
            float mod = 0.82f + (0.18f * MathF.Sin(_modPhase));

            float mix = (rumble * 3.10f)
                        + (punch * 2.15f)
                        + (roar * roarGain * 1.50f)
                        + (hiss * hissGain * 0.28f)
                        + (pop * 1.40f)
                        + (airThump * 1.35f)
                        + (airRing * 2.00f)
                        + ((tri1 * 0.55f) + (tri2 * 0.35f));
            // Soft saturation inside the generator adds punch and keeps the peaks controlled.
            float y = MathF.Tanh(mix * level * mod * 1.15f) * 0.95f;
            dst[offset + i] = Math.Clamp(y, -1.2f, 1.2f);
        }
    }

    // ── Ignition boom: one-shot explosion thump + blast + crackle (1.4 s) ─────────────────

    private void RenderIgnitionBoom(float[] dst, int offset, int frames)
    {
        const float duration = 1.5f;
        float sr = AudioFormat.SampleRate;
        _blastLp.SetLowPass(1800f, 0.7f);
        _filter.SetBandPass(190f, 0.8f);
        _hpCrackle.SetHighPass(300f, 0.7f);

        long start = _elapsedFrames;
        for (int i = 0; i < frames; i++)
        {
            float t = (start + i) / sr;
            if (t >= duration)
            {
                dst[offset + i] = 0f;
                continue;
            }

            // Low sweep thump (the "boom").
            float sweep = 55f + (150f * MathF.Exp(-t / 0.045f));
            _boomPhase += 2f * MathF.PI * sweep / sr;
            if (_boomPhase > 2f * MathF.PI)
                _boomPhase -= 2f * MathF.PI;
            float thump = MathF.Sin(_boomPhase) * MathF.Exp(-t / 0.30f);

            // Mid punch + broadband blast + high crack: audible body on any speaker.
            float punch = _filter.Process(_roar.Next()) * MathF.Exp(-t / 0.16f);
            float blast = _blastLp.Process(_blast.Next()) * MathF.Exp(-t / 0.32f);
            float crackle = _hpCrackle.Process(_hiss.Next()) * MathF.Exp(-t / 0.06f);

            float y = (thump * 1.25f) + (punch * 1.65f) + (blast * 1.0f) + (crackle * 0.9f);
            dst[offset + i] = Math.Clamp(MathF.Tanh(y * 1.35f) * 0.97f, -1.2f, 1.2f);
        }

        _elapsedFrames += frames;
        if (_elapsedFrames >= duration * sr)
            Finished = true;
    }

    // ── Mechanical one-shots: modal click / clunk family (UI button, staging lever, VAB part handling) ──
    //
    // Modeled as a struck small mechanism: a low body "thock" (downward pitch sweep, analytic phase) +
    // inharmonic damped modes of the housing/latch + a short band-passed noise transient. "Echo" adds a
    // second, quieter contact (latch seating / detent) after a short gap. All evaluated directly from
    // elapsed time, so the tail stays deterministic and frees the voice when done.

    private readonly struct ClickSpec
    {
        public readonly float Duration;
        public readonly float BodyStart, BodyEnd, BodyDecay, BodyAmp;
        public readonly (float Freq, float Decay, float Amp)[] Modes;
        public readonly float NoiseFreq, NoiseQ, NoiseDecay, NoiseAmp;
        public readonly float EchoDelay, EchoGain;

        public ClickSpec(float duration, float bodyStart, float bodyEnd, float bodyDecay, float bodyAmp,
            (float Freq, float Decay, float Amp)[] modes, float noiseFreq, float noiseQ, float noiseDecay,
            float noiseAmp, float echoDelay = 0f, float echoGain = 0f)
        {
            Duration = duration;
            BodyStart = bodyStart;
            BodyEnd = bodyEnd;
            BodyDecay = bodyDecay;
            BodyAmp = bodyAmp;
            Modes = modes;
            NoiseFreq = noiseFreq;
            NoiseQ = noiseQ;
            NoiseDecay = noiseDecay;
            NoiseAmp = noiseAmp;
            EchoDelay = echoDelay;
            EchoGain = echoGain;
        }
    }

    // Small membrane/plastic push button on a control panel: tiny bright tick + a soft low "tok".
    private static readonly ClickSpec UiClickSpec = new(
        0.09f, 250f, 150f, 0.016f, 0.30f,
        [(2000f, 0.005f, 0.30f), (3200f, 0.0035f, 0.14f), (760f, 0.011f, 0.16f)],
        2400f, 1.1f, 0.004f, 0.40f);

    // Picking a part out of a socket: light hollow pop, little low body.
    private static readonly ClickSpec PartPickSpec = new(
        0.09f, 300f, 190f, 0.02f, 0.32f,
        [(830f, 0.012f, 0.28f), (1680f, 0.007f, 0.17f), (2650f, 0.004f, 0.07f)],
        2100f, 1.2f, 0.005f, 0.32f);

    // Seating a part onto a stack node: firmer, fuller clunk with a seating click right after.
    private static readonly ClickSpec PartSnapSpec = new(
        0.17f, 200f, 85f, 0.042f, 0.56f,
        [(430f, 0.028f, 0.27f), (980f, 0.017f, 0.19f), (1950f, 0.009f, 0.11f)],
        1300f, 0.9f, 0.012f, 0.32f,
        0.028f, 0.30f);

    // Cancel / discard: dull soft tok, almost no bright component.
    private static readonly ClickSpec PartCancelSpec = new(
        0.11f, 165f, 80f, 0.03f, 0.48f,
        [(305f, 0.02f, 0.18f), (610f, 0.012f, 0.07f)],
        700f, 0.7f, 0.01f, 0.16f);

    private void RenderClick(float[] dst, int offset, int frames, float pitch)
    {
        ClickSpec spec = Recipe switch
        {
            SynthRecipe.PartPick => PartPickSpec,
            SynthRecipe.PartSnap => PartSnapSpec,
            SynthRecipe.PartCancel => PartCancelSpec,
            _ => UiClickSpec,
        };

        float sr = AudioFormat.SampleRate;
        float p = Math.Clamp(pitch * ConfigPitch, 0.25f, 4f);
        _filter.SetBandPass(spec.NoiseFreq * p, spec.NoiseQ);

        long start = _elapsedFrames;
        float duration = spec.Duration;
        for (int i = 0; i < frames; i++)
        {
            float t = (start + i) / sr;
            if (t >= duration)
            {
                dst[offset + i] = 0f;
                continue;
            }

            // Broadband contact transient through the band-pass, with the optional second contact.
            float noise = _filter.Process(_hiss.Next());
            float noiseEnv = MathF.Exp(-t / spec.NoiseDecay);
            if (spec.EchoGain > 0f && t > spec.EchoDelay)
                noiseEnv += spec.EchoGain * MathF.Exp(-(t - spec.EchoDelay) / spec.NoiseDecay);
            float y = noise * noiseEnv * spec.NoiseAmp * 2.2f;

            y += ClickLayer(spec, t, p);
            if (spec.EchoGain > 0f && t > spec.EchoDelay)
                y += spec.EchoGain * ClickLayer(spec, t - spec.EchoDelay, p);

            dst[offset + i] = Math.Clamp(MathF.Tanh(y * 1.1f) * 0.95f, -1.2f, 1.2f);
        }

        _elapsedFrames += frames;
        if (_elapsedFrames >= duration * sr)
            Finished = true;
    }

    private static float ClickLayer(in ClickSpec spec, float t, float p)
    {
        // Body thock: frequency sweeps from BodyStart down to BodyEnd; phase is the analytic integral.
        float sweep = spec.BodyDecay;
        float bodyPhase = 2f * MathF.PI * ((spec.BodyEnd * t)
                                           + ((spec.BodyStart - spec.BodyEnd) * sweep * (1f - MathF.Exp(-t / sweep))));
        float y = MathF.Sin(bodyPhase * p) * MathF.Exp(-t / sweep) * spec.BodyAmp;

        // Inharmonic damped modes of the housing / latch.
        (float Freq, float Decay, float Amp)[] modes = spec.Modes;
        for (int m = 0; m < modes.Length; m++)
        {
            (float freq, float decay, float amp) = modes[m];
            y += MathF.Sin(2f * MathF.PI * freq * p * t) * MathF.Exp(-t / decay) * amp;
        }

        return y;
    }

    // ── Staging: small explosive-bolt pop (0.36 s) ─────────────────────────────────────────
    //
    // Staging blows explosive bolts / separation charges, so it is a small pyrotechnic bang rather than a
    // switch click: detonator crack (high-passed white noise, ~4 ms) + gas pressure thump (165→46 Hz sweep,
    // ~65 ms) + low-mid charge punch + brief low-passed blast body (~55 ms) + a faint metallic tinkle of the
    // bolt flange / retaining ring right after the pop. Kept quiet (cue Gain 0.75): a small "pop-boom", not
    // the full engine-ignition explosion.

    private void RenderStageBolt(float[] dst, int offset, int frames, float pitch)
    {
        const float duration = 0.36f;
        float sr = AudioFormat.SampleRate;
        float p = Math.Clamp(pitch * ConfigPitch, 0.25f, 4f);
        _filter.SetLowPass(900f * p, 0.65f);     // blast body: pink noise, low-passed
        _bpRoar.SetBandPass(220f * p, 0.7f);     // charge punch in the bolt housing
        _hpCrackle.SetHighPass(1500f * p, 0.7f); // detonator crack

        long start = _elapsedFrames;
        for (int i = 0; i < frames; i++)
        {
            float t = (start + i) / sr;
            if (t >= duration)
            {
                dst[offset + i] = 0f;
                continue;
            }

            // Gas pressure pulse: quick downward sweep, analytic phase.
            const float sweep = 0.045f;
            float bodyPhase = 2f * MathF.PI * ((46f * t)
                                               + ((165f - 46f) * sweep * (1f - MathF.Exp(-t / sweep))));
            float thump = MathF.Sin(bodyPhase * p) * MathF.Exp(-t / 0.065f);

            float punch = _bpRoar.Process(_roar.Next()) * MathF.Exp(-t / 0.035f) * 2.0f;
            float blast = _filter.Process(_blast.Next()) * MathF.Exp(-t / 0.055f) * 1.6f;
            float crack = _hpCrackle.Process(_hiss.Next()) * MathF.Exp(-t / 0.004f) * 0.9f;

            // Bolt heads / retaining ring letting go: a faint short metallic ring just after the pop.
            float tt = t - 0.03f;
            float tinkle = 0f;
            if (tt > 0f)
            {
                float ring = (MathF.Sin(2f * MathF.PI * 2350f * p * tt) * 0.55f)
                             + (MathF.Sin(2f * MathF.PI * 3480f * p * tt) * 0.30f);
                tinkle = ring * MathF.Exp(-tt / 0.012f) * 0.14f;
            }

            float y = (thump * 0.95f) + punch + blast + crack + tinkle;
            dst[offset + i] = Math.Clamp(MathF.Tanh(y * 1.15f) * 0.95f, -1.2f, 1.2f);
        }

        _elapsedFrames += frames;
        if (_elapsedFrames >= duration * sr)
            Finished = true;
    }

    // ── Reactor: rhythmic hollow air-column pulses (flicking a plastic tube) ───────────────

    private void RenderReactorPulse(float[] dst, int offset, int frames)
    {
        float th = _throttleSm;
        if (th <= 0f)
        {
            Array.Clear(dst, offset, frames);
            return;
        }

        float pitch = _pitchSm;
        float sr = AudioFormat.SampleRate;
        float phaseInc = (2.1f * pitch) / sr; // pulses per second -> phase per sample
        _pulseRing.SetBandPass(260f * pitch, 3.2f);
        _pulseAir.SetBandPass(900f * pitch, 0.8f);
        float level = th * 0.85f;
        float humInc = 2f * MathF.PI * 50f * pitch / sr;

        for (int i = 0; i < frames; i++)
        {
            _pulsePhase += phaseInc;
            if (_pulsePhase >= 1f)
            {
                _pulsePhase -= 1f;
                _pulseEnv = 0.75f + (0.25f * _pulseRng.NextUnit());
            }

            _pulseEnv *= 0.99965f; // ~60 ms hollow decay

            // Hollow thump: low sine whose pitch drops as the pulse decays.
            _pulseOscPhase += 2f * MathF.PI * 95f * (1f + (0.6f * _pulseEnv)) * pitch / sr;
            if (_pulseOscPhase > 2f * MathF.PI)
                _pulseOscPhase -= 2f * MathF.PI * MathF.Floor(_pulseOscPhase / (2f * MathF.PI));
            float pulse = MathF.Sin(_pulseOscPhase) * _pulseEnv;

            // Resonant air-column ring + steady airy hiss + faint mains hum.
            float ring = _pulseRing.Process(_roar.Next()) * _pulseEnv;
            float air = _pulseAir.Process(_single.Next()) * 0.10f;
            _humPhase += humInc;
            if (_humPhase > 2f * MathF.PI)
                _humPhase -= 2f * MathF.PI;
            float hum = MathF.Sin(_humPhase) * 0.05f;

            float mix = (pulse * 0.95f) + (ring * 1.35f) + air + hum;
            float y = MathF.Tanh(mix * level * 1.15f) * 0.90f;
            dst[offset + i] = Math.Clamp(y, -1.2f, 1.2f);
        }
    }

    // ── Filtered noise (wind / reentry / aero wind) ────────────────────────────────────────

    private void RenderFilteredNoise(float[] dst, int offset, int frames)
    {
        float th = _throttleSm;
        if (th <= 0f)
        {
            Array.Clear(dst, offset, frames);
            return;
        }

        float pr = _pressureSm;
        // Density only dims the brightness a little (0.72..1.0): thin high-altitude air still has to sound
        // like wind, not like a muffled rumble.
        float cutoff = BaseCutoff * (0.72f + (0.28f * pr)) * _pitchSm;
        switch (FilterType)
        {
            case SynthFilterType.BandPass:
                _filter.SetBandPass(cutoff, Q);
                break;
            case SynthFilterType.HighPass:
                _filter.SetHighPass(cutoff, Q);
                break;
            default:
                _filter.SetLowPass(cutoff, Q);
                break;
        }

        // Band-passed noise is narrow-band and therefore quiet; the generator normalises itself up here
        // (cues then scale with modest gains instead of needing huge ones).
        float level = th * 2.8f;
        for (int i = 0; i < frames; i++)
        {
            float s = _filter.Process(_single.Next());
            dst[offset + i] = Math.Clamp(s * level, -2f, 2f);
        }
    }

    private static float Smooth(float current, float target, float dt, float tau)
    {
        float k = 1f - MathF.Exp(-dt / tau);
        return current + ((target - current) * k);
    }
}
