using System;
using System.Linq;
using UnityEngine;

namespace RedLoader.Launcher;

/// <summary>
/// While a world loads the game keeps its menu frame pacing: vsync, a 30 fps cap and "below normal" background
/// loading, so Unity sets up the world's objects for only a few milliseconds per frame and sleeps the rest.
/// For the length of the load only, vsync and the cap are off and loading runs at high priority; the game's own values
/// (including any it writes during the load) are put back once the player is in the world or the title is reached.
/// The game's frame limiter is asked for no cap itself (see GameFpsLimiter). Left to the Optifine mod when it is loaded,
/// which does the same; then only the limiter is asked (unless Optifine's "load at full speed" is off), or it would
/// fight Optifine every frame of the load.
/// </summary>
internal static class LoadBoost
{
    static bool on, limiterOnly, early;
    static int vsync, fps;
    static ThreadPriority prio;
    static readonly System.Diagnostics.Stopwatch since = new();

    public static void Watch()
    {
        LemonAction<int, string> loaded = (_, name) =>
        {
            if (name == "SonsMainLoading") { early = false; Begin(); }
            else if (name == "SonsTitleScene") End("title");
        };
        GlobalEvents.OnSceneWasLoaded.Subscribe(loaded);
        GlobalEvents.OnUpdate.Subscribe(Tick);
    }

    /// <summary>The launcher opens a save (the game's own load menu call, where Optifine starts too): from here on, for a
    /// preload behind the menu (the game's window never shown) only. A load the player started, or any load once the
    /// window has been up, is unlocked from its loading scene as up to 1.7.1: the title may still be setting the game's
    /// resolution right then, and the game's own pacing is the one known to be safe there (see HiddenPacing).</summary>
    public static void Starting()
    {
        if (on || LauncherWindow.Played || GameWindowHold.Released) return;
        Begin();
        if (!on) return;
        early = true;
        since.Restart();
    }

    static void Begin()
    {
        if (on) return;
        if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "SotfOptifine"))
        {
            try
            {
                if (ConfigSystem.GetEntry<bool>("SotfOptifine", "unlock_loading")?.Value == false) return;
                on = limiterOnly = true;
                GameFpsLimiter.Unlimit("load");
            }
            catch (Exception e) { on = limiterOnly = false; RLog.Warning("[Launcher] load unlock: " + e.Message); }
            return;
        }
        try
        {
            vsync = QualitySettings.vSyncCount;
            fps = Application.targetFrameRate;
            prio = Application.backgroundLoadingPriority;
            on = true;
            Apply();
            // the game's limiter keeps "no cap" itself (it would put its cap back every frame and log it)
            GameFpsLimiter.Unlimit("load");
            RLog.Msg($"[Launcher] load unlocked (was vsync {vsync}, fps cap {fps}, priority {prio})");
        }
        catch (Exception e) { on = false; RLog.Warning("[Launcher] load unlock: " + e.Message); }
    }

    // three property reads per frame, during loads only
    static void Tick()
    {
        if (!on) return;
        if (GameBridge.InWorld) { End("in the world"); return; }
        // opened, but the game never went on to load it
        if (early && since.ElapsedMilliseconds > 15000) { End("no load followed"); return; }
        if (limiterOnly) return;
        var changed = false;
        if (QualitySettings.vSyncCount is var v && v != 0) { vsync = v; changed = true; }
        if (Application.targetFrameRate is var f && f != -1) { fps = f; changed = true; GameFpsLimiter.Reassert(); }
        if (Application.backgroundLoadingPriority is var p && p != ThreadPriority.High) { prio = p; changed = true; }
        if (changed) Apply();
    }

    static void Apply()
    {
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Application.backgroundLoadingPriority = ThreadPriority.High;
    }

    public static void End(string why)
    {
        if (!on) return;
        on = false;
        early = false;
        try
        {
            GameFpsLimiter.Release("load");
            if (limiterOnly) { limiterOnly = false; return; }
            QualitySettings.vSyncCount = vsync;
            Application.targetFrameRate = fps;
            Application.backgroundLoadingPriority = prio;
            RLog.Msg($"[Launcher] load pacing restored ({why}): vsync {vsync}, fps cap {fps}, priority {prio}");
        }
        catch (Exception e) { RLog.Warning("[Launcher] load restore: " + e.Message); }
    }
}
