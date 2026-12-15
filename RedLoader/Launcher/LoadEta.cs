using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace RedLoader.Launcher;

/// <summary>
/// How long the CONTINUE save takes to be ready behind the menu, learnt from the last starts (from the game process
/// start to the player in the world), so the menu can say when CONTINUE becomes instant and the bar can show real progress.
/// </summary>
internal static class LoadEta
{
    static readonly DateTime started = Process.GetCurrentProcess().StartTime;
    static double expected = -1;

    static string FilePath => Path.Combine(Catalog.CacheDir, "load-time.txt");

    public static double Elapsed => (DateTime.Now - started).TotalSeconds;

    public static double Expected
    {
        get
        {
            if (expected < 0)
            {
                try { expected = double.Parse(File.ReadAllText(FilePath), CultureInfo.InvariantCulture); }
                catch { expected = 55; }
                if (expected < 5 || expected > 600) expected = 55;
            }
            return expected;
        }
    }

    /// <summary>The preloaded save is in the world (main thread).</summary>
    public static void Reached()
    {
        try
        {
            var t = Elapsed;
            // a slow start (disk busy, an update) moves the estimate only halfway
            var next = File.Exists(FilePath) ? (Expected + t) / 2 : t;
            Directory.CreateDirectory(Catalog.CacheDir);
            File.WriteAllText(FilePath, next.ToString("0.0", CultureInfo.InvariantCulture));
        }
        catch { }
    }

    /// <summary>Is the save <paramref name="id"/> the one loading behind the menu (or about to)?</summary>
    public static bool Loading(int id)
    {
        if (GameBridge.InWorld && GameBridge.Preloaded?.Id == id) return true;
        var p = GameBridge.Preloaded;
        return p != null ? p.Id == id : Elapsed < 20;
    }

    public static float Fraction => GameBridge.InWorld ? 1 : (float)Math.Clamp(Elapsed / Expected, 0, 0.97);

    public static string Text =>
        GameBridge.InWorld ? "ready" :
        Elapsed >= Expected - 1 ? "almost ready" :
        $"ready in {Math.Ceiling(Expected - Elapsed):0} s";
}
