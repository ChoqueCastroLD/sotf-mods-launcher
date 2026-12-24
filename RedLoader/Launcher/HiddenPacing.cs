using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace RedLoader.Launcher;

/// <summary>
/// While the game runs where nobody can see it (behind the menu before the first PLAY, its window never shown yet) the
/// title's start-up runs without the menu's 30 fps cap, and a preloaded world waiting for PLAY runs at 10 fps without
/// vsync (with it Unity ignores the cap), so the menu stays smooth and the PC quiet. The game's frame limiter is asked
/// for these values itself (see GameFpsLimiter). All back to the game's own values right before its window is shown,
/// and nothing here touches the game's pacing after that (not under the launcher's loading screen, not when the player
/// quits to the title and the menu comes back).
/// Frames are never skipped: 1.7.1-1.7.2 drew one frame in 30 (Unity's OnDemandRendering) while hidden, and after that
/// Unity's fullscreen resolution switches failed ("could not switch resolution") and the game hung for good, as the
/// game sets its resolution when a menu scene starts (joining a server, loading a save, quitting to the title).
/// REDLOADER_SKIPFRAMES=1 brings the skipping back, for tests only. All of this off with REDLOADER_NO_HIDDENPACING=1.
/// </summary>
internal static class HiddenPacing
{
    const int HiddenInterval = 30, FrozenInterval = 60, FrozenFps = 10;
    static bool watching, titleUnlocked, frozen, shown;
    // frames skipped (Unity's OnDemandRendering) only when asked for (tests): see the summary
    static readonly bool SkipFrames = Environment.GetEnvironmentVariable("REDLOADER_SKIPFRAMES") == "1";
    static int interval = 1;
    static int vsync, fps, frozenVsync;

    public static void Watch()
    {
        if (watching || Environment.GetEnvironmentVariable("REDLOADER_NO_HIDDENPACING") == "1") return;
        watching = true;
        GlobalEvents.OnUpdate.Subscribe(Tick);
        LemonAction<int, string> loaded = (_, name) =>
        {
            // the title's start-up (SonsSdk's set-up, a frame between each step): no menu cap while it is hidden
            if (name == "SonsTitleScene" && !shown && !LauncherWindow.Played && LauncherWindow.Active) UnlockTitle();
        };
        GlobalEvents.OnSceneWasLoaded.Subscribe(loaded);
    }

    /// <summary>Nobody sees the game's frames: its window is still held, or the launcher's loading screen covers it.</summary>
    static bool Unseen => LauncherWindow.Active || !LauncherWindow.Played;

    static void Tick()
    {
        // the game's window has been up: its own pacing from then on (Shown put it back)
        if (shown) return;
        try
        {
            var want = !SkipFrames ? 1 : frozen ? FrozenInterval : Unseen ? HiddenInterval : 1;
            if (want != interval || OnDemandRendering.renderFrameInterval != want)
            {
                OnDemandRendering.renderFrameInterval = want;
                interval = want;
            }
            if (titleUnlocked)
            {
                if (!Unseen) { RestoreTitle("shown"); return; }
                if (QualitySettings.vSyncCount is var v && v != 0) { vsync = v; QualitySettings.vSyncCount = 0; }
                if (Application.targetFrameRate is var f && f != -1)
                {
                    fps = f;
                    Application.targetFrameRate = -1;
                    GameFpsLimiter.Reassert();
                }
            }
            else if (frozen)
            {
                // (with vsync on Unity ignores the cap; the game puts its own back once the load is over)
                if (QualitySettings.vSyncCount is var v && v != 0) { frozenVsync = v; QualitySettings.vSyncCount = 0; }
                if (Application.targetFrameRate is var f && f != FrozenFps) { fps = f; Application.targetFrameRate = FrozenFps; }
            }
        }
        catch (Exception e)
        {
            // never left drawing one frame in 30
            RLog.Warning("[Launcher] hidden pacing: " + e.Message);
            GlobalEvents.OnUpdate.Unsubscribe(Tick);
            try { OnDemandRendering.renderFrameInterval = 1; } catch { }
        }
    }

    static void UnlockTitle()
    {
        if (titleUnlocked) return;
        vsync = QualitySettings.vSyncCount;
        fps = Application.targetFrameRate;
        titleUnlocked = true;
        GameFpsLimiter.Unlimit("title");
    }

    /// <summary>The title's start-up is done (the launcher takes over there: a preload, or waiting for PLAY).</summary>
    public static void TitleReady() => RestoreTitle("title ready");

    static void RestoreTitle(string why)
    {
        if (!titleUnlocked) return;
        titleUnlocked = false;
        GameFpsLimiter.Release("title");
        QualitySettings.vSyncCount = vsync;
        Application.targetFrameRate = fps;
        RLog.Msg($"[Launcher] title start-up uncapped until {why} (game's pacing back: vsync {vsync}, fps cap {fps})");
    }

    /// <summary>A preloaded world waits for PLAY (frozen) or goes on.</summary>
    public static void Frozen(bool on)
    {
        if (!watching || on == frozen) return;
        // a world preloaded after the window was up (the player quit to the title): left at the game's own pacing
        if (on && shown) return;
        // (the title's uncapping is over by then; its values must not be mixed with the world's)
        if (on && titleUnlocked) RestoreTitle("in the world");
        if (on)
        {
            fps = Application.targetFrameRate;
            frozenVsync = QualitySettings.vSyncCount;
            QualitySettings.vSyncCount = 0;
        }
        frozen = on;
        if (on) GameFpsLimiter.Lock(FrozenFps);
        else
        {
            GameFpsLimiter.Unlock();
            if (QualitySettings.vSyncCount == 0) QualitySettings.vSyncCount = frozenVsync;
            Application.targetFrameRate = fps;
            OnDemandRendering.renderFrameInterval = interval = 1;
        }
    }

    /// <summary>Right before the game's window is shown: every frame drawn again, for good.</summary>
    public static void Shown()
    {
        if (!watching) return;
        shown = true;
        if (frozen) Frozen(false);
        if (titleUnlocked) RestoreTitle("shown");
        OnDemandRendering.renderFrameInterval = interval = 1;
    }
}
