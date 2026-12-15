using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace RedLoader.Launcher;

/// <summary>
/// How long a save takes to load, learnt from the last loads, so the loading screen can show real progress and
/// "ready in N s". Two parts are learnt: the game's start up to its title menu, and a save's load from the title to
/// the player in the world. A save is only loaded once it is chosen.
/// </summary>
internal static class LoadEta
{
    static readonly DateTime processStart = Process.GetCurrentProcess().StartTime;
    static DateTime? titleAt, loadAt;
    static double title = -1, load = -1;

    static string TitleFile => Path.Combine(Catalog.CacheDir, "title-time.txt");
    static string LoadFile => Path.Combine(Catalog.CacheDir, "save-load-time.txt");

    static double Read(string file, double fallback, ref double cache)
    {
        if (cache >= 0) return cache;
        try { cache = double.Parse(File.ReadAllText(file), CultureInfo.InvariantCulture); }
        catch { cache = fallback; }
        if (cache < 2 || cache > 600) cache = fallback;
        return cache;
    }

    static void Learn(string file, double t, ref double cache)
    {
        try
        {
            // a slow one (disk busy, an update) moves the estimate only halfway
            var next = File.Exists(file) ? (cache + t) / 2 : t;
            cache = next;
            Directory.CreateDirectory(Catalog.CacheDir);
            File.WriteAllText(file, next.ToString("0.0", CultureInfo.InvariantCulture));
        }
        catch { }
    }

    static double TitleTime => Read(TitleFile, 14, ref title);
    static double LoadTime => Read(LoadFile, 42, ref load);

    /// <summary>The title menu is up (main thread). Only the first one after the process starts is learnt.</summary>
    public static void AtTitle()
    {
        if (titleAt != null) return;
        titleAt = DateTime.Now;
        Learn(TitleFile, (titleAt.Value - processStart).TotalSeconds, ref title);
    }

    /// <summary>A save starts loading from the title.</summary>
    public static void Loading() => loadAt = DateTime.Now;

    /// <summary>The player is in the world after a save's load.</summary>
    public static void Reached()
    {
        if (loadAt == null) return;
        Learn(LoadFile, (DateTime.Now - loadAt.Value).TotalSeconds, ref load);
        loadAt = null;
    }

    /// <summary>The player is back at the title: the next load starts from there.</summary>
    public static void BackAtTitle() => loadAt = null;

    static double Remaining
    {
        get
        {
            if (loadAt is { } l) return LoadTime - (DateTime.Now - l).TotalSeconds;
            var toTitle = titleAt == null ? Math.Max(0, TitleTime - (DateTime.Now - processStart).TotalSeconds) : 0;
            return toTitle + LoadTime;
        }
    }

    static double total = 1;

    /// <summary>The player chose a save to load (any thread): the bar runs from here.</summary>
    public static void Picked() => total = Math.Max(1, Remaining);

    public static float Fraction => GameBridge.InWorld ? 1 : (float)Math.Clamp(1 - Remaining / total, 0, 0.97);

    public static string Text =>
        GameBridge.InWorld ? "ready" :
        Remaining <= 1 ? "almost ready" :
        $"ready in {Math.Ceiling(Remaining):0} s";
}
