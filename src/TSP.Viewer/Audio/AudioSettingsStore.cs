using System.Globalization;
using TSP.Audio;

/// <summary>Persists the AUDIO section of saves/settings.cfg (missing file = defaults).</summary>
internal static class AudioSettingsStore
{
    private const string SettingsPath = "saves/settings.cfg";

    public static void Load(out AudioSettings settings)
    {
        settings = new AudioSettings();
        try
        {
            if (!File.Exists(SettingsPath))
                return;

            bool inAudio = false;
            foreach (string raw in File.ReadAllLines(SettingsPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//"))
                    continue;
                if (line.EndsWith('{'))
                {
                    inAudio = line[..^1].Trim().Equals("AUDIO", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (line == "}")
                {
                    inAudio = false;
                    continue;
                }

                if (!inAudio)
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line[..eq].Trim();
                string value = line[(eq + 1)..].Trim();
                switch (key.ToLowerInvariant())
                {
                    case "master":
                        settings.Master = ParseUnit(value, settings.Master);
                        break;
                    case "music":
                        settings.Music = ParseUnit(value, settings.Music);
                        break;
                    case "sfx":
                        settings.Sfx = ParseUnit(value, settings.Sfx);
                        break;
                    case "ambience":
                        settings.Ambience = ParseUnit(value, settings.Ambience);
                        break;
                    case "voice":
                        settings.Voice = ParseUnit(value, settings.Voice);
                        break;
                    case "muted":
                        if (bool.TryParse(value, out bool muted))
                            settings.Muted = muted;
                        break;
                }
            }
        }
        catch
        {
            settings = new AudioSettings();
        }
    }

    public static void Save(AudioSettings s)
    {
        Directory.CreateDirectory("saves");
        CultureInfo ci = CultureInfo.InvariantCulture;
        List<string> lines = new()
        {
            "// TSP viewer settings (generated; edit while the game is closed)",
            "AUDIO {",
            $"    master = {s.Master.ToString("0.###", ci)}",
            $"    music = {s.Music.ToString("0.###", ci)}",
            $"    sfx = {s.Sfx.ToString("0.###", ci)}",
            $"    ambience = {s.Ambience.ToString("0.###", ci)}",
            $"    voice = {s.Voice.ToString("0.###", ci)}",
            $"    muted = {(s.Muted ? "true" : "false")}",
            "}",
        };
        File.WriteAllLines(SettingsPath, lines);
    }

    private static float ParseUnit(string text, float fallback) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
            ? Math.Clamp(v, 0f, 1f)
            : fallback;
}
