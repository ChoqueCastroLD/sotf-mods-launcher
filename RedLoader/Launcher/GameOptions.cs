using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RedLoader.Launcher;

/// <summary>
/// The game's own options menu, as data. options.json was dumped from the game's option widgets
/// (setting key, label, choices, default, range per tab), and values live in the game's own
/// SonsGameSettings.cfg, so whatever is set here is what the game reads when it starts, and the other way round.
/// </summary>
internal static class GameOptions
{
    public class Option
    {
        public string Key, Label, Kind;   // Kind: toggle | onoff | choice | slider | picture
        public List<string> Options = new();
        public string DefString;
        public bool DefBool;
        public float DefFloat, Min, Max;
        public bool Round;
        public bool Int;   // the game keeps it as a whole number (SettingType 1)
        // a mod's setting (ModSettings): its entry, its description, a value set but not yet taken by the game
        public ConfigEntry Entry;
        public string Help;
        public bool NeedsRestart;
        public volatile object Shadow;
    }

    public class Tab
    {
        public string Name;
        public List<Option> Options = new();
    }

    public static readonly List<Tab> Tabs = new();
    static JsonObject cfg;
    static readonly Dictionary<string, JsonObject> entries = new();

    public static string CfgPath => Path.Combine(Saves.GameData, "SonsGameSettings.cfg");

    public static void Load()
    {
        if (Tabs.Count == 0) LoadSchema();
        entries.Clear();
        cfg = null;
        try
        {
            if (File.Exists(CfgPath)) cfg = JsonNode.Parse(File.ReadAllText(CfgPath)) as JsonObject;
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] could not read SonsGameSettings.cfg: " + e.Message);
        }
        cfg ??= new JsonObject { ["_settings"] = new JsonArray(), ["name"] = "SonsGameSettings_customInstance" };
        if (cfg["_settings"] is not JsonArray list) cfg["_settings"] = list = new JsonArray();
        foreach (var node in list)
            if (node is JsonObject o && o["Name"]?.GetValue<string>() is { } name)
                entries[name] = o;
    }

    static void LoadSchema()
    {
        using var stream = typeof(GameOptions).Assembly.GetManifestResourceStream("RedLoader.Launcher.options.json");
        using var doc = JsonDocument.Parse(stream!);
        foreach (var t in doc.RootElement.EnumerateArray())
        {
            var tab = new Tab { Name = t.GetProperty("tab").GetString() };
            foreach (var o in t.GetProperty("options").EnumerateArray())
            {
                var opt = new Option
                {
                    Key = o.GetProperty("key").GetString(),
                    Label = o.GetProperty("label").GetString(),
                    Kind = o.GetProperty("kind").GetString(),
                };
                if (o.TryGetProperty("options", out var list)) opt.Options = list.EnumerateArray().Select(x => x.GetString()).ToList();
                if (o.TryGetProperty("def", out var def))
                {
                    if (def.ValueKind is JsonValueKind.True or JsonValueKind.False) opt.DefBool = def.GetBoolean();
                    else if (def.ValueKind == JsonValueKind.Number) opt.DefFloat = def.GetSingle();
                    else opt.DefString = def.GetString();
                }
                if (o.TryGetProperty("min", out var min)) opt.Min = min.GetSingle();
                if (o.TryGetProperty("max", out var max)) opt.Max = max.GetSingle();
                if (o.TryGetProperty("round", out var round)) opt.Round = round.GetBoolean();
                if (o.TryGetProperty("int", out var isInt)) opt.Int = opt.Round = isInt.GetBoolean();
                if (opt.Key == "Display.Resolution") opt.Options = Resolutions();
                tab.Options.Add(opt);
            }
            Tabs.Add(tab);
        }
        // the launcher's own settings: kept by the launcher, not in the game's settings file
        Tabs.Add(new Tab
        {
            Name = "LAUNCHER",
            Options =
            {
                new Option { Key = PreloadKey, Label = "Preload the last save of the profile", Kind = "toggle", DefBool = true },
                new Option { Key = Telemetry.Key, Label = "Send anonymous usage and crash reports", Kind = "toggle", DefBool = true },
                // Help holds which picture (CustomArt); the window opens the picture box for these
                new Option { Key = "Launcher.Logo", Label = "Title logo", Kind = "picture", Help = CustomArt.Logo },
                new Option { Key = "Launcher.Background", Label = "Title background", Kind = "picture", Help = CustomArt.Background },
            },
        });
    }

    // ---------- launcher settings (cache/launcher-settings.json, for every profile) ----------

    public const string PreloadKey = "Launcher.Preload";
    static Dictionary<string, bool> launcher;
    static string LauncherFile => Path.Combine(Catalog.CacheDir, "launcher-settings.json");

    static Dictionary<string, bool> LauncherSettings()
    {
        if (launcher != null) return launcher;
        try { launcher = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(LauncherFile)); }
        catch { }
        return launcher ??= new Dictionary<string, bool>();
    }

    /// <summary>A launcher setting that is on or off (any thread).</summary>
    public static bool LauncherOn(string key, bool def) => LauncherSettings().GetValueOrDefault(key, def);

    /// <summary>The CONTINUE save of the active profile loads behind the menu (any thread).</summary>
    public static bool Preload => LauncherSettings().GetValueOrDefault(PreloadKey, true);

    /// <summary>Set by the options page; the game's preload follows at once.</summary>
    public static event Action<bool> PreloadChanged;

    static void SetLauncher(string key, bool value)
    {
        LauncherSettings()[key] = value;
        try
        {
            Directory.CreateDirectory(Catalog.CacheDir);
            File.WriteAllText(LauncherFile, JsonSerializer.Serialize(launcher));
        }
        catch (Exception e) { RLog.Error("[Launcher] could not save the launcher settings: " + e.Message); }
        if (key == PreloadKey) PreloadChanged?.Invoke(value);
        if (key == Telemetry.Key && !value) Telemetry.DropAll();
    }

    // ---------- values (cfg: bools have no SettingType, 1 = int, 2 = float, 3 = string; a missing value is false / 0) ----------

    public static bool GetBool(Option o) => o.Entry != null ? ModSettings.Value(o) is true : o.Key.StartsWith("Launcher.") ? LauncherSettings().GetValueOrDefault(o.Key, o.DefBool) : entries.TryGetValue(o.Key, out var e) ? e["BoolValue"]?.GetValue<bool>() ?? false : o.DefBool;

    public static float GetFloat(Option o) => o.Entry != null ? Convert.ToSingle(ModSettings.Value(o), CultureInfo.InvariantCulture)
        : !entries.TryGetValue(o.Key, out var e) ? o.DefFloat
        // an int written as a float by launchers before 1.5.0 still reads
        : o.Int && e["SettingType"]?.GetValue<int>() == 1 ? e["IntValue"]?.GetValue<int>() ?? 0
        : e["FloatValue"]?.GetValue<float>() ?? 0;

    public static string GetString(Option o)
    {
        if (o.Entry != null) return ModSettings.Value(o)?.ToString() ?? "";
        var value = entries.TryGetValue(o.Key, out var e) ? e["StringValue"]?.GetValue<string>() : null;
        value ??= o.DefString ?? "";
        // the game mixes cases ("MEDIUM" default, "Medium" choice): show the choice's own spelling
        return o.Options.FirstOrDefault(x => string.Equals(x, value, StringComparison.OrdinalIgnoreCase)) ?? value;
    }

    /// <summary>The value as shown in the menu.</summary>
    public static string Display(Option o) => o.Kind switch
    {
        "toggle" => GetBool(o) ? "ON" : "OFF",
        "picture" => CustomArt.Get(o.Help) != null ? "Custom" : "Game's",
        "onoff" => string.Equals(GetString(o), "ON", StringComparison.OrdinalIgnoreCase) ? "ON" : "OFF",
        "slider" => o.Round || o.Max > 2 ? Math.Round(GetFloat(o)).ToString(CultureInfo.InvariantCulture) : Math.Round(GetFloat(o) * 100) + "%",
        _ => Pretty(o, GetString(o)),
    };

    public static string Pretty(Option o, string value) => o.Key == "Gui.Language" && Languages.TryGetValue(value, out var name) ? name : value;

    /// <summary>Next / previous choice, toggle, or a slider step.</summary>
    public static void Step(Option o, int dir)
    {
        if (o.Kind == "picture") return; // the window handles these
        if (o.Key.StartsWith("Launcher.")) { SetLauncher(o.Key, !GetBool(o)); return; }
        if (o.Entry != null && o.Kind == "toggle") { ModSettings.Set(o, !GetBool(o)); return; }
        // changing one graphics setting by hand turns the preset into Custom, like the game's menu
        if (o.Key.StartsWith("Graphics.") && o.Key != "Graphics.QualityPreset")
            Set("Graphics.QualityPreset", e => { e["SettingType"] = 3; e["StringValue"] = "Custom"; });
        switch (o.Kind)
        {
            case "toggle":
                Set(o.Key, e => e["BoolValue"] = !GetBool(o));
                break;
            case "onoff":
                Set(o.Key, e => { e["SettingType"] = 3; e["StringValue"] = Display(o) == "ON" ? "OFF" : "ON"; });
                break;
            case "slider":
            {
                var step = o.Round || o.Max > 2 ? (o.Max - o.Min > 50 ? 5 : 1) : 0.05f;
                var v = Math.Clamp(GetFloat(o) + dir * step, o.Min, o.Max);
                if (step < 1) v = MathF.Round(v * 20) / 20;
                SetFloat(o, v);
                break;
            }
            default:
            {
                if (o.Options.Count == 0) return;
                var i = o.Options.FindIndex(x => string.Equals(x, GetString(o), StringComparison.OrdinalIgnoreCase));
                var next = o.Options[((i < 0 ? 0 : i + dir) % o.Options.Count + o.Options.Count) % o.Options.Count];
                SetString(o, next);
                break;
            }
        }
    }

    /// <summary>Picks one of a choice's values (the segmented buttons).</summary>
    public static void SetChoice(Option o, string value)
    {
        if (o.Entry != null) { ModSettings.Set(o, value); return; }
        if (o.Key.StartsWith("Graphics.") && o.Key != "Graphics.QualityPreset")
            Set("Graphics.QualityPreset", e => { e["SettingType"] = 3; e["StringValue"] = "Custom"; });
        SetString(o, value);
    }

    public static void SetFloat(Option o, float v)
    {
        if (o.Entry != null) ModSettings.Set(o, o.Round ? MathF.Round(v) : v);
        else SetFloat0(o, v);
    }

    static void SetFloat0(Option o, float v) => Set(o.Key, e =>
    {
        if (o.Int) { e.Remove("FloatValue"); e["SettingType"] = 1; e["IntValue"] = (int)MathF.Round(v); }
        else { e["SettingType"] = 2; e["FloatValue"] = v; }
    });

    public static void SetString(Option o, string v)
    {
        if (o.Entry != null) ModSettings.Set(o, v);
        else SetString0(o, v);
    }

    static void SetString0(Option o, string v) => Set(o.Key, e => { e["SettingType"] = 3; e["StringValue"] = v; });

    static void Set(string key, Action<JsonObject> apply)
    {
        if (!entries.TryGetValue(key, out var e))
        {
            e = new JsonObject { ["Name"] = key };
            ((JsonArray)cfg["_settings"]).Add(e);
            entries[key] = e;
        }
        apply(e);
        dirty = true;
        // most options reach the running game at once, like its own menu does; the few it only reads when it starts
        // make the game restart (and say why)
        if (LiveOptions.AtStartOnly(key)) NeedRestart(key, Label(key) + " changed");
        else LiveOptions.Apply(key, Value(e));
    }

    static object Value(JsonObject e) => e["SettingType"]?.GetValue<int>() switch
    {
        1 => e["IntValue"]?.GetValue<int>() ?? 0,
        2 => e["FloatValue"]?.GetValue<float>() ?? 0f,
        3 => e["StringValue"]?.GetValue<string>() ?? "",
        _ => e["BoolValue"]?.GetValue<bool>() ?? false,
    };

    public static string Label(string key) =>
        Tabs.SelectMany(t => t.Options).FirstOrDefault(o => o.Key == key)?.Label ?? key.Substring(key.LastIndexOf('.') + 1);

    static bool dirty;
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> restartFor = new();

    /// <summary>Something set in the menu that the running game (behind the menu) can only take when it starts.</summary>
    public static void NeedRestart(string key, string why) => restartFor[key] = why;

    /// <summary>What the game would restart for, in words ("Resolution changed").</summary>
    public static IEnumerable<string> RestartReasons => restartFor.Values.Distinct();

    public static bool ChangedSinceStart => !restartFor.IsEmpty;

    /// <summary>The game (re)started: it read every option as it is now.</summary>
    public static void StartedFresh() => restartFor.Clear();

    public static void Save()
    {
        if (!dirty) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CfgPath)!);
            var tmp = CfgPath + ".tmp";
            File.WriteAllText(tmp, cfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, CfgPath, true);
            dirty = false;
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] could not save SonsGameSettings.cfg: " + e.Message);
        }
    }

    // ---------- display ----------

    public static bool Windowed => string.Equals(Value("Display.Fullscreen"), "Windowed", StringComparison.OrdinalIgnoreCase);

    /// <summary>The game's resolution setting ("1600 x 900 (16:9)"), or 0 x 0 when not set.</summary>
    public static (int w, int h) Resolution
    {
        get
        {
            var parts = (Value("Display.Resolution") ?? "").Split('x', '(');
            return parts.Length >= 2 && int.TryParse(parts[0].Trim(), out var w) && int.TryParse(parts[1].Trim(), out var h) ? (w, h) : (0, 0);
        }
    }

    static string Value(string key)
    {
        if (Tabs.Count == 0) Load();
        var o = Tabs.SelectMany(t => t.Options).FirstOrDefault(x => x.Key == key);
        return o == null ? null : GetString(o);
    }

    // Same list and labels as the game: every mode of the main display, "(4:3)" / "(16:9)" only on exact ratios.
    static List<string> Resolutions()
    {
        var set = new SortedSet<(int, int)>();
        var mode = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        for (int i = 0; EnumDisplaySettings(null, i, ref mode); i++)
            if (mode.dmPelsWidth >= 640 && mode.dmPelsHeight >= 480) set.Add((mode.dmPelsWidth, mode.dmPelsHeight));
        return set.Select(r => $"{r.Item1} x {r.Item2}" + (r.Item1 * 3 == r.Item2 * 4 ? " (4:3)" : r.Item1 * 9 == r.Item2 * 16 ? " (16:9)" : "")).ToList();
    }

    static readonly Dictionary<string, string> Languages = new()
    {
        ["zh"] = "简体中文", ["zh-Hant"] = "繁體中文", ["cs"] = "Čeština", ["en"] = "English", ["fi"] = "Suomi", ["fr"] = "Français",
        ["de"] = "Deutsch", ["it"] = "Italiano", ["ja"] = "日本語", ["ko"] = "한국어", ["pl"] = "Polski", ["pt"] = "Português",
        ["ru"] = "Русский", ["es"] = "Español", ["sv"] = "Svenska", ["tr"] = "Türkçe",
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields, dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DEVMODE dm);
}
