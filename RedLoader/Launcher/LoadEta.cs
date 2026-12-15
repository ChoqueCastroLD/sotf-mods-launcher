using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace RedLoader.Launcher;

/// <summary>
/// A load as the steps the game goes through, each timed and learnt from the last loads, so the loading screen and
/// the preload indicator can say which step is running, how many are left and when the world is ready.
/// Steps follow the game's own scenes and SonsSdk's events; all calls come from the main thread, reads from any.
/// </summary>
internal static class LoadEta
{
    public static readonly string[] Names =
    {
        "Starting the game",          // process start → title menu
        "Loading the world",          // SonsMainLoading → BlankScene: Unity reads the island
        "Building the island",        // BlankScene → SonsMain
        "Setting up the world",       // SonsMain → game activated: terrain, AI, the save applied
        "Starting the mods",          // → OnGameStart
        "Placing you in the world",   // → the player spawns
    };
    static readonly double[] Defaults = { 14, 22, 6, 7, 2, 3 };

    public static int Count => Names.Length;

    static readonly DateTime processStart = Process.GetCurrentProcess().StartTime;
    static double[] learnt;
    static volatile int step;          // the running step; -1 idle at the title; Count = done
    static DateTime stepAt = processStart, pickedAt;
    static bool titleSeen, counting;    // counting: this load's steps are timed from their start

    static string FilePath => Path.Combine(Catalog.CacheDir, "load-steps.txt");

    static double[] Learnt
    {
        get
        {
            if (learnt != null) return learnt;
            try
            {
                var v = File.ReadAllText(FilePath).Split(',').Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();
                if (v.Length == Count && v.All(x => x is >= 0.2 and <= 600)) learnt = v;
            }
            catch { }
            return learnt ??= (double[])Defaults.Clone();
        }
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(Catalog.CacheDir);
            File.WriteAllText(FilePath, string.Join(",", Learnt.Select(x => x.ToString("0.0", CultureInfo.InvariantCulture))));
        }
        catch { }
    }

    // the step that was running ends: learnt (a slow one moves the estimate only halfway), the next one starts
    static void Enter(int next)
    {
        var now = DateTime.Now;
        if (counting && step >= 0 && step < Count && next > step)
        {
            var t = (now - stepAt).TotalSeconds;
            Learnt[step] = (Learnt[step] + t) / 2;
            // steps skipped over (an event that did not fire) count as taking no time
            for (int i = step + 1; i < next && i < Count; i++) Learnt[i] /= 2;
        }
        step = next;
        stepAt = now;
        if (next >= Count) { counting = false; Save(); }
    }

    // ---------------------------------------------------------------- events (main thread)

    /// <summary>The title menu is up.</summary>
    public static void AtTitle()
    {
        if (!titleSeen)
        {
            // the start up to the title is learnt once per process
            titleSeen = true;
            Learnt[0] = (Learnt[0] + (DateTime.Now - processStart).TotalSeconds) / 2;
            Save();
        }
        counting = false;
        step = -1;
        stepAt = DateTime.Now;
    }

    /// <summary>A save or a new game starts loading from the title.</summary>
    public static void Loading()
    {
        if (step >= 1 && step < Count) return;
        counting = true;
        step = 1;
        stepAt = DateTime.Now;
    }

    public static void Scene(string name)
    {
        switch (name)
        {
            case "SonsMainLoading": Loading(); break;
            case "BlankScene": if (step >= 1 && step < 2) Enter(2); break;
            case "SonsMain": if (step >= 1 && step < 3) Enter(3); break;
        }
    }

    public static void Activated() { if (step >= 1 && step < 4) Enter(4); }
    public static void GameStart() { if (step >= 1 && step < 5) Enter(5); }
    public static void Reached() { if (step >= 0 && step < Count) Enter(Count); }

    /// <summary>The player is back at the title: the next load starts from there.</summary>
    public static void BackAtTitle() { counting = false; step = -1; stepAt = DateTime.Now; }

    // ---------------------------------------------------------------- reads (any thread)

    /// <summary>The running step (0-based), -1 when nothing loads, <see cref="Count"/> once in the world.</summary>
    public static int Step => GameBridge.InWorld ? Count : step;

    /// <summary>The step to show: the start counts as step 0 until the title is up.</summary>
    public static int Shown => Step < 0 && !titleSeen ? 0 : Step;

    /// <summary>Seconds since the player chose to play.</summary>
    public static double SincePicked => pickedAt == default ? 0 : (DateTime.Now - pickedAt).TotalSeconds;

    public static bool Busy => Step >= 0 && Step < Count;

    public static double StepElapsed => (DateTime.Now - stepAt).TotalSeconds;

    /// <summary>Seconds until the player is in the world (a load not yet started counts from the title).</summary>
    public static double Remaining
    {
        get
        {
            var s = Step;
            if (s >= Count) return 0;
            var l = Learnt;
            // still starting (before the title): what is left of the start, then the load
            if (s < 0) return (titleSeen ? 0 : Math.Max(1, l[0] - (DateTime.Now - processStart).TotalSeconds)) + l.Skip(1).Sum();
            // the running step: what is left of it, at least a second while it runs
            var left = Math.Max(1, l[s] - StepElapsed);
            return left + l.Skip(s + 1).Sum();
        }
    }

    /// <summary>The player chose to play (any thread): "since play" counts from here.</summary>
    public static void Picked()
    {
        pickedAt = DateTime.Now;
    }

    /// <summary>Progress of the whole load, from its first step (for the preload indicator).</summary>
    public static float WholeFraction
    {
        get
        {
            var s = Step;
            if (s >= Count) return 1;
            if (s < 0) return 0;
            var l = Learnt;
            double from = s == 0 ? 0 : 1, all = l.Skip((int)from).Sum();
            return (float)Math.Clamp(1 - Remaining / Math.Max(1, all), 0, 0.98);
        }
    }

    public static string Eta
    {
        get
        {
            if (Step >= Count) return "ready";
            var r = Remaining;
            return r <= 1.5 ? "almost ready" : $"ready in {Math.Ceiling(r):0} s";
        }
    }
}
