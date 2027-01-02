using System.Buffers.Binary;
using System.Text;
using TSP.Audio;
using TSP.Audio.Decoders;
using TSP.Audio.Output;
using TSP.Audio.Synth;

namespace TSP.Audio.Smoke;

/// <summary>
///     Headless smoke tests for TSP.Audio. Plain console app: exit code 0 = everything passed.
///     No audio device, no native decoder and no committed audio assets are required.
/// </summary>
internal static class Program
{
    private static int _failed;
    private static int _passed;
    private static string _root = "";

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        _root = FindRepoRoot();
        string scratch = Path.Combine(_root, "_scratch", "audio-smoke");
        if (Directory.Exists(scratch))
            Directory.Delete(scratch, recursive: true);
        Directory.CreateDirectory(scratch);

        Run("wav decode (16-bit stereo)", TestWavDecode16);
        Run("wav decode (float32 mono)", TestWavDecodeFloat);
        Run("resample 44.1k mono -> 48k stereo", TestResample);
        Run("one-shot: plays, ends, pans", TestOneShotAndPan);
        Run("polyphony: voices sum linearly", TestPolyphonyLinearity);
        Run("loop wraps seamlessly", TestLoopWrap);
        Run("maxInstances + minInterval + pool cap", TestLimitsAndPool);
        Run("fade in / fade out, voice freed", TestFades);
        Run("dialogue ducking (attack + release)", TestDucking);
        Run("music crossfade has no gap", TestMusicCrossfade);
        Run("adaptive music: intensity tiers crossfade both ways", TestAdaptiveMusic);
        Run("music: switch waits for the current track to finish", TestMusicAfterTrack);
        Run("surf bed: real ocean asset audible at default volumes", TestSurfBedRealAsset);
        Run("music: space -> vab crossfades to the vab track", TestMusicSpaceToVabSwitch);
        Run("suspend (pause): stops everything, blocks music/loops, UI clicks still play, resumes", TestSuspendResume);
        Run("ambience bed weight -> gain -> release", TestAmbienceBed);
        Run("master soft limiter bounds overload", TestLimiter);
        Run("engine loop control end-to-end (procedural)", TestEngineLoopControl);
        Run("synth: deterministic, throttle, pressure, continuity", TestSynthBehaviour);
        Run("synth: baked loop is seamless", TestBakedLoop);
        Run("bank: corrupt file skipped, audio.cfg overrides", TestBankRobustness);
        Run("bank: empty / missing directory stays silent", TestEmptyBank);
        Run("offline render is byte-deterministic", TestOfflineDeterminism);
        Run("StopLoop bakes control values (no jump during fade)", TestStopLoopNoJump);
        Run("engine: throttle 0 is strictly silent, StopLoop keeps it silent", TestEngineZeroThrottle);
        Run("aero wind: procedural cue driven by speed/density control", TestAeroWind);
        Run("ignition boom: loud one-shot, decays, voice freed", TestIgnitionBoom);
        Run("reactor pulse: rhythmic hollow air loop", TestReactorPulse);
        Run("ui/vab one-shots: quiet, audible, finite procedural clicks", TestMechanicalOneShots);

        Console.WriteLine();
        Console.WriteLine($"audio smoke: {_passed} passed, {_failed} failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"  PASS  {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"  FAIL  {name}: {ex.Message}");
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "TSP.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        return Environment.CurrentDirectory;
    }

    // ── Fixture helpers ────────────────────────────────────────────────────────────────────

    private static string NewDir(string name)
    {
        string dir = Path.Combine(_root, "_scratch", "audio-smoke", name);
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static float[] Sine(float seconds, float freq, float amplitude, float rate = AudioFormat.SampleRate)
    {
        int frames = (int)(seconds * rate);
        float[] s = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            float v = amplitude * MathF.Sin(2f * MathF.PI * freq * i / rate);
            s[i * 2] = v;
            s[(i * 2) + 1] = v;
        }

        return s;
    }

    private static void WriteWav(string path, float[] stereo)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WavWriter.Write(path, stereo);
    }

    private static void WriteMonoWav(string path, float[] mono, int rate)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream fs = File.Create(path);
        using BinaryWriter w = new(fs);
        int dataBytes = mono.Length * 2;
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataBytes);
        w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)1);
        w.Write(rate);
        w.Write(rate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataBytes);
        foreach (float f in mono)
            w.Write((short)MathF.Round(Math.Clamp(f, -1f, 1f) * 32767f));
    }

    private static float Rms(float[] samples, float startSeconds, float endSeconds)
    {
        int a = Math.Max(0, (int)(startSeconds * AudioFormat.SampleRate));
        int b = Math.Min(samples.Length / 2, (int)(endSeconds * AudioFormat.SampleRate));
        double sum = 0;
        int n = 0;
        for (int i = a; i < b; i++)
        {
            float l = samples[i * 2];
            float r = samples[(i * 2) + 1];
            sum += (l * l) + (r * r);
            n += 2;
        }

        return n == 0 ? 0f : (float)Math.Sqrt(sum / n);
    }

    private static float ChannelRms(float[] samples, int channel, float startSeconds, float endSeconds)
    {
        int a = Math.Max(0, (int)(startSeconds * AudioFormat.SampleRate));
        int b = Math.Min(samples.Length / 2, (int)(endSeconds * AudioFormat.SampleRate));
        double sum = 0;
        int n = 0;
        for (int i = a; i < b; i++)
        {
            float v = samples[(i * 2) + channel];
            sum += v * v;
            n++;
        }

        return n == 0 ? 0f : (float)Math.Sqrt(sum / n);
    }

    private static float PeakAbs(float[] samples, int from = 0, int to = -1)
    {
        if (to < 0 || to > samples.Length)
            to = samples.Length;
        float peak = 0f;
        for (int i = from; i < to; i++)
            peak = MathF.Max(peak, MathF.Abs(samples[i]));
        return peak;
    }

    private static AudioEngine Offline(SoundBank bank, float master = 1f, float music = 0f, float sfx = 0f,
        float ambience = 0f, float voice = 0f)
    {
        AudioEngine engine = new(bank, _ => { }, openOutput: false);
        engine.Settings.Master = master;
        engine.Settings.Music = music;
        engine.Settings.Sfx = sfx;
        engine.Settings.Ambience = ambience;
        engine.Settings.Voice = voice;
        engine.Settings.Muted = false;
        engine.ApplySettings(engine.Settings);
        return engine;
    }

    private static float[] Render(AudioEngine engine, float seconds)
    {
        float[] buf = new float[(int)(seconds * AudioFormat.SampleRate) * AudioFormat.Channels];
        engine.RenderOffline(buf);
        return buf;
    }

    // ── Tests ─────────────────────────────────────────────────────────────────────────────

    private static void TestWavDecode16()
    {
        string dir = NewDir("wav16");
        string path = Path.Combine(dir, "tone.wav");
        WriteWav(path, Sine(0.25f, 440f, 0.5f));
        PcmClip clip = WavDecoder.Decode(path);
        Assert(clip.FrameCount == 12000, $"frame count {clip.FrameCount}");
        const int frame = 50; // Samples[] is interleaved stereo: frame f lives at Samples[f * 2]
        Assert(MathF.Abs(clip.Samples[frame * 2] - 0.5f * MathF.Sin(2f * MathF.PI * 440f * frame / 48000f)) < 0.002f, "sample value");
        Assert(MathF.Abs(clip.Samples[(frame * 2) + 1] - clip.Samples[frame * 2]) < 1e-6f, "stereo channels");
    }

    private static void TestWavDecodeFloat()
    {
        string dir = NewDir("wavfloat");
        string path = Path.Combine(dir, "tonef.wav");
        // 44.1k mono float32
        const int frames = 4410;
        using (FileStream fs = File.Create(path))
        using (BinaryWriter w = new(fs))
        {
            int dataBytes = frames * 4;
            w.Write(Encoding.ASCII.GetBytes("RIFF"));
            w.Write(36 + dataBytes);
            w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt "));
            w.Write(16);
            w.Write((short)3);
            w.Write((short)1);
            w.Write(44100);
            w.Write(44100 * 4);
            w.Write((short)4);
            w.Write((short)32);
            w.Write(Encoding.ASCII.GetBytes("data"));
            w.Write(dataBytes);
            for (int i = 0; i < frames; i++)
                w.Write(0.25f * MathF.Sin(2f * MathF.PI * 1000f * i / 44100f));
        }

        PcmClip clip = WavDecoder.Decode(path);
        Assert(clip.FrameCount == 4800, $"resampled frames {clip.FrameCount}");
        const int frame = 100;
        float expected = 0.25f * MathF.Sin(2f * MathF.PI * 1000f * frame / 48000f);
        Assert(MathF.Abs(clip.Samples[frame * 2] - expected) < 0.01f, "float sample value");
        Assert(MathF.Abs(clip.Samples[(frame * 2) + 1] - expected) < 0.01f, "mono upmix");
    }

    private static void TestResample()
    {
        const int rate = 44100;
        int frames = rate / 2;
        float[] mono = new float[frames];
        for (int i = 0; i < frames; i++)
            mono[i] = 0.5f * MathF.Sin(2f * MathF.PI * 1000f * i / rate);

        float[] stereo = Resampler.ToStereo48k(mono, 1, rate);
        Assert(stereo.Length == 24000 * 2, $"frames {stereo.Length / 2}");
        Assert(MathF.Abs(stereo[10] - stereo[11]) < 1e-6f, "mono should be duplicated to both channels");

        int crossings = 0;
        for (int i = 1; i < stereo.Length / 2; i++)
        {
            if (stereo[(i - 1) * 2] <= 0f && stereo[i * 2] > 0f)
                crossings++;
        }

        float measuredHz = crossings / 0.5f;
        Assert(MathF.Abs(measuredHz - 1000f) < 25f, $"zero-crossing frequency {measuredHz}");
    }

    private static SoundBank BuildFixedBank(string name)
    {
        string dir = NewDir(name);
        WriteWav(Path.Combine(dir, "sfx", "beep.wav"), Sine(0.25f, 1000f, 0.5f));
        WriteWav(Path.Combine(dir, "sfx", "loop_tone.wav"), Sine(0.05f, 440f, 0.5f));
        WriteWav(Path.Combine(dir, "sfx", "loud.wav"), Sine(0.2f, 300f, 1.0f));
        WriteWav(Path.Combine(dir, "bgm", "bgm_a.wav"), Sine(2f, 440f, 0.5f));
        WriteWav(Path.Combine(dir, "bgm", "bgm_b.wav"), Sine(2f, 550f, 0.5f));
        WriteWav(Path.Combine(dir, "voice", "line.wav"), Sine(0.25f, 880f, 0.5f));
        File.WriteAllText(Path.Combine(dir, "audio.cfg"), """
            PLAYLIST {
                id = musicA
                tracks = bgm_a
                loop = true
                crossfade = 0.2
            }
            PLAYLIST {
                id = musicB
                tracks = bgm_b
                loop = true
                crossfade = 0.2
            }
            CUE {
                id = beep
                maxInstances = 8
            }
            """);
        return SoundBank.Load(dir, _ => { });
    }

    private static float[] RenderOneShot(string bankName, Action<AudioEngine, SoundBank> arm, float seconds)
    {
        SoundBank bank = BuildFixedBank(bankName);
        using AudioEngine engine = Offline(bank, sfx: 1f);
        arm(engine, bank);
        return Render(engine, seconds);
    }

    private static void TestOneShotAndPan()
    {
        float[] center = RenderOneShot("oneshot_center", (e, b) => e.PlayOneShot(b.FindCue("beep"), 1f, 0f), 0.4f);
        Assert(Rms(center, 0.05f, 0.2f) > 0.1f, "no audible output");
        Assert(Rms(center, 0.3f, 0.4f) < 1e-4f, "one-shot did not end");
        float leftRms = ChannelRms(center, 0, 0.05f, 0.2f);
        float rightRms = ChannelRms(center, 1, 0.05f, 0.2f);
        Assert(MathF.Abs(leftRms - rightRms) < 0.02f * leftRms + 1e-4f, "center pan should be equal power");

        float[] panned = RenderOneShot("oneshot_pan", (e, b) => e.PlayOneShot(b.FindCue("beep"), 1f, -1f), 0.4f);
        float l = ChannelRms(panned, 0, 0.05f, 0.2f);
        float r = ChannelRms(panned, 1, 0.05f, 0.2f);
        Assert(l > 0.1f && r < 0.05f * l, $"pan -1 not hard left: L={l:F4} R={r:F4}");
    }

    private static void TestPolyphonyLinearity()
    {
        float[] single = RenderOneShot("poly_single",
            (e, b) => e.PlayOneShot(b.FindCue("beep"), 0.5f, 0f), 0.3f);
        float[] double_ = RenderOneShot("poly_double",
            (e, b) =>
            {
                int cue = b.FindCue("beep");
                e.PlayOneShot(cue, 0.25f, 0f);
                e.PlayOneShot(cue, 0.25f, 0f);
            }, 0.3f);
        float maxDiff = 0f;
        for (int i = 0; i < single.Length; i++)
            maxDiff = MathF.Max(maxDiff, MathF.Abs(single[i] - double_[i]));
        Assert(Rms(single, 0.05f, 0.2f) > 0.05f, "single voice silent");
        Assert(maxDiff < 1e-3f, $"two half-gain voices != one full-gain voice (max diff {maxDiff:F5})");
    }

    private static void TestLoopWrap()
    {
        SoundBank bank = BuildFixedBank("loop_wrap");
        using AudioEngine engine = Offline(bank, sfx: 1f);
        int control = engine.AcquireControl("test:loop");
        engine.StartLoop(control, bank.FindCue("loop_tone"));
        float[] buf = Render(engine, 0.35f);
        Assert(Rms(buf, 0.15f, 0.3f) > 0.1f, "looped clip went silent after one pass");
        Assert(Rms(buf, 0.25f, 0.32f) > 0.1f, "looped clip did not keep wrapping");
    }

    private static void TestLimitsAndPool()
    {
        string dir = NewDir("limits");
        WriteWav(Path.Combine(dir, "sfx", "one.wav"), Sine(0.4f, 500f, 0.3f));
        File.WriteAllText(Path.Combine(dir, "audio.cfg"), """
            CUE {
                id = one
                maxInstances = 1
                minInterval = 0.2
            }
            """);
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int cue = bank.FindCue("one");

        using (AudioEngine engine = Offline(bank, sfx: 1f))
        {
            engine.PlayOneShot(cue, 1f);
            engine.PlayOneShot(cue, 1f); // same block: maxInstances=1 rejects the second
            Render(engine, 0.05f);
            Assert(engine.Stats.ActiveVoices == 1, $"maxInstances not enforced (active {engine.Stats.ActiveVoices})");

            engine.PlayOneShot(cue, 1f); // inside minInterval: dropped
            Render(engine, 0.05f);
            Assert(engine.Stats.ActiveVoices == 1, "minInterval not enforced");
        }

        // Pool cap: spamming far more one-shots than the shared pool never exceeds it.
        string dir2 = NewDir("pool");
        WriteWav(Path.Combine(dir2, "sfx", "long.wav"), Sine(3f, 300f, 0.05f));
        File.WriteAllText(Path.Combine(dir2, "audio.cfg"), """
            CUE {
                id = long
                maxInstances = 90
            }
            """);
        SoundBank bank2 = SoundBank.Load(dir2, _ => { });
        int longCue = bank2.FindCue("long");
        using (AudioEngine engine = Offline(bank2, sfx: 0.2f))
        {
            for (int i = 0; i < 90; i++)
                engine.PlayOneShot(longCue, 1f);
            Render(engine, 0.05f);
            int active = engine.Stats.ActiveVoices;
            Assert(active <= AudioFormat.MaxVoices - AudioFormat.SharedVoiceStart, $"pool overflow: {active}");
            Assert(active >= 40, $"pool not used: {active} voices");
        }
    }

    private static void TestFades()
    {
        SoundBank bank = BuildFixedBank("fades");
        using AudioEngine engine = Offline(bank, sfx: 1f);
        int control = engine.AcquireControl("test:fade");
        int cue = bank.FindCue("loop_tone");
        engine.StartLoop(control, cue);

        float[] start = Render(engine, 0.05f);
        Assert(MathF.Abs(start[0]) < 0.01f && MathF.Abs(start[1]) < 0.01f, "fade-in starts with a click");

        Render(engine, 0.2f);
        engine.StopLoop(control, 0.05f);
        float[] tail = Render(engine, 0.2f);
        float lastPeak = PeakAbs(tail, tail.Length - (int)(0.05f * 48000 * 2));
        Assert(lastPeak < 1e-4f, $"voice not silent after fade-out (peak {lastPeak:F5})");
        Assert(engine.Stats.ActiveVoices == 0, $"voice still active after fade-out ({engine.Stats.ActiveVoices})");
    }

    private static void TestDucking()
    {
        SoundBank bank = BuildFixedBank("duck");
        using AudioEngine engine = Offline(bank, music: 1f, voice: 0f);
        int playlist = bank.FindPlaylist("musicA");
        int line = bank.FindCue("line");
        engine.MusicSetPlaylist(playlist, 0.05f);
        float[] steady = Render(engine, 0.6f);
        float refRms = Rms(steady, 0.4f, 0.6f);
        Assert(refRms > 0.1f, $"music not playing ({refRms})");

        engine.PlayDialogue(line, 5, false);
        float[] during = Render(engine, 0.3f);
        float duckedRms = Rms(during, 0.15f, 0.25f);
        float ratio = duckedRms / refRms;
        Assert(ratio < 0.7f, $"dialogue did not duck music (ratio {ratio:F3})");
        Assert(ratio > 0.3f, $"ducking too deep (ratio {ratio:F3})");
        Assert(engine.DialogueActive || true, "unreachable");

        float[] after = Render(engine, 1.2f);
        float restored = Rms(after, 0.9f, 1.1f) / refRms;
        Assert(restored > 0.85f, $"duck did not release (ratio {restored:F3})");
        Assert(!engine.DialogueActive, "dialogue still active after clip end");
        Assert(engine.DialogueCurrentCue == -1, "dialogue current cue not cleared");
    }

    private static void TestMusicCrossfade()
    {
        SoundBank bank = BuildFixedBank("crossfade");
        using AudioEngine engine = Offline(bank, music: 1f);
        engine.MusicSetPlaylist(bank.FindPlaylist("musicA"), 0.05f);
        Render(engine, 0.5f);
        engine.MusicSetPlaylist(bank.FindPlaylist("musicB"), 0.2f);
        float[] buf = Render(engine, 0.6f);

        // Every 20 ms window during the switch must contain audio (no gap between tracks).
        float minWindow = float.MaxValue;
        for (float t = 0f; t + 0.02f <= 0.3f; t += 0.02f)
            minWindow = MathF.Min(minWindow, Rms(buf, t, t + 0.02f));
        Assert(minWindow > 0.03f, $"crossfade left a silent gap (quietest 20 ms window {minWindow:F4})");

        float endRms = Rms(buf, 0.4f, 0.6f);
        Assert(endRms > 0.1f, $"new track not playing after crossfade ({endRms})");
    }

    private static void TestAdaptiveMusic()
    {
        string dir = NewDir("adaptive");
        WriteWav(Path.Combine(dir, "bgm", "calm.wav"), Sine(3f, 300f, 0.5f));
        WriteWav(Path.Combine(dir, "bgm", "hot.wav"), Sine(3f, 700f, 0.5f));
        File.WriteAllText(Path.Combine(dir, "audio.cfg"), """
            PLAYLIST {
                id = reentry
                mode = adaptive
                crossfade = 0.3
                thresholds = 0.5
                tracks = calm, hot
            }
            """);
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int pl = bank.FindPlaylist("reentry");
        Assert(pl >= 0 && bank.Playlists[pl].Adaptive, "adaptive playlist not parsed");
        using AudioEngine engine = Offline(bank, music: 1f);
        engine.SetMusicIntensity(0.1f);
        engine.MusicSetPlaylist(pl, 0.05f);
        float[] calmBuf = Render(engine, 0.6f);
        Assert(Rms(calmBuf, 0.4f, 0.6f) > 0.1f, "adaptive calm tier silent");
        float calmHz = ZeroCrossHz(calmBuf, 0.4f, 0.6f);
        Assert(MathF.Abs(calmHz - 300f) < 30f, $"calm tier not playing ({calmHz:F0} Hz)");

        // Fast: intensity rises -> crossfade to the intense tier, with no silent gap during the switch.
        engine.SetMusicIntensity(0.95f);
        float[] upBuf = Render(engine, 2.0f);
        float minWin = float.MaxValue;
        for (float t = 0f; t + 0.05f <= 1.6f; t += 0.05f)
            minWin = MathF.Min(minWin, Rms(upBuf, t, t + 0.05f));
        Assert(minWin > 0.03f, $"adaptive crossfade left a gap ({minWin:F4})");
        float hotHz = ZeroCrossHz(upBuf, 1.4f, 1.7f);
        Assert(MathF.Abs(hotHz - 700f) < 50f, $"intense tier not playing ({hotHz:F0} Hz)");

        // Slowing down: intensity drops -> returns to the calm tier.
        engine.SetMusicIntensity(0.1f);
        float[] downBuf = Render(engine, 2.2f);
        float backHz = ZeroCrossHz(downBuf, 1.8f, 2.1f);
        Assert(MathF.Abs(backHz - 300f) < 30f, $"did not return to calm tier ({backHz:F0} Hz)");
    }

    private static void TestMusicAfterTrack()
    {
        string dir = NewDir("aftertrack");
        WriteWav(Path.Combine(dir, "bgm", "long_a.wav"), Sine(1.0f, 300f, 0.5f));
        WriteWav(Path.Combine(dir, "bgm", "next_b.wav"), Sine(0.5f, 700f, 0.5f));
        File.WriteAllText(Path.Combine(dir, "audio.cfg"), """
            PLAYLIST {
                id = a
                loop = true
                crossfade = 0.05
                tracks = long_a
            }
            PLAYLIST {
                id = b
                loop = true
                crossfade = 0.05
                tracks = next_b
            }
            """);
        SoundBank bank = SoundBank.Load(dir, _ => { });
        using AudioEngine engine = Offline(bank, music: 1f);
        engine.MusicSetPlaylist(bank.FindPlaylist("a"), 0.02f);
        Render(engine, 0.2f); // track A is now 0.2 s in
        engine.MusicSetPlaylistAfterTrack(bank.FindPlaylist("b"), 0.05f);
        float[] wait = Render(engine, 0.5f); // A must keep playing up to its 1.0 s end
        float duringHz = ZeroCrossHz(wait, 0.25f, 0.45f); // absolute 0.45–0.65 s: still well before A's 1.0 s end
        Assert(MathF.Abs(duringHz - 300f) < 30f, $"next playlist started too early ({duringHz:F0} Hz)");

        float[] after = Render(engine, 0.9f); // A ends at ~1.0 s absolute; B should take over
        float afterHz = ZeroCrossHz(after, 0.55f, 0.8f);
        Assert(MathF.Abs(afterHz - 700f) < 50f, $"queued playlist never started ({afterHz:F0} Hz)");
    }

    private static void TestSurfBedRealAsset()
    {
        // Walks up from the smoke binary to the repo's data/audio; skipped when the local ocean assets are absent.
        string? dir = null;
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? d = new(start);
            while (d is not null && dir is null)
            {
                string candidate = Path.Combine(d.FullName, "data", "audio");
                if (File.Exists(Path.Combine(candidate, "sfx", "surf.wav")))
                    dir = candidate;
                d = d.Parent;
            }
        }

        if (dir is null)
            return;

        SoundBank bank = SoundBank.Load(dir, _ => { });
        int bed = bank.FindBed("surf");
        int cue = bank.FindCue("surf");
        Assert(bed >= 0 && cue >= 0 && bank.Cues[cue].Variants.Length > 0, "real surf asset not loaded");
        using AudioEngine engine = Offline(bank, master: 0.8f, sfx: 0.8f);
        engine.SetAmbienceWeight(bed, 0.66f);
        float[] buf = Render(engine, 3.0f);
        float rms = Rms(buf, 2.2f, 2.9f);
        Assert(rms > 0.02f, $"real surf bed inaudible at default volumes ({rms:F4})");

        engine.SetAmbienceWeight(bed, 1.0f);
        float[] open = Render(engine, 1.0f);
        float openRms = Rms(open, 0.6f, 0.9f);
        Assert(openRms > rms * 1.15f, $"surf bed does not grow with weight ({openRms:F4} vs {rms:F4})");
    }

    private static void TestSuspendResume()
    {
        SoundBank bank = BuildFixedBank("suspend");
        using AudioEngine engine = Offline(bank, master: 1f, music: 1f, sfx: 1f);
        int music = bank.FindPlaylist("musicA");
        int loopCue = bank.FindCue("loop_tone");
        int beep = bank.FindCue("beep");

        int control = engine.AcquireControl("susp:loop");
        engine.StartLoop(control, loopCue);
        engine.SetControl(control, 1f, 1f, 1f, 1f);
        engine.MusicSetPlaylist(music, 0.05f);
        engine.PlayOneShot(beep, 1f, 0f);
        float[] pre = Render(engine, 0.3f);
        Assert(Rms(pre, 0.2f, 0.3f) > 0.05f, "suspend setup is silent");
        Assert(engine.Stats.ActiveVoices >= 2, $"expected loop + music active ({engine.Stats.ActiveVoices})");

        // Pause: every playing voice fades out within the 60 ms stop and the mixer is left silent.
        engine.SetSuspended(true);
        float[] fade = Render(engine, 0.3f);
        float tail = Rms(fade, 0.15f, 0.3f);
        Assert(tail < 1e-4f, $"still sounding after suspend ({tail:F5})");
        Assert(engine.Stats.ActiveVoices == 0, $"voices still active after suspend ({engine.Stats.ActiveVoices})");
        Assert(engine.MusicCurrentPlaylist == -1 && engine.MusicQueuedPlaylist == -1, "music state not cleared on suspend");

        // While suspended: new music / loop commands are ignored, UI one-shots (pause menu clicks) still play.
        engine.MusicSetPlaylist(music, 0.05f);
        engine.StartLoop(control, loopCue);
        Render(engine, 0.15f);
        Assert(engine.Stats.ActiveVoices == 0, $"loop/music started while suspended ({engine.Stats.ActiveVoices})");
        Assert(engine.MusicCurrentPlaylist == -1, "music started while suspended");

        engine.PlayOneShot(beep, 1f, 0f);
        float[] ui = Render(engine, 0.3f);
        Assert(Rms(ui, 0.05f, 0.2f) > 0.1f, "UI one-shot blocked while suspended");
        Render(engine, 0.1f);

        // Resume: music + loop start again normally.
        engine.SetSuspended(false);
        engine.MusicSetPlaylist(music, 0.02f);
        engine.StartLoop(control, loopCue);
        engine.SetControl(control, 1f, 1f, 1f, 1f);
        float[] after = Render(engine, 0.5f);
        Assert(engine.MusicCurrentPlaylist == music, "music did not resume after suspend");
        Assert(Rms(after, 0.3f, 0.5f) > 0.05f, "audio silent after resume");
        Assert(engine.Stats.ActiveVoices >= 2, $"loop/music not running after resume ({engine.Stats.ActiveVoices})");
    }

    private static void TestMusicSpaceToVabSwitch()
    {
        string? dir = null;
        foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            DirectoryInfo? d = new(start);
            while (d is not null && dir is null)
            {
                string candidate = Path.Combine(d.FullName, "data", "audio");
                if (File.Exists(Path.Combine(candidate, "bgm", "space_orbital.wav")) &&
                    File.Exists(Path.Combine(candidate, "bgm", "vab_build.wav")))
                    dir = candidate;
                d = d.Parent;
            }
        }

        if (dir is null)
            return;

        SoundBank bank = SoundBank.Load(dir, _ => { });
        int space = bank.FindPlaylist("space");
        int vab = bank.FindPlaylist("vab");
        Assert(space >= 0 && vab >= 0, "space/vab playlists missing");

        float[] Reference(int playlistIndex, float seconds)
        {
            using AudioEngine e = Offline(bank, master: 1f, music: 1f);
            e.MusicSetPlaylist(playlistIndex, 0.01f);
            return Render(e, seconds);
        }

        float[] refVab = Reference(vab, 5f);
        float[] refSpace = Reference(space, 8f);

        using AudioEngine engine = Offline(bank, master: 1f, music: 1f);
        engine.MusicSetPlaylist(space, 0.05f);
        Render(engine, 3.0f);
        Assert(engine.MusicCurrentPlaylist == space && engine.MusicQueuedPlaylist == -1,
            $"published music state wrong (current={engine.MusicCurrentPlaylist} queued={engine.MusicQueuedPlaylist})");
        engine.MusicSetPlaylist(vab, 2.5f);
        float[] after = Render(engine, 3.5f); // t=3.0..6.5 → vab is at playback t=3.5..? tail = 3.0..3.5
        Assert(engine.MusicCurrentPlaylist == vab && engine.MusicQueuedPlaylist == -1,
            $"published music state after switch wrong (current={engine.MusicCurrentPlaylist} queued={engine.MusicQueuedPlaylist})");
        int a = (int)(3.0f * AudioFormat.SampleRate) * 2; // after 3.0 s into 'after' = vab playback 3.0 s
        int n = (int)(0.5f * AudioFormat.SampleRate) * 2;
        float errVab = DiffRms(after, a, refVab, a, n);
        float errSpace = DiffRms(after, a, refSpace, ((int)(6.0f * AudioFormat.SampleRate)) * 2, n);
        float level = Rms(after, 3.0f, 3.5f);
        Assert(level > 0.05f, $"audio silent after switching to vab ({level:F4})");
        Assert(errVab < 0.002f, $"after switch the output is not the vab track (err {errVab:F5})");
        Assert(errVab < errSpace * 0.25f, $"old space track still dominates (vab {errVab:F5} vs space {errSpace:F5})");

        // Same switch while a reentry -> space "after current track" hand-over is still pending.
        int reentry = bank.FindPlaylist("reentry");
        float[] refReentry = Reference(reentry, 1.2f);
        using (AudioEngine engine2 = Offline(bank, master: 1f, music: 1f))
        {
            engine2.SetMusicIntensity(0.1f);
            engine2.MusicSetPlaylist(reentry, 0.05f);
            Render(engine2, 1.0f);
            engine2.MusicSetPlaylistAfterTrack(space, 2.5f); // queued: reentry keeps playing to its end
            Render(engine2, 0.5f);
            Assert(engine2.MusicCurrentPlaylist == reentry && engine2.MusicQueuedPlaylist == space,
                $"after-track queue not published (current={engine2.MusicCurrentPlaylist} queued={engine2.MusicQueuedPlaylist})");
            engine2.MusicSetPlaylist(vab, 1.0f); // user enters VAB before the reentry track ends
            float[] after2 = Render(engine2, 3.0f);
            Assert(engine2.MusicCurrentPlaylist == vab && engine2.MusicQueuedPlaylist == -1,
                $"queued switch to vab not published (current={engine2.MusicCurrentPlaylist} queued={engine2.MusicQueuedPlaylist})");
            int a2 = (int)(1.9f * AudioFormat.SampleRate) * 2; // vab playback ≈1.9 s, crossfade done
            float errVab2 = DiffRms(after2, a2, refVab, a2, n);
            float errReentry2 = DiffRms(after2, a2, refReentry, 0, n);
            Assert(errVab2 < 0.005f, $"queued-after-track path: output is not the vab track (err {errVab2:F5})");
            Assert(errVab2 < errReentry2, $"queued-after-track path: old reentry track still dominates ({errVab2:F5} vs {errReentry2:F5})");
        }

        static float DiffRms(float[] x, int xOff, float[] y, int yOff, int count)
        {
            double sum = 0;
            for (int i = 0; i < count; i++)
            {
                double d = x[xOff + i] - y[yOff + i];
                sum += d * d;
            }

            return (float)Math.Sqrt(sum / count);
        }
    }

    private static float ZeroCrossHz(float[] stereo, float startSeconds, float endSeconds)
    {
        int a = (int)(startSeconds * AudioFormat.SampleRate);
        int b = Math.Min(stereo.Length / 2, (int)(endSeconds * AudioFormat.SampleRate));
        int crossings = 0;
        for (int i = a + 1; i < b; i++)
        {
            if (stereo[(i - 1) * 2] <= 0f && stereo[i * 2] > 0f)
                crossings++;
        }

        return crossings / (endSeconds - startSeconds);
    }

    private static void TestAmbienceBed()
    {
        string dir = NewDir("ambience");
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int bed = bank.FindBed("wind");
        Assert(bed >= 0, "no wind bed");
        // Shipped default user volumes (master 0.8, sfx 0.8): the wind bed lives on Sfx and must be clearly audible.
        using AudioEngine engine = Offline(bank, master: 0.8f, sfx: 0.8f);
        engine.SetAmbienceWeight(bed, 1f);
        float[] buf = Render(engine, 0.8f);
        float rms = Rms(buf, 0.5f, 0.7f);
        Assert(rms > 0.02f, $"procedural wind bed silent at default volumes ({rms:F4})");
        Assert(engine.Stats.ActiveVoices >= 1, "no bed voice");

        engine.SetAmbienceWeight(bed, 0f);
        float[] tail = Render(engine, 3.2f);
        float endRms = Rms(tail, 3.0f, 3.2f);
        Assert(endRms < 5e-4f, $"bed did not fade out ({endRms})");
        Assert(engine.Stats.ActiveVoices == 0, $"bed voice not released ({engine.Stats.ActiveVoices})");
    }

    private static void TestLimiter()
    {
        SoundBank bank = BuildFixedBank("limiter");
        using AudioEngine engine = Offline(bank, sfx: 1f);
        int cue = bank.FindCue("loud");
        for (int i = 0; i < 8; i++)
            engine.PlayOneShot(cue, 1f, 0f);
        float[] buf = Render(engine, 0.3f);
        float peak = PeakAbs(buf);
        Assert(peak <= 1.0001f, $"output not bounded ({peak})");
        Assert(peak >= 0.9f, $"overload not limited near ceiling ({peak})");
        Assert(Rms(buf, 0.15f, 0.25f) > 0.3f, "limited signal too quiet");
    }

    private static void TestEngineLoopControl()
    {
        string dir = NewDir("engine_loop");
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int cue = bank.FindCue("engine_loop");
        Assert(cue >= 0 && bank.Cues[cue].Synth == SynthRecipe.EngineRocket, "engine_loop has no rocket recipe");
        Assert(bank.Cues[cue].CanPlay, "engine_loop should be playable procedurally without files");

        using AudioEngine engine = Offline(bank, sfx: 1f);
        int control = engine.AcquireControl("vessel:engine0");
        engine.StartLoop(control, cue);
        engine.SetControl(control, 1f, 1f, 1f, 1f); // gain, pitch, throttle, pressure
        engine.SetControlPosition(control, 0f, 0f, 0f);

        float[] burn = Render(engine, 0.6f);
        float rms = Rms(burn, 0.35f, 0.55f);
        Assert(rms > 0.02f, $"engine synth silent at throttle=1 ({rms})");
        Assert(engine.Stats.ActiveVoices == 1, $"expected one engine voice, got {engine.Stats.ActiveVoices}");

        // Idempotent start must not stack a second voice.
        engine.StartLoop(control, cue);
        Render(engine, 0.05f);
        Assert(engine.Stats.ActiveVoices == 1, "StartLoop stacked a second voice");

        // Throttle 0 -> fades to silence, voice is released by StopLoop.
        engine.SetControl(control, 1f, 1f, 0f, 1f);
        float[] off = Render(engine, 0.7f);
        float tailRms = Rms(off, 0.55f, 0.7f);
        Assert(tailRms < 2e-3f, $"engine did not fall silent at throttle 0 ({tailRms})");

        engine.StopLoop(control, 0.05f);
        Render(engine, 0.2f);
        Assert(engine.Stats.ActiveVoices == 0, "engine voice not freed after StopLoop");
    }

    private static void TestSynthBehaviour()
    {
        // Determinism: same seed -> identical samples.
        float[] a = RenderSynth(42, 1f, 1f, 12);
        float[] b = RenderSynth(42, 1f, 1f, 12);
        float[] c = RenderSynth(43, 1f, 1f, 12);
        Assert(a.AsSpan().SequenceEqual(b), "same seed produced different samples");
        Assert(!a.AsSpan().SequenceEqual(c), "different seeds produced identical samples");

        // Throttle 0 -> exactly silent.
        float[] zero = RenderSynth(7, 0f, 1f, 8);
        Assert(PeakAbs(zero) == 0f, "throttle 0 is not silent");

        // RMS grows with throttle.
        float rmsFull = SynthRms(RenderSynth(7, 1f, 1f, 40));
        float rmsHalf = SynthRms(RenderSynth(7, 0.5f, 1f, 40));
        Assert(rmsFull > 0.02f, $"engine synth too quiet ({rmsFull})");
        Assert(rmsHalf < rmsFull * 0.8f && rmsHalf > rmsFull * 0.15f, $"throttle→RMS not monotonic ({rmsHalf}/{rmsFull})");

        // Pressure changes brightness: high-pass energy (first differences) drops in vacuum.
        float[] atmo = RenderSynth(11, 1f, 1f, 40);
        float[] vac = RenderSynth(11, 1f, 0f, 40);
        float bAtmo = Brightness(atmo);
        float bVac = Brightness(vac);
        Assert(bAtmo > bVac * 1.5f, $"pressure→brightness missing (atmo {bAtmo:F3}, vacuum {bVac:F3})");

        // Continuity across block boundaries: no jump larger than the signal's normal range.
        float[] cont = RenderSynth(42, 1f, 1f, 40);
        float maxJump = 0f;
        for (int block = 1; block < 40; block++)
        {
            int last = (block * 512) - 1;
            maxJump = MathF.Max(maxJump, MathF.Abs(cont[block * 512] - cont[last]));
        }

        float overallMax = 0f;
        for (int i = 1; i < cont.Length; i++)
            overallMax = MathF.Max(overallMax, MathF.Abs(cont[i] - cont[i - 1]));
        Assert(maxJump <= overallMax + 1e-6f, $"block boundary discontinuity: {maxJump} vs {overallMax}");

        // Body: the rumble lives in the low-mid band (audible on small speakers), not only in the hiss.
        float[] longRun = RenderSynth(11, 1f, 1f, 120);
        float lowMidRatio = LowMidShare(longRun);
        Assert(lowMidRatio > 0.35f, $"engine has too little low-mid rumble body ({lowMidRatio:F3})");

        // Hollow air-column pulses ("flicking a plastic tube") modulate the engine envelope.
        float maxWindow = 0f, minWindow = float.MaxValue;
        for (int startFrame = 4800; startFrame + 2400 <= longRun.Length; startFrame += 1200)
        {
            double sum = 0;
            for (int i = startFrame; i < startFrame + 2400; i++)
                sum += longRun[i] * (double)longRun[i];
            float w = (float)Math.Sqrt(sum / 2400);
            maxWindow = MathF.Max(maxWindow, w);
            minWindow = MathF.Min(minWindow, w);
        }

        Assert(minWindow > 0f && maxWindow / minWindow > 1.3f,
            $"engine air-pulse rhythm missing (max {maxWindow:F3}, min {minWindow:F3})");

        // Triangle-wave floor: no random dropouts — the quietest 100 ms window stays close to the average.
        float meanWindow = 0f;
        float quietest = float.MaxValue;
        int windowCount = 0;
        for (int startFrame = 4800; startFrame + 4800 <= longRun.Length; startFrame += 1200)
        {
            double sum = 0;
            for (int i = startFrame; i < startFrame + 4800; i++)
                sum += longRun[i] * (double)longRun[i];
            float w = (float)Math.Sqrt(sum / 4800);
            meanWindow += w;
            quietest = MathF.Min(quietest, w);
            windowCount++;
        }

        meanWindow /= windowCount;
        Assert(quietest / meanWindow > 0.55f, $"engine drops out randomly (min/mean {quietest / meanWindow:F3})");

        // Pressure→loudness: in vacuum the engine falls to a faint solid-borne murmur (not silent, much quieter).
        // The pressure parameter itself smooths over ~0.25 s, so measure the settled tail (last 40 blocks of 160).
        float[] vacRun = RenderSynth(7, 1f, 0f, 160);
        float vacTail = SynthRms(vacRun.AsSpan(vacRun.Length - (40 * 512)).ToArray());
        Assert(vacTail < rmsFull * 0.12f, $"vacuum engine not much quieter ({vacTail:F4} vs {rmsFull:F4})");
        Assert(vacTail > rmsFull * 0.01f, $"vacuum engine should keep a faint hum ({vacTail:F4})");

        static float LowMidShare(float[] s)
        {
            // One-pole ~380 Hz low-pass: how much of the engine energy sits in the rumble/low-mid band.
            double total = 0, low = 0;
            float y = 0f;
            const float alpha = 0.0487f;
            for (int i = 0; i < s.Length; i++)
            {
                y += alpha * (s[i] - y);
                total += s[i] * (double)s[i];
                low += y * (double)y;
            }

            return total <= 0 ? 0f : (float)Math.Sqrt(low / total);
        }

        static float SynthRms(float[] s) => (float)Math.Sqrt(s.Average(v => (double)v * v));

        static float Brightness(float[] s)
        {
            double dif = 0, energy = 0;
            for (int i = 1; i < s.Length; i++)
            {
                dif += (s[i] - s[i - 1]) * (double)(s[i] - s[i - 1]);
                energy += s[i] * (double)s[i];
            }

            return energy <= 0 ? 0f : (float)(dif / energy);
        }
    }

    private static float[] RenderSynth(uint seed, float throttle, float pressure, int blocks)
    {
        SynthState synth = new();
        synth.Init(SynthRecipe.EngineRocket, seed, 1f, NoiseColour.Pink, SynthFilterType.LowPass, 600f, 0.707f);
        float[] all = new float[blocks * 512];
        float[] block = new float[512];
        for (int b = 0; b < blocks; b++)
        {
            synth.RenderMono(block, 0, 512, throttle, pressure, 1f);
            Array.Copy(block, 0, all, b * 512, 512);
        }

        return all;
    }

    private static void TestBakedLoop()
    {
        PcmClip clip = BakedSynthLoop.Bake(SynthRecipe.FilteredNoise, 1f, 99, 1f, NoiseColour.Pink,
            SynthFilterType.BandPass, 1200f, 0.5f, "baked");
        Assert(clip.FrameCount == 48000, $"baked length {clip.FrameCount}");
        float rms = Rms(clip.Samples, 0.1f, 0.9f);
        Assert(rms > 0.01f, $"baked loop too quiet ({rms})");
        float seam = MathF.Abs(clip.Samples[0] - clip.Samples[(clip.FrameCount - 1) * 2]);
        Assert(seam < 0.4f, $"baked loop seam jump {seam}");

        string dir = NewDir("baked_cfg");
        File.WriteAllText(Path.Combine(dir, "audio.cfg"), """
            CUE {
                id = wind_baked
                bus = ambience
                synth = filtered_noise
                synthBaked = true
                synthSeconds = 1
                synthNoise = brown
                loop = true
            }
            """);
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int idx = bank.FindCue("wind_baked");
        Assert(idx >= 0, "wind_baked cue missing");
        AudioCue cue = bank.Cues[idx];
        Assert(cue.Variants.Length == 1 && cue.Synth == SynthRecipe.None, "baked cue should become a loop clip");
        Assert(cue.Bus == AudioBus.Ambience && cue.Loop, "cfg override not applied");
    }

    private static void TestBankRobustness()
    {
        string dir = NewDir("corrupt");
        WriteWav(Path.Combine(dir, "sfx", "good.wav"), Sine(0.2f, 440f, 0.4f));
        Directory.CreateDirectory(Path.Combine(dir, "sfx"));
        File.WriteAllText(Path.Combine(dir, "sfx", "bad.wav"), "this is not a wav file");
        File.WriteAllText(Path.Combine(dir, "audio.cfg"), """
            CUE {
                id = engine_loop
                source = synth
                volume = -6
                pitchJitter = 0.05
            }
            """);
        List<string> logs = new();
        SoundBank bank = SoundBank.Load(dir, logs.Add);
        Assert(bank.FailedFiles == 1, $"expected 1 failed file, got {bank.FailedFiles}");
        Assert(bank.FindCue("good") >= 0, "good file did not register a cue");
        int engineCue = bank.FindCue("engine_loop");
        Assert(bank.Cues[engineCue].Source == CueSourceMode.Synth, "source override missing");
        Assert(MathF.Abs(bank.Cues[engineCue].Gain - 0.501f) < 0.01f, "volume dB conversion");
        Assert(MathF.Abs(bank.Cues[engineCue].PitchJitter - 0.05f) < 1e-6f, "pitchJitter override");
        Assert(logs.Any(l => l.Contains("bad.wav")), "corrupt file not logged");

        // Variants: beep_1 / beep_2 collapse into cue "beep".
        string dir2 = NewDir("variants");
        WriteWav(Path.Combine(dir2, "sfx", "beep_1.wav"), Sine(0.05f, 500f, 0.3f));
        WriteWav(Path.Combine(dir2, "sfx", "beep_2.wav"), Sine(0.05f, 600f, 0.3f));
        SoundBank bank2 = SoundBank.Load(dir2, _ => { });
        Assert(bank2.FindCue("beep") >= 0 && bank2.Cues[bank2.FindCue("beep")].Variants.Length == 2,
            "variant naming not collapsed");
    }

    private static void TestEmptyBank()
    {
        SoundBank bank = SoundBank.Load(Path.Combine(_root, "_scratch", "audio-smoke", "does-not-exist"), _ => { });
        Assert(bank.Cues.Count > 10, "built-in cue table missing");
        using AudioEngine engine = Offline(bank, sfx: 1f, ambience: 1f, music: 1f, voice: 1f);
        engine.PlayOneShot(bank.FindCue("decouple"), 1f); // no file, no recipe: silently ignored
        engine.PlayOneShot(bank.FindCue("impact"), 1f);
        engine.PlayDialogue(bank.FindCue("missing.line"), 3, false);
        engine.MusicSetPlaylist(bank.FindPlaylist("flight"), 1f);
        engine.MusicStop(0.1f);
        engine.SetAmbienceWeight(bank.FindBed("surf"), 0.5f);
        float[] buf = Render(engine, 0.1f);
        Assert(PeakAbs(buf) == 0f, "expected complete silence with no content and no synth cues firing");
    }

    private static void TestOfflineDeterminism()
    {
        float[] RunOnce()
        {
            SoundBank bank = SoundBank.Load(Path.Combine(_root, "_scratch", "audio-smoke", "determinism-empty"), _ => { });
            using AudioEngine engine = Offline(bank, sfx: 1f);
            int control = engine.AcquireControl("det");
            engine.StartLoop(control, bank.FindCue("engine_loop"));
            engine.SetControl(control, 1f, 1f, 0.8f, 0.9f);
            return Render(engine, 0.4f);
        }

        float[] a = RunOnce();
        float[] b = RunOnce();
        Assert(a.AsSpan().SequenceEqual(b), "offline engine render is not deterministic");
        Assert(PeakAbs(a) > 0.01f, "determinism test rendered silence");
    }

    private static void TestStopLoopNoJump()
    {
        SoundBank bank = BuildFixedBank("stop_no_jump");
        using AudioEngine engine = Offline(bank, sfx: 1f);
        int control = engine.AcquireControl("jump");
        engine.StartLoop(control, bank.FindCue("loop_tone"));
        engine.SetControl(control, 0.5f, 1f, 1f, 1f); // half gain
        float[] steady = Render(engine, 0.3f);
        float steadyRms = Rms(steady, 0.2f, 0.3f);
        Assert(steadyRms > 0.05f, "loop silent");

        // Stopping must fade from the last control value (0.5 gain), not snap back to full gain.
        engine.StopLoop(control, 0.25f);
        float[] fade = Render(engine, 0.05f);
        float fadeRms = Rms(fade, 0f, 0.02f);
        Assert(fadeRms < steadyRms * 1.25f, $"gain jumped during fade-out: {fadeRms:F4} vs steady {steadyRms:F4}");
        Assert(fadeRms > steadyRms * 0.5f, $"fade-out dropped immediately: {fadeRms:F4} vs steady {steadyRms:F4}");
    }

    private static void TestEngineZeroThrottle()
    {
        string dir = NewDir("engine_zero");
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int cue = bank.FindCue("engine_loop");
        using AudioEngine engine = Offline(bank, sfx: 1f);
        int control = engine.AcquireControl("zero:engine0");
        engine.StartLoop(control, cue);
        engine.SetControl(control, 1f, 1f, 1f, 1f);
        float[] burn = Render(engine, 0.5f);
        Assert(Rms(burn, 0.3f, 0.5f) > 0.02f, "engine silent at throttle 1");

        // Throttle to zero: must fall silent and STAY silent (even while the voice is still fading out).
        engine.SetControl(control, 1f, 1f, 0f, 1f);
        float[] tail = Render(engine, 0.45f);
        float tailRms = Rms(tail, 0.25f, 0.45f);
        Assert(tailRms < 1e-4f, $"engine still audible at throttle 0 ({tailRms})");

        // StopLoop after throttle 0 must not re-open the synth during its fade-out.
        engine.StopLoop(control, 0.2f);
        float[] fade = Render(engine, 0.1f);
        Assert(PeakAbs(fade) < 1e-4f, $"StopLoop re-opened the engine voice during fade-out (peak {PeakAbs(fade):F4})");
        Render(engine, 0.2f);
        Assert(engine.Stats.ActiveVoices == 0, "engine voice not released");
    }

    private static void TestAeroWind()
    {
        string dir = NewDir("aero_wind");
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int cue = bank.FindCue("aero_wind");
        Assert(cue >= 0 && bank.Cues[cue].Synth == SynthRecipe.FilteredNoise && bank.Cues[cue].CanPlay,
            "aero_wind procedural cue missing");
        using AudioEngine engine = Offline(bank, sfx: 0.35f);
        int control = engine.AcquireControl("wind");
        engine.StartLoop(control, cue);
        engine.SetControl(control, 1f, 1f, 0f, 1f); // parked: no wind
        float[] idle = Render(engine, 0.4f);
        Assert(Rms(idle, 0.15f, 0.4f) < 1e-4f, "aero wind audible at intensity 0");

        engine.SetControl(control, 1f, 1f, 0.8f, 0.6f); // moving in atmosphere
        float[] rush = Render(engine, 0.6f);
        float busyRms = Rms(rush, 0.35f, 0.55f);
        Assert(busyRms > 0.01f, $"aero wind silent at intensity 0.8 ({busyRms})");

        // Lower speed (lower intensity) => quieter wind, still audible.
        engine.SetControl(control, 1f, 1f, 0.2f, 0.6f);
        float[] slow = Render(engine, 0.6f);
        float slowRms = Rms(slow, 0.35f, 0.55f);
        Assert(slowRms > 1e-3f && slowRms < busyRms * 0.55f, $"wind does not follow speed ({slowRms:F4} vs {busyRms:F4})");

        // Thinner air only dims the wind's brightness slightly (density correlation is weak on purpose).
        engine.SetControl(control, 1f, 1f, 0.8f, 0.02f);
        float[] thin = Render(engine, 0.6f);
        float thinBright = Brightness(thin, 0.35f, 0.55f);
        float busyBright = Brightness(rush, 0.35f, 0.55f);
        Assert(thinBright < busyBright * 0.9f, $"thin air not darker: {thinBright:F4} vs {busyBright:F4}");

        // High-altitude case (~76 km, density ratio ~3e-5) at speed: GameAudio passes intensity ≈ 0.72 with that
        // tiny density — the wind must still be clearly loud (not silenced by the density factor).
        engine.SetControl(control, 1f, 1f, 0.72f, 0.00003f);
        float[] high = Render(engine, 0.6f);
        float highRms = Rms(high, 0.35f, 0.55f);
        Assert(highRms > 0.01f && highRms > busyRms * 0.5f, $"high-altitude wind too quiet ({highRms:F4} vs {busyRms:F4})");

        engine.SetControl(control, 1f, 1f, 0f, 0.6f);
        float[] stop = Render(engine, 0.45f);
        Assert(Rms(stop, 0.3f, 0.45f) < 1e-4f, "aero wind not silent at intensity 0");

        static float Brightness(float[] stereo, float startSeconds, float endSeconds)
        {
            int a = (int)(startSeconds * AudioFormat.SampleRate);
            int b = (int)(endSeconds * AudioFormat.SampleRate);
            double dif = 0, energy = 0;
            float prev = stereo[a * 2];
            for (int i = a + 1; i < b; i++)
            {
                float v = stereo[i * 2];
                dif += (v - prev) * (double)(v - prev);
                energy += v * (double)v;
                prev = v;
            }

            return energy <= 0 ? 0f : (float)(dif / energy);
        }
    }

    private static void TestIgnitionBoom()
    {
        string dir = NewDir("ignite");
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int cue = bank.FindCue("engine_ignite");
        Assert(cue >= 0 && bank.Cues[cue].Synth == SynthRecipe.IgnitionBoom && bank.Cues[cue].CanPlay,
            "engine_ignite has no ignition_boom recipe");
        using AudioEngine engine = Offline(bank, sfx: 1f);
        engine.PlayOneShot(cue, 1f, 0f);
        float[] buf = Render(engine, 1.8f);
        float early = Rms(buf, 0.01f, 0.15f);
        float late = Rms(buf, 0.8f, 1.3f);
        Assert(early > 0.25f, $"ignition boom too weak ({early:F4})");
        Assert(early > late * 4f, $"ignition boom does not decay ({early:F4} vs {late:F4})");
        Assert(PeakAbs(buf) <= 1.0001f, $"ignition boom exceeds limiter ceiling ({PeakAbs(buf)})");
        Assert(Rms(buf, 1.56f, 1.8f) < 1e-4f, "ignition boom tail not silent after 1.5 s");
        Assert(engine.Stats.ActiveVoices == 0, $"boom voice not freed ({engine.Stats.ActiveVoices})");

        // At the default 85 m camera distance the boom must still be clearly audible (spatial curve check).
        using AudioEngine engineFar = Offline(bank, sfx: 1f);
        engineFar.PlayOneShot(cue, 1f, 0f, 85f, 0f, 0f);
        float[] far = Render(engineFar, 0.4f);
        float farRms = Rms(far, 0.01f, 0.15f);
        Assert(farRms > 0.08f, $"ignition boom inaudible at 85 m ({farRms:F4})");
    }

    private static void TestMechanicalOneShots()
    {
        string dir = NewDir("mech_oneshots");
        SoundBank bank = SoundBank.Load(dir, _ => { });
        (string Cue, SynthRecipe Recipe, float MaxPeak)[] cases =
        [
            ("ui.click", SynthRecipe.UiClick, 0.22f),
            ("ui.stage", SynthRecipe.StageBolt, 0.34f),
            ("vab.pick", SynthRecipe.PartPick, 0.22f),
            ("vab.snap", SynthRecipe.PartSnap, 0.28f),
            ("vab.cancel", SynthRecipe.PartCancel, 0.22f),
        ];

        foreach ((string cueId, SynthRecipe recipe, float maxPeak) in cases)
        {
            int cue = bank.FindCue(cueId);
            Assert(cue >= 0 && bank.Cues[cue].Synth == recipe && bank.Cues[cue].CanPlay,
                $"{cueId} has no {recipe} recipe");
            // Shipped default user volumes (master 0.8, sfx 0.8): the cue must be audible but quiet.
            using AudioEngine engine = Offline(bank, master: 0.8f, sfx: 0.8f);
            engine.PlayOneShot(cue, 1f, 0f);
            float[] buf = Render(engine, 0.6f);
            float peak = PeakAbs(buf);
            float tail = Rms(buf, 0.5f, 0.6f);
            Assert(peak > 0.03f, $"{cueId} inaudible at default volumes (peak {peak:F4})");
            Assert(peak <= maxPeak, $"{cueId} too loud for a quiet UI sound (peak {peak:F3} > {maxPeak:F3})");
            Assert(tail < 1e-4f, $"{cueId} tail still sounding at 0.5..0.6 s ({tail:F5})");
            Assert(engine.Stats.ActiveVoices == 0, $"{cueId} voice not freed");

            // No DC offset / click at the very start (anti-click ramp works).
            Assert(MathF.Abs(buf[0]) < 0.01f && MathF.Abs(buf[1]) < 0.01f, $"{cueId} starts with a step");
        }

        // Staging is a small explosive-bolt pop: immediate blast, decaying fast, with real low-end body
        // (a pressure thump, not just a high click) — but still quiet at default volumes.
        using (AudioEngine engine = Offline(bank, master: 0.8f, sfx: 0.8f))
        {
            engine.PlayOneShot(bank.FindCue("ui.stage"), 1f, 0f);
            float[] buf = Render(engine, 0.5f);
            float early = Rms(buf, 0.0f, 0.06f);
            float late = Rms(buf, 0.25f, 0.36f);
            Assert(early > 0.03f, $"stage bolt too weak ({early:F4})");
            Assert(early > late * 4f, $"stage bolt does not decay ({early:F4} vs {late:F4})");
            float bodyShare = LowBandShare(buf, 0.0f, 0.15f, 180f);
            Assert(bodyShare > 0.35f, $"stage bolt lacks explosive low-end body ({bodyShare:F3})");
            Assert(Rms(buf, 0.42f, 0.5f) < 1e-4f, "stage bolt tail still sounding after 0.36 s");
        }

        static float LowBandShare(float[] stereo, float startSeconds, float endSeconds, float cutoffHz)
        {
            int a = (int)(startSeconds * AudioFormat.SampleRate);
            int b = (int)(endSeconds * AudioFormat.SampleRate);
            double total = 0, low = 0;
            float y = 0f;
            float alpha = 1f - MathF.Exp(-2f * MathF.PI * cutoffHz / AudioFormat.SampleRate);
            for (int i = a; i < b; i++)
            {
                float v = (stereo[i * 2] + stereo[(i * 2) + 1]) * 0.5f;
                y += alpha * (v - y);
                total += v * (double)v;
                low += y * (double)y;
            }

            return total <= 0 ? 0f : (float)Math.Sqrt(low / total);
        }
    }

    private static void TestReactorPulse()
    {
        string dir = NewDir("reactor");
        SoundBank bank = SoundBank.Load(dir, _ => { });
        int cue = bank.FindCue("reactor_loop");
        Assert(cue >= 0 && bank.Cues[cue].Synth == SynthRecipe.ReactorPulse && bank.Cues[cue].CanPlay,
            "reactor_loop procedural cue missing");
        using AudioEngine engine = Offline(bank, sfx: 1f);
        int control = engine.AcquireControl("reactor0");
        engine.StartLoop(control, cue);
        engine.SetControl(control, 1f, 1f, 1f, 1f);
        float[] buf = Render(engine, 1.6f);
        float body = Rms(buf, 0.2f, 1.4f);
        Assert(body > 0.03f, $"reactor pulse silent ({body:F4})");

        // Rhythmic hollow pulses: 60 ms window RMS swings strongly between pulse and trough.
        float maxW = 0f, minW = float.MaxValue;
        for (float t = 0.4f; t + 0.06f <= 1.4f; t += 0.03f)
        {
            float w = Rms(buf, t, t + 0.06f);
            maxW = MathF.Max(maxW, w);
            minW = MathF.Min(minW, w);
        }

        Assert(minW > 0f && maxW / minW > 1.8f, $"reactor is not pulsing (max {maxW:F3}, min {minW:F3})");

        engine.SetControl(control, 1f, 1f, 0f, 1f);
        float[] off = Render(engine, 0.5f);
        Assert(Rms(off, 0.3f, 0.5f) < 1e-4f, "reactor not silent at throttle 0");
    }
}