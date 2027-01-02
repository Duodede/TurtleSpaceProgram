using System.Globalization;
using System.Text;
using TSP.Audio.Decoders;
using TSP.Audio.Synth;

namespace TSP.Audio;

/// <summary>
///     Everything the audio engine knows about content: cue definitions (built-in defaults + audio.cfg +
///     files discovered under data/audio/{bgm,sfx,ambience,voice}), playlists and ambience beds.
///     Loaded once on the main thread at startup; the audio thread only reads the result.
/// </summary>
public sealed class SoundBank
{
    private readonly List<AudioCue> _cues = new();
    private readonly Dictionary<string, AudioCue> _byId = new(StringComparer.Ordinal);
    private readonly List<Playlist> _playlists = new();
    private readonly List<AmbienceBed> _beds = new();

    public IReadOnlyList<AudioCue> Cues => _cues;
    public IReadOnlyList<Playlist> Playlists => _playlists;
    public IReadOnlyList<AmbienceBed> Beds => _beds;

    public int LoadedClips { get; private set; }
    public int FailedFiles { get; private set; }
    public long PcmBytes { get; private set; }
    public string? Directory { get; private set; }

    private static readonly string[] SupportedExtensions = [".wav", ".ogg", ".mp3", ".flac"];

    /// <summary>Locate data/audio: TSP_AUDIO_DIR first, then walk up from the program / current directory.</summary>
    public static string? FindAudioDirectory()
    {
        string? env = Environment.GetEnvironmentVariable("TSP_AUDIO_DIR");
        if (!string.IsNullOrWhiteSpace(env))
            return System.IO.Directory.Exists(env) ? Path.GetFullPath(env) : null;

        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? dir = new(start);
            for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "data", "audio");
                if (System.IO.Directory.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    public static SoundBank Load(string? audioDir, Action<string> log)
    {
        SoundBank bank = new();
        bank.AddBuiltIns();
        bank.Directory = audioDir;

        if (audioDir is null || !System.IO.Directory.Exists(audioDir))
        {
            log($"[audio] no audio directory found (data/audio / TSP_AUDIO_DIR); {bank._cues.Count} cues, " +
                "procedural recipes active, file-backed cues silent");
            bank.BakeLoops(log);
            bank.FinalizeIndices();
            return bank;
        }

        string cfgPath = Path.Combine(audioDir, "audio.cfg");
        if (File.Exists(cfgPath))
        {
            try
            {
                bank.ParseConfig(File.ReadAllText(cfgPath), log);
            }
            catch (Exception ex)
            {
                log($"[audio] audio.cfg parse failed: {ex.Message}");
            }
        }

        foreach ((string folder, AudioBus bus) in new[]
                 {
                     ("bgm", AudioBus.Music), ("sfx", AudioBus.Sfx),
                     ("ambience", AudioBus.Ambience), ("voice", AudioBus.Voice),
                 })
        {
            string path = Path.Combine(audioDir, folder);
            if (!System.IO.Directory.Exists(path))
                continue;

            string[] files = System.IO.Directory.GetFiles(path);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (Array.IndexOf(SupportedExtensions, ext) < 0)
                    continue;

                string stem = Path.GetFileNameWithoutExtension(file);
                string id = StripVariantSuffix(stem);

                try
                {
                    PcmClip clip = ext == ".wav" ? WavDecoder.Decode(file) : SdlDecoder.Decode(file);
                    AudioCue cue = bank.GetOrCreate(id, bus);
                    if (cue.Bus != bus)
                        cue.Bus = bus;
                    List<PcmClip> variants = new(cue.Variants) { clip };
                    cue.Variants = variants.ToArray();
                    bank.LoadedClips++;
                    bank.PcmBytes += clip.Samples.Length * sizeof(float);
                }
                catch (Exception ex)
                {
                    bank.FailedFiles++;
                    log($"[audio] failed to load '{file}': {ex.Message}");
                }
            }
        }

        bank.BakeLoops(log);
        bank.FinalizeIndices();
        return bank;
    }

    public int FindCue(string id) => _byId.TryGetValue(id, out AudioCue? cue) ? cue.Index : -1;

    public int FindPlaylist(string id)
    {
        for (int i = 0; i < _playlists.Count; i++)
        {
            if (string.Equals(_playlists[i].Id, id, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    public int FindBed(string id)
    {
        for (int i = 0; i < _beds.Count; i++)
        {
            if (string.Equals(_beds[i].Id, id, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    public int FindBedByCue(string cueId)
    {
        for (int i = 0; i < _beds.Count; i++)
        {
            if (string.Equals(_beds[i].Cue, cueId, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private void BakeLoops(Action<string> log)
    {
        foreach (AudioCue cue in _cues)
        {
            if (!cue.SynthBaked || cue.Synth == SynthRecipe.None)
                continue;
            if (cue.Source == CueSourceMode.Auto && cue.Variants.Length > 0)
                continue;

            try
            {
                PcmClip clip = BakedSynthLoop.Bake(cue.Synth, cue.SynthSeconds, StableSeed(cue.Id), cue.SynthPitch,
                    cue.SynthNoise, cue.SynthFilter, cue.SynthCutoff, cue.SynthQ, cue.Id);
                cue.Variants = [clip];
                cue.Synth = SynthRecipe.None; // baked: play as an ordinary loop clip
                LoadedClips++;
                PcmBytes += clip.Samples.Length * sizeof(float);
            }
            catch (Exception ex)
            {
                log($"[audio] failed to bake '{cue.Id}': {ex.Message}");
            }
        }
    }

    private void FinalizeIndices()
    {
        for (int i = 0; i < _cues.Count; i++)
            _cues[i].Index = i;

        PlaylistCues = new int[_playlists.Count][];
        for (int p = 0; p < _playlists.Count; p++)
        {
            string[] tracks = _playlists[p].Tracks;
            int[] cues = new int[tracks.Length];
            for (int t = 0; t < tracks.Length; t++)
                cues[t] = FindCue(tracks[t]);
            PlaylistCues[p] = cues;
        }

        BedCues = new int[_beds.Count];
        for (int b = 0; b < _beds.Count; b++)
            BedCues[b] = FindCue(_beds[b].Cue);
    }

    /// <summary>Per-playlist cue indices of each track (-1 = unknown sound id, skipped at playback).</summary>
    public int[][] PlaylistCues { get; private set; } = [];

    /// <summary>Per-bed cue index (-1 = no such cue).</summary>
    public int[] BedCues { get; private set; } = [];

    private AudioCue GetOrCreate(string id, AudioBus bus)
    {
        if (_byId.TryGetValue(id, out AudioCue? existing))
            return existing;
        AudioCue cue = new() { Id = id, Bus = bus };
        _byId[id] = cue;
        _cues.Add(cue);
        return cue;
    }

    private void AddBuiltIns()
    {
        // Engine: live procedural rocket noise by default; a file named engine_loop*.ogg/wav overrides it (Auto).
        AddCue(new AudioCue
        {
            Id = "engine_loop", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.EngineRocket,
            Loop = true, Spatial = true, Priority = 9, MaxInstances = 8, MinDistance = 60f, MaxDistance = 4000f,
            Rolloff = 0.6f, FadeIn = 0.03f, FadeOut = 0.08f, Gain = 2.15f,
        });
        AddCue(new AudioCue
        {
            Id = "engine_ignite", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.IgnitionBoom,
            Spatial = true, Priority = 9, MaxInstances = 4, MinInterval = 0.4f, MinDistance = 40f, MaxDistance = 3000f,
            Rolloff = 0.6f, Gain = 2.2f,
        });
        // Reactor loop: rhythmic hollow air-column pulses (ready for the future reactor part; drive via GameAudio.UpdateReactor).
        AddCue(new AudioCue
        {
            Id = "reactor_loop", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.ReactorPulse,
            Loop = true, Spatial = true, Priority = 8, MaxInstances = 8, MinDistance = 6f, MaxDistance = 200f,
            Rolloff = 0.7f, FadeIn = 0.2f, FadeOut = 0.3f, Gain = 1.1f,
        });
        // UI / VAB / staging one-shots: quiet, realistic small-mechanism clicks synthesized procedurally
        // (SynthState.RenderClick). Source = Auto so a dropped-in sfx/ui.click*.wav still overrides them.
        AddCue(new AudioCue
        {
            Id = "ui.click", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.UiClick,
            MaxInstances = 2, MinInterval = 0.03f, Priority = 4, Gain = 0.55f, PitchJitter = 0.04f,
        });
        // Staging: small explosive-bolt pop (pyrotechnic separation charge), still kept on the quiet side.
        AddCue(new AudioCue
        {
            Id = "ui.stage", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.StageBolt,
            MaxInstances = 1, MinInterval = 0.1f, Priority = 6, Gain = 0.75f, PitchJitter = 0.03f,
        });
        AddCue(new AudioCue { Id = "decouple", Bus = AudioBus.Sfx, Spatial = true, Priority = 7, MaxInstances = 4, MinInterval = 0.1f, MinDistance = 10f, MaxDistance = 1500f });
        AddCue(new AudioCue { Id = "decouple_blast", Bus = AudioBus.Sfx, Spatial = true, Priority = 7, MaxInstances = 4, MinInterval = 0.15f, MinDistance = 10f, MaxDistance = 1500f });
        AddCue(new AudioCue { Id = "impact", Bus = AudioBus.Sfx, Spatial = true, Priority = 7, MaxInstances = 4, MinInterval = 0.15f, MinDistance = 10f, MaxDistance = 1500f });
        AddCue(new AudioCue { Id = "touchdown", Bus = AudioBus.Sfx, Spatial = true, Priority = 7, MaxInstances = 2, MinInterval = 0.3f, MinDistance = 8f, MaxDistance = 800f });
        AddCue(new AudioCue { Id = "splash", Bus = AudioBus.Sfx, Spatial = true, Priority = 6, MaxInstances = 2, MinInterval = 0.3f, MinDistance = 8f, MaxDistance = 600f });
        AddCue(new AudioCue
        {
            Id = "vab.pick", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.PartPick,
            Priority = 4, MaxInstances = 2, MinInterval = 0.05f, Gain = 0.55f, PitchJitter = 0.04f,
        });
        AddCue(new AudioCue
        {
            Id = "vab.snap", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.PartSnap,
            Priority = 4, MaxInstances = 2, MinInterval = 0.05f, Gain = 0.70f, PitchJitter = 0.03f,
        });
        AddCue(new AudioCue
        {
            Id = "vab.cancel", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.PartCancel,
            Priority = 4, MaxInstances = 2, MinInterval = 0.05f, Gain = 0.50f, PitchJitter = 0.04f,
        });
        AddCue(new AudioCue { Id = "vab.save", Bus = AudioBus.Sfx, Priority = 5, MaxInstances = 1, MinInterval = 0.1f, Gain = 0.9f });
        AddCue(new AudioCue { Id = "vab.load", Bus = AudioBus.Sfx, Priority = 5, MaxInstances = 1, MinInterval = 0.1f, Gain = 0.9f });
        AddCue(new AudioCue { Id = "vab.launch", Bus = AudioBus.Sfx, Priority = 8, MaxInstances = 1, MinInterval = 0.5f, Gain = 1f });

        // Ambience beds (procedural fallbacks for wind / reentry; surf and VAB wait for files).
        // Camera/ground wind bed: low band-passed pink noise. Lives on the Sfx bus on purpose: wind has to be
        // louder than the ambience beds, which stay on the (very quiet by default) Ambience bus.
        AddCue(new AudioCue
        {
            Id = "wind", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.FilteredNoise,
            Loop = true, Priority = 2, MaxInstances = 1, FadeIn = 1.5f, FadeOut = 1.5f, SynthNoise = NoiseColour.Pink,
            SynthFilter = SynthFilterType.BandPass, SynthCutoff = 320f, SynthQ = 0.6f, Gain = 0.9f,
        });
        // Aerodynamic rush on a vessel moving through atmosphere (control-driven: throttle = speed×density, pressure = density).
        // Uses the same timbre as the (now unused) ground wind bed: low band-passed pink noise, airy "whoosh".
        AddCue(new AudioCue
        {
            Id = "aero_wind", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Synth = SynthRecipe.FilteredNoise,
            Loop = true, Priority = 4, MaxInstances = 8, FadeIn = 0.15f, FadeOut = 0.4f, SynthNoise = NoiseColour.Pink,
            SynthFilter = SynthFilterType.BandPass, SynthCutoff = 320f, SynthQ = 0.6f, Gain = 1.25f,
        });
        // Ocean surf bed: real ocean-wave sample on the Sfx bus (the Ambience bus is only 10% by default, which
        // made the waves inaudible near the coast); Gain brings the −22.8 dB sample up to an audible ambience.
        AddCue(new AudioCue
        {
            Id = "surf", Bus = AudioBus.Sfx, Source = CueSourceMode.Auto, Loop = true, Priority = 2,
            MaxInstances = 1, FadeIn = 1.5f, FadeOut = 1.5f, Gain = 1.8f,
        });
        AddCue(new AudioCue
        {
            Id = "reentry", Bus = AudioBus.Ambience, Source = CueSourceMode.Auto, Synth = SynthRecipe.FilteredNoise,
            Loop = true, Priority = 3, MaxInstances = 1, FadeIn = 0.3f, FadeOut = 0.8f, SynthNoise = NoiseColour.Pink,
            SynthFilter = SynthFilterType.BandPass, SynthCutoff = 1400f, SynthQ = 0.5f, Gain = 0.8f,
        });
        AddCue(new AudioCue
        {
            Id = "vab", Bus = AudioBus.Ambience, Source = CueSourceMode.Auto, Loop = true, Priority = 1,
            MaxInstances = 1, FadeIn = 0.4f, FadeOut = 0.4f,
        });

        _beds.Add(new AmbienceBed { Id = "wind", Cue = "wind" });
        _beds.Add(new AmbienceBed { Id = "surf", Cue = "surf" });
        _beds.Add(new AmbienceBed { Id = "reentry", Cue = "reentry" });
        _beds.Add(new AmbienceBed { Id = "vab", Cue = "vab" });
    }

    private void AddCue(AudioCue cue)
    {
        _byId[cue.Id] = cue;
        _cues.Add(cue);
    }

    private static string StripVariantSuffix(string stem)
    {
        int underscore = stem.LastIndexOf('_');
        if (underscore <= 0 || underscore == stem.Length - 1)
            return stem;
        for (int i = underscore + 1; i < stem.Length; i++)
        {
            if (!char.IsAsciiDigit(stem[i]))
                return stem;
        }

        return stem[..underscore];
    }

    internal static uint StableSeed(string text)
    {
        // FNV-1a, deterministic across runs and machines.
        uint hash = 2166136261u;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= 16777619u;
        }

        return hash == 0 ? 1u : hash;
    }

    private void ParseConfig(string text, Action<string> log)
    {
        string? block = null;
        List<(string Key, string Value)> entries = new();

        foreach (string rawLine in text.Split('\n'))
        {
            string line = StripComment(rawLine).Trim();
            if (line.Length == 0)
                continue;
            if (line == "}")
            {
                if (block is not null)
                    ApplyBlock(block, entries, log);
                block = null;
                entries.Clear();
                continue;
            }

            if (line.EndsWith('{'))
            {
                block = line[..^1].Trim().ToUpperInvariant();
                entries.Clear();
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq <= 0 || block is null)
                continue;
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                value = value[1..^1];
            entries.Add((key, value));
        }

        FinalizeIndices();
    }

    private static string StripComment(string line)
    {
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
                quoted = !quoted;
            if (quoted)
                continue;
            if (c == '#' || (c == '/' && i + 1 < line.Length && line[i + 1] == '/'))
                return line[..i];
        }

        return line;
    }

    private void ApplyBlock(string block, List<(string Key, string Value)> entries, Action<string> log)
    {
        string Get(string key, string fallback = "")
        {
            foreach ((string k, string v) in entries)
            {
                if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                    return v;
            }

            return fallback;
        }

        float GetFloat(string key, float fallback) =>
            float.TryParse(Get(key), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;

        int GetInt(string key, int fallback) =>
            int.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        bool GetBool(string key, bool fallback) =>
            bool.TryParse(Get(key), out bool v) ? v : fallback;

        switch (block)
        {
            case "CUE":
            {
                string id = Get("id");
                if (id.Length == 0)
                    return;
                AudioBus bus = ParseEnum(Get("bus"), AudioBus.Sfx);
                AudioCue cue = GetOrCreate(id, bus);
                if (Get("bus").Length > 0)
                    cue.Bus = bus;

                string source = Get("source");
                if (source.Length > 0)
                    cue.Source = ParseEnum(source, CueSourceMode.Auto);
                string synth = Get("synth");
                if (synth.Length > 0)
                    cue.Synth = ParseEnum(synth, SynthRecipe.None);
                cue.SynthBaked = GetBool("synthBaked", cue.SynthBaked);
                cue.SynthSeconds = GetFloat("synthSeconds", cue.SynthSeconds);
                cue.SynthPitch = GetFloat("synthPitch", cue.SynthPitch);
                cue.SynthNoise = ParseEnum(Get("synthNoise"), cue.SynthNoise);
                cue.SynthFilter = ParseEnum(Get("synthFilter"), cue.SynthFilter);
                cue.SynthCutoff = GetFloat("synthCutoff", cue.SynthCutoff);
                cue.SynthQ = GetFloat("synthQ", cue.SynthQ);
                if (Get("volume").Length > 0)
                    cue.Gain = MathF.Pow(10f, GetFloat("volume", 0f) / 20f);
                cue.PitchJitter = GetFloat("pitchJitter", cue.PitchJitter);
                cue.MinInterval = GetFloat("minInterval", cue.MinInterval);
                cue.MaxInstances = GetInt("maxInstances", cue.MaxInstances);
                cue.Priority = GetInt("priority", cue.Priority);
                cue.Loop = GetBool("loop", cue.Loop);
                cue.RandomStart = GetFloat("randomStart", cue.RandomStart);
                cue.Spatial = GetBool("spatial", cue.Spatial);
                cue.MinDistance = GetFloat("minDistance", cue.MinDistance);
                cue.MaxDistance = GetFloat("maxDistance", cue.MaxDistance);
                cue.Rolloff = GetFloat("rolloff", cue.Rolloff);
                cue.FadeIn = GetFloat("fadeIn", cue.FadeIn);
                cue.FadeOut = GetFloat("fadeOut", cue.FadeOut);
                if (Get("speaker").Length > 0)
                    cue.Speaker = Get("speaker");
                if (Get("text").Length > 0)
                    cue.Text = Get("text");
                break;
            }
            case "PLAYLIST":
            {
                string id = Get("id");
                if (id.Length == 0)
                    return;
                Playlist playlist = new()
                {
                    Id = id,
                    Loop = GetBool("loop", true),
                    Crossfade = GetFloat("crossfade", 2.5f),
                    Adaptive = string.Equals(Get("mode"), "adaptive", StringComparison.OrdinalIgnoreCase) || GetBool("adaptive", false),
                };
                string thresholds = Get("thresholds");
                if (thresholds.Length > 0)
                {
                    List<float> list = new();
                    foreach (string part in thresholds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (float.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                            list.Add(value);
                    }

                    playlist.Thresholds = list.ToArray();
                }

                string tracks = Get("tracks");
                playlist.Tracks = tracks.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                _playlists.RemoveAll(p => string.Equals(p.Id, id, StringComparison.Ordinal));
                if (_playlists.Count < AudioFormat.MaxPlaylists)
                    _playlists.Add(playlist);
                break;
            }
            case "BED":
            {
                string id = Get("id");
                string cue = Get("cue", id);
                if (id.Length == 0)
                    return;
                _beds.RemoveAll(b => string.Equals(b.Id, id, StringComparison.Ordinal));
                if (_beds.Count < AudioFormat.MaxAmbienceBeds)
                    _beds.Add(new AmbienceBed { Id = id, Cue = cue });
                break;
            }
            default:
                log($"[audio] audio.cfg: unknown block '{block}' ignored");
                break;
        }
    }

    private static T ParseEnum<T>(string text, T fallback) where T : struct, Enum
    {
        if (text.Length == 0)
            return fallback;
        string normalized = text.Replace("_", "").Replace("-", "");
        return Enum.TryParse(normalized, ignoreCase: true, out T value) ? value : fallback;
    }
}
