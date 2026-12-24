using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Il2CppInterop.Runtime;
using RedLoader.Utils;
using UnityEngine;

namespace RedLoader.Launcher;

/// <summary>
/// After PLAY the launcher keeps covering the game until the player is in the world. Once the title scene is up
/// (SonsSdk's OnSdkInitialized) the launcher's choice is carried out in the game's own title menu:
/// a save is loaded the way SonsSdk's --savegame does it, a new game presses the same buttons a player would
/// (single player or host → new game → mode), a hosted game also presses the lobby's START, and Join opens the server list.
/// The launcher fades out on OnAfterSpawn, or right away when the game needs the player (custom settings, server list).
/// Everything is reflection, so the loader still builds without game assemblies.
/// </summary>
internal static class GameBridge
{
    internal class Start
    {
        public SaveInfo Save;
        public string Mode;
        public bool Multiplayer, Join;
        /// <summary>A Steam lobby to join (from the SERVERS page), or 0.</summary>
        public ulong Lobby;
        /// <summary>The server picked on the SERVERS page (a lobby or a dedicated server), and its password.</summary>
        public ServerMods.Server Server;
        public string Password = "";
        public string What = "";
    }

    /// <summary>What to do at the title menu, or null to stop there.</summary>
    public static Start Request;

    /// <summary>The game's modes: the name of the button in its menu, the label and a line about it.</summary>
    public static readonly (string mode, string label, string sub)[] Modes =
    {
        ("Normal", "NORMAL", "The game as it is meant to be played"),
        ("Hard", "HARD", "Tougher enemies, scarcer supplies"),
        ("HardSurvival", "HARD SURVIVAL", "Hard, plus harsher survival needs"),
        ("Peaceful", "PEACEFUL", "No enemies: explore and build"),
        ("Creative", "CREATIVE", "Build without limits"),
        ("Custom", "CUSTOM", "Set every rule in the game's own menu"),
    };

    static bool started;

    public static void Attach()
    {
        try
        {
            var sdk = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SonsSdk");
            var events = sdk?.GetType("SonsSdk.SdkEvents");
            if (events?.GetField("OnSdkInitialized")?.GetValue(null) is not MelonEvent init ||
                events.GetField("OnGameStart")?.GetValue(null) is not MelonEvent start)
            {
                LauncherWindow.Close();
                return;
            }

            // the game reaches its title behind the menu (muted): the choice is carried out once PLAY is pressed. Until
            // then it loads the active profile's CONTINUE save (unless switched off in OPTIONS › LAUNCHER), shown on the
            // title page as PRELOADING; once in the world it is frozen, so CONTINUE is instant
            init.Subscribe(AtTitle, unsubscribeOnFirstInvocation: true);
            // its window stays hidden until then
            WhenPlayed(GameWindowHold.Release);
            start.Subscribe(() => started = true, unsubscribeOnFirstInvocation: true);
            start.Subscribe(() => BootClock.Mark("game start"));
            start.Subscribe(LoadEta.GameStart);
            // the game keeps its own loading screen up after the scene loads: stay until the player is really in the world
            var spawned = events.GetField("OnAfterSpawn")?.GetValue(null) as MelonEvent ?? start;
            spawnedEvent = spawned;
            activatedEvent = events.GetField("OnGameActivated")?.GetValue(null) as MelonEvent;
            activatedEvent?.Subscribe(LoadEta.Activated);
            activatedEvent?.Subscribe(() =>
            {
                if (Request is not { Save: null } || !LauncherWindow.Played) return;
                // a new game is loaded when its intro cutscene starts: the game's own frame pacing for it (a save: once in
                // the world), and the cutscene is shown, long before the player spawns
                LoadBoost.End("new game on");
                if (LauncherWindow.Active) { RLog.Msg($"[Launcher] new game on at {since.Elapsed.TotalSeconds:0.0} s"); LauncherWindow.Close(); }
            });
            spawned.Subscribe(() =>
            {
                if (inWorld) return;
                inWorld = true;
                BootClock.Mark("in the world");
                LoadEta.Reached();
                if (!LauncherWindow.Active) return;
                if (Preloaded != null && !LauncherWindow.Played)
                {
                    // preloaded and waiting for PLAY: frozen; or back out if the preload was switched off meanwhile
                    if (!GameOptions.Preload) { BackToTitle(null); return; }
                    RLog.Msg($"[Launcher] preload in the world at {since.Elapsed.TotalSeconds:0.0} s: frozen until PLAY");
                    Freeze();
                    return;
                }
                RLog.Msg($"[Launcher] in the world at {since.Elapsed.TotalSeconds:0.0} s");
                LauncherWindow.Close();
            });
            // the player quits to the title from the game: the launcher comes back, like a Minecraft launcher when the game closes
            LemonAction<int, string> title = (_, name) =>
            {
                BootClock.Mark("scene " + name);
                LoadEta.Scene(name);
                if (name == "SonsMainLoading") joinLoading = true;
                if (name != "SonsTitleScene") return;
                inWorld = false;
                if (!LauncherWindow.Active && LauncherWindow.Played) Reenter();
            };
            GlobalEvents.OnSceneWasLoaded.Subscribe(title);
            // the preload switched on or off in the options: carried out on the main thread
            GameOptions.PreloadChanged += on => preloadSwitch = on ? 1 : 2;
            GlobalEvents.OnUpdate.Subscribe(() =>
            {
                while (mainQueue.TryDequeue(out var job))
                    try { job(); }
                    catch (Exception e) { RLog.Error("[Launcher] " + (e.InnerException ?? e)); }
                // a join that leads nowhere comes back to the launcher with the reason; the game's pages are never shown.
                // In a lobby whose host has not started yet there is no time limit (Esc leaves it).
                if (joinAt > 0 && !joinLoading && !joinEntered && Time.realtimeSinceStartup - joinAt > 25)
                    JoinFailed("No answer from it in 25 s: it may be full, gone or on another version of the game");
                if (joinLoading) { joinAt = 0; joinEntered = false; }
                if (preloadSwitch == 0) return;
                var on = preloadSwitch == 1;
                preloadSwitch = 0;
                if (!LauncherWindow.Active || LauncherWindow.Played || !atTitle) return;
                if (on && Preloaded == null && !inWorld) Preload();
                else if (!on && Preloaded != null && inWorld) BackToTitle(null);
                // still loading when switched off: it goes back to the title once in the world
            });
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] " + e);
            LauncherWindow.Close();
        }
    }

    static volatile int preloadSwitch;
    static bool atTitle;

    static readonly System.Collections.Concurrent.ConcurrentQueue<Action> mainQueue = new();

    /// <summary>Runs on the game's main thread (next frame).</summary>
    public static void OnMain(Action a) => mainQueue.Enqueue(a);

    /// <summary>The game has reached its title once (Steam and its lobby code are up).</summary>
    public static bool AtTitleNow => atTitle;

    /// <summary>The folder the game reads its saves from (Saves/&lt;steam id&gt; or, with Steam not connected,
    /// Saves/NoSteamUser), asked from the game once it is at its title. Null before.</summary>
    public static volatile string SaveProfileFolder;

    static void AskSaveFolder()
    {
        try
        {
            var path = Find("Sons.Save.SaveGameManager")?.GetMethod("GetProfileSavePath", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null) as string;
            if (string.IsNullOrEmpty(path)) return;
            path = System.IO.Path.GetFullPath(path.TrimEnd('/', '\\'));
            if (path == SaveProfileFolder) return;
            SaveProfileFolder = path;
            RLog.Msg("[Launcher] the game's saves: " + System.IO.Path.GetFileName(path));
            LauncherWindow.SavesChanged();
        }
        catch (Exception e) { RLog.Warning("[Launcher] save folder: " + (e.InnerException ?? e).Message); }
    }

    static void AtTitle()
    {
        atTitle = true;
        BootClock.Mark("title ready");
        HiddenPacing.TitleReady();
        AskSaveFolder();
        ServerMods.Attach();
        LoadEta.AtTitle();
        WhenPlayed(OnPlay);
        if (LauncherWindow.Played) return;
        // the title's music is held while the menu is up
        Mute(true);
        // the picture of the title scene first (the preload takes the camera away), unless there is one already
        if (!GameOptions.Preload) TitleShot.Take(null);
        else if (File.Exists(TitleShot.PathForActive)) Preload();
        else TitleShot.Take(Preload);
    }

    static void OnPlay()
    {
        atTitle = false;
        if (Preloaded != null)
        {
            if (!Matches(Request))
            {
                // already in the world: back to the title the way a player quits, then the choice from there
                if (inWorld) BackToTitle(Request);
                else Speculative.Restart(Request);
                return;
            }
            Thaw();
            if (inWorld) LauncherWindow.Close();
            return;
        }
        Mute(false);
        var r = Request;
        if (r == null) { LauncherWindow.Close(); return; }
        LauncherWindow.SetStatus("");
        if (!Run(r)) LauncherWindow.Close();
    }

    // Back at the title after playing: the menu over the game again.
    static void Reenter()
    {
        try
        {
            RLog.Msg("[Launcher] the player quit to the title: the launcher is back");
            Request = null;
            lock (preloadGate) preloaded = null;
            frozen = false;
            LoadEta.BackAtTitle();
            LauncherWindow.Reopen();
            LauncherWindow.WaitReady();
            AtTitle();
        }
        catch (Exception e) { RLog.Error("[Launcher] back to the launcher: " + e); }
    }

    // The load timeline in the log: each scene as it loads, timed from the click on PLAY, until the world.
    public static long PlayedAt = System.Diagnostics.Stopwatch.GetTimestamp();
    static class since { public static TimeSpan Elapsed => TimeSpan.FromSeconds((System.Diagnostics.Stopwatch.GetTimestamp() - PlayedAt) / (double)System.Diagnostics.Stopwatch.Frequency); }

    public static void WatchScenes()
    {
        GlobalEvents.OnApplicationStart.Subscribe(() => RLog.Msg($"[Launcher] mods loaded at {since.Elapsed.TotalSeconds:0.0} s"), unsubscribeOnFirstInvocation: true);
        GlobalEvents.OnApplicationLateStart.Subscribe(() => RLog.Msg($"[Launcher] first frame at {since.Elapsed.TotalSeconds:0.0} s"), unsubscribeOnFirstInvocation: true);
        LemonAction<int, string> loaded = null;
        loaded = (_, name) =>
        {
            RLog.Msg($"[Launcher] scene {name} at {since.Elapsed.TotalSeconds:0.0} s");
            if (name == "SonsMain") GlobalEvents.OnSceneWasLoaded.Unsubscribe(loaded);
        };
        GlobalEvents.OnSceneWasLoaded.Subscribe(loaded);
    }

    // runs on the main thread now if PLAY was pressed, otherwise on the first frame after it
    static void WhenPlayed(Action action)
    {
        if (LauncherWindow.Played) { action(); return; }
        LemonAction tick = null;
        tick = () =>
        {
            if (!LauncherWindow.Played) return;
            GlobalEvents.OnUpdate.Unsubscribe(tick);
            try { action(); }
            catch (Exception e) { RLog.Error("[Launcher] " + e); LauncherWindow.Close(); }
        };
        GlobalEvents.OnUpdate.Subscribe(tick);
    }

    // ---------------------------------------------------------------- the CONTINUE save, loaded before PLAY

    static readonly object preloadGate = new();
    static SaveInfo preloaded;
    static bool inWorld, frozen;
    static float timeScale = 1;
    static MelonEvent spawnedEvent, activatedEvent;
    public static bool InWorld => inWorld;

    /// <summary>The game got to its title (hidden behind the menu) at least once.</summary>
    public static bool ReachedTitle => atTitle;

    /// <summary>The save being loaded before PLAY, or null.</summary>
    public static SaveInfo Preloaded { get { lock (preloadGate) return preloaded; } }

    /// <summary>Does this choice need the save that is already loading? (Any thread.)</summary>
    public static bool Matches(Start r)
    {
        var p = Preloaded;
        return p == null || r is { Save: { } s, Join: false } && !s.Multiplayer && s.Id == p.Id;
    }

    // The game's own "quit to title"; then the choice is carried out there like any other (much quicker than a
    // restart). r null: the preload was switched off, the game just waits at its title.
    static void BackToTitle(Start r)
    {
        try
        {
            lock (preloadGate) preloaded = null;
            if (frozen) Time.timeScale = timeScale > 0 ? timeScale : 1;
            frozen = false;
            HiddenPacing.Frozen(false);
            inWorld = false;
            var pause = Find("Sons.Gui.PauseMenu");
            var quit = pause?.GetMethod("QuitToTitleSkipConfirm", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (quit == null) { if (r != null) Speculative.Restart(r); return; }
            RLog.Msg(r == null ? "[Launcher] preload switched off: back to the title" : $"[Launcher] another choice than the preloaded save: back to the title at {since.Elapsed.TotalSeconds:0.0} s");
            if (r != null) Mute(false);
            float readyAt = -1;
            LemonAction<int, string> loaded = null;
            loaded = (_, name) =>
            {
                if (name != "SonsTitleScene") return;
                GlobalEvents.OnSceneWasLoaded.Unsubscribe(loaded);
                readyAt = Time.realtimeSinceStartup + 1;
            };
            GlobalEvents.OnSceneWasLoaded.Subscribe(loaded);
            LemonAction tick = null;
            var giveUp = Time.realtimeSinceStartup + 60;
            tick = () =>
            {
                var now = Time.realtimeSinceStartup;
                if (now > giveUp) { GlobalEvents.OnUpdate.Unsubscribe(tick); if (r != null) Speculative.Restart(r); return; }
                // the title menu is up a moment after its scene
                if (readyAt < 0 || now < readyAt || !GameObject.Find("BottomCanvas")) return;
                GlobalEvents.OnUpdate.Unsubscribe(tick);
                RLog.Msg($"[Launcher] title again at {since.Elapsed.TotalSeconds:0.0} s");
                LoadEta.AtTitle();
                if (r == null) { Mute(true); return; }
                if (!Run(r)) LauncherWindow.Close();
            };
            GlobalEvents.OnUpdate.Subscribe(tick);
            quit.Invoke(null, null);
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] back to title: " + (e.InnerException ?? e).Message);
            if (r != null) Speculative.Restart(r);
        }
    }

    static void Preload()
    {
        try
        {
            if (LauncherWindow.Played || !LauncherWindow.Active || !GameOptions.Preload) return;
            var p = Profiles.Active;
            // a profile whose title has no CONTINUE (a server's or a trimmed modpack) has nothing to preload
            if (p.Menu.HideContinue) return;
            var save = Saves.List().FirstOrDefault(x => !x.Multiplayer && Profiles.Owns(p, x.Id));
            if (save == null) return;
            lock (preloadGate)
            {
                // PLAY may have been pressed in the meantime: then it is carried out as usual
                if (LauncherWindow.Played) return;
                preloaded = save;
            }
            Mute(true);
            LoadEta.Loading();
            if (!LoadSave(save)) { lock (preloadGate) preloaded = null; LoadEta.BackAtTitle(); return; }
            RLog.Msg($"[Launcher] preloading profile {p.Name}: {save.Name}");
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] preload: " + e.Message);
        }
    }

    // in the world before PLAY: nothing may happen to the player while they are still choosing
    static void Freeze()
    {
        if (frozen) return;
        frozen = true;
        timeScale = Time.timeScale;
        Time.timeScale = 0;
        HiddenPacing.Frozen(true);
    }

    static void Thaw()
    {
        HiddenPacing.Frozen(false);
        if (frozen) Time.timeScale = timeScale > 0 ? timeScale : 1;
        RLog.Msg($"[Launcher] PLAY: the preloaded game goes on ({(frozen ? "was frozen in the world" : "still loading")}, time scale {Time.timeScale})");
        frozen = false;
        Mute(false);
    }

    // The game's sound is FMOD: all of it is held while the game plays behind the menu (FMODUnity's PauseAllEvents).
    static MethodInfo pauseAll;
    static void Mute(bool on)
    {
        try
        {
            pauseAll ??= AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a.GetName().Name == "FMOD.Unity")
                .SelectMany(a => { try { return a.GetTypes(); } catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); } })
                .Select(t => t.GetMethod("PauseAllEvents", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(bool) }, null))
                .FirstOrDefault(m => m != null);
            if (pauseAll == null) { RLog.Warning("[Launcher] FMOD not found: the game is not muted"); return; }
            pauseAll.Invoke(null, new object[] { on || LauncherWindow.Quiet });
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] mute: " + (e.InnerException ?? e).Message);
        }
    }

    static bool Run(Start r)
    {
        try
        {
            if (r.Save != null)
            {
                LoadEta.Loading();
                if (!LoadSave(r.Save)) return false;
                if (r.Save.Multiplayer) PressLobbyStart();
                return true;
            }
            if (r.Server is { Dedicated: true }) return JoinDedicated(r.Server, r.Password ?? "");
            if (r.Lobby != 0) return JoinLobby(r.Lobby);
            if (r.Join)
            {
                // the server list is the game's own page: show it
                var ok = Press("BottomCanvas/BottomMenuPanel/MultiplayerButton") && Press("TitleMenu/MultiPlayerModeDialog/ChoicesPanel/JoinButton");
                LauncherWindow.Close();
                return ok;
            }
            if (r.Mode == null) return false;
            bool pressed = r.Multiplayer
                ? Press("BottomCanvas/BottomMenuPanel/MultiplayerButton")
                  && Press("TitleMenu/MultiPlayerModeDialog/ChoicesPanel/HostButton")
                  && Press("TitleMenu/MultiPlayerTypeDialog/ChoicesPanel/NewGameButton")
                  && Press($"TitleMenu/MultiPlayerOptionsDialog/ChoicesPanel/{r.Mode}Button")
                : Press("BottomCanvas/BottomMenuPanel/SinglePlayerButton")
                  && Press("TitleMenu/SinglePlayerTypeDialog/ChoicesPanel/NewGameButton")
                  && Press($"TitleMenu/SinglePlayerOptionsDialog/ChoicesPanel/{r.Mode}Button");
            if (!pressed) return false;
            // custom rules are picked in the game's own page
            if (r.Mode == "Custom") { LauncherWindow.Close(); return true; }
            if (r.Multiplayer)
            {
                if (!Press("TitleMenu/MultiplayerHostOptionsDialog/OptionsPanel/StartHostButton")) return false;
                PressLobbyStart();
            }
            RLog.Msg($"[Launcher] new game: {r.Mode}{(r.Multiplayer ? " (hosting)" : "")}");
            return true;
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] could not start: " + (e.InnerException ?? e));
            return false;
        }
    }

    static float joinAt;
    static bool joinLoading, joinEntered;

    /// <summary>A join is under way (the launcher shows it; Esc gives up).</summary>
    public static bool Joining => joinAt > 0;

    /// <summary>The Steam lobby was entered: the host may not have started yet.</summary>
    internal static void JoinEntered()
    {
        if (joinAt <= 0) return;
        joinEntered = true;
        LauncherWindow.SetJoinNote("In the lobby: waiting for the host to start the game. Esc leaves it.");
        RLog.Msg("[Launcher] join: in the lobby, waiting for its host");
    }

    /// <summary>Esc while joining (any thread): leaves the lobby and comes back to the servers.</summary>
    public static void CancelJoin() => OnMain(() =>
    {
        if (joinAt <= 0 || joinLoading) return;
        try { Find("Sons.Multiplayer.CoopLobbyManager")?.GetMethod("LeaveActive", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null); } catch { }
        JoinFailed(null);
    });

    // a join that fails before it reaches Steam (nothing is loading yet)
    static void FailNow(string reason)
    {
        joinLoading = false;
        joinAt = 1;
        JoinFailed(reason);
    }

    /// <summary>The join did not work (game thread): the launcher comes back on the servers page with why.</summary>
    internal static void JoinFailed(string reason)
    {
        if (joinAt <= 0 || joinLoading) return;
        joinAt = 0;
        joinEntered = false;
        RLog.Msg("[Launcher] join failed: " + (reason ?? "left by the player"));
        if (reason != null) Telemetry.Failed("join", reason);
        // the game's own multiplayer pages behind the menu are closed, so the next choice starts from its title
        CloseGamePages();
        Request = null;
        atTitle = true;
        LauncherWindow.BackFromJoin(reason);
        Mute(true);
        WhenPlayed(OnPlay);
    }

    // presses the "back" buttons of the game's open multiplayer pages until its title's buttons are there again
    static void CloseGamePages()
    {
        try
        {
            var button = Find("UnityEngine.UI.Button");
            if (button == null) return;
            for (int i = 0; i < 4 && !GameObject.Find("BottomCanvas"); i++)
            {
                // the title's dialogs, or the multiplayer page (its own scene, where TitleMenu is not found)
                var menu = GameObject.Find("TitleMenu");
                Component[] all = menu ? (Component[])menu.GetComponentsInChildren(Il2CppType.From(button), false)
                               : UnityEngine.Object.FindObjectsOfType(Il2CppType.From(button)).Select(o => o.Cast<Component>()).ToArray();
                var back = all.FirstOrDefault(c => c && c.gameObject.activeInHierarchy && c.gameObject.name.IndexOf("Back", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!back) break;
                Click(button, back);
            }
            if (!GameObject.Find("BottomCanvas")) RLog.Warning("[Launcher] join: the game's title buttons did not come back");
        }
        catch (Exception e) { RLog.Warning("[Launcher] join: " + e.Message); }
    }

    // A dedicated server from the SERVERS page: connected the way the game's own browser does it, after its password check
    static bool JoinDedicated(ServerMods.Server sv, string password)
    {
        StartJoin();
        WithBrowser("Sons.Multiplayer.Dedicated.DedicatedServerBrowser", (type, browser) =>
        {
            if (sv.Locked && sv.Hash != -1 && type.GetMethod("DoWeakPasswordCheck")?.Invoke(browser, new object[] { password, sv.Hash }) is false)
            {
                FailNow("Wrong password");
                return;
            }
            var connect = type.GetMethods().First(m => m.Name == "Connect" && m.GetParameters().Length == 8);
            connect.Invoke(browser, new object[] { ServerMods.SteamId(sv.ServerId), sv.Ip, (ushort)sv.Port, sv.Guid, sv.Limit, sv.Locked, password, sv.Hash });
            RLog.Msg("[Launcher] connecting to a dedicated server");
        });
        return true;
    }

    static bool JoinLobby(ulong id)
    {
        StartJoin();
        WithBrowser("Sons.Gui.Multiplayer.CoopLobbyBrowser", (type, browser) =>
        {
            type.GetMethod("JoinLobby", new[] { typeof(ulong) })!.Invoke(browser, new object[] { id });
            RLog.Msg("[Launcher] joining lobby " + id);
        });
        return true;
    }

    static void StartJoin()
    {
        joinLoading = false;
        joinEntered = false;
        joinAt = Time.realtimeSinceStartup;
    }

    // The game's server list page is opened behind the menu (its browsers set themselves up there), then the browser is
    // used once it is there: the page comes up some frames after the title. Never shown: a failure comes back to the menu.
    static void WithBrowser(string typeName, Action<Type, object> use)
    {
        var type = Find(typeName);
        if (type == null) { FailNow("The game's server list was not found"); return; }
        var until = Time.realtimeSinceStartup + 8;
        bool opened = false;
        LemonAction tick = null;
        tick = () =>
        {
            if (joinAt <= 0) { GlobalEvents.OnUpdate.Unsubscribe(tick); return; } // given up meanwhile
            try
            {
                // still open from a join that failed: used as it is
                if (!opened && !GameObject.Find("BottomCanvas") && UnityEngine.Object.FindObjectOfType(Il2CppType.From(type))) opened = true;
                if (!opened && GameObject.Find("BottomCanvas"))
                    opened = Press("BottomCanvas/BottomMenuPanel/MultiplayerButton") && Press("TitleMenu/MultiPlayerModeDialog/ChoicesPanel/JoinButton");
                var o = opened ? UnityEngine.Object.FindObjectOfType(Il2CppType.From(type)) : null;
                if (o)
                {
                    GlobalEvents.OnUpdate.Unsubscribe(tick);
                    joinAt = Time.realtimeSinceStartup;
                    use(type, Activator.CreateInstance(type, o.Pointer));
                    return;
                }
            }
            catch (Exception e)
            {
                GlobalEvents.OnUpdate.Unsubscribe(tick);
                RLog.Error("[Launcher] join: " + (e.InnerException ?? e));
                FailNow("The game could not start the join");
                return;
            }
            if (Time.realtimeSinceStartup > until)
            {
                GlobalEvents.OnUpdate.Unsubscribe(tick);
                RLog.Error($"[Launcher] join: {type.Name} not there (page opened: {opened}, any: {Resources.FindObjectsOfTypeAll(Il2CppType.From(type)).Length})");
                FailNow("The game's server list did not open");
            }
        };
        GlobalEvents.OnUpdate.Subscribe(tick);
    }

    internal static Type Find(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name)).FirstOrDefault(t => t != null);

    // Invokes a menu button's onClick, as a click would. "Root/child/path" (the root may be the only active part).
    static bool Press(string path)
    {
        var cut = path.IndexOf('/');
        var root = GameObject.Find(path.Substring(0, cut));
        var t = root ? root.transform.Find(path.Substring(cut + 1)) : null;
        var button = Find("UnityEngine.UI.Button");
        var c = t && button != null ? t.GetComponent(Il2CppType.From(button)) : null;
        if (!c)
        {
            RLog.Error("[Launcher] menu button not found: " + path);
            return false;
        }
        Click(button, c);
        return true;
    }

    static void Click(Type button, Component c)
    {
        var b = Activator.CreateInstance(button, c.Pointer);
        var onClick = button.GetProperty("onClick")!.GetValue(b)!;
        onClick.GetType().GetMethod("Invoke", Type.EmptyTypes)!.Invoke(onClick, null);
    }

    // A hosted game waits in the lobby for the host's START. It shows up a moment after the scene: press it once it can be.
    static void PressLobbyStart()
    {
        var until = Time.realtimeSinceStartup + 60;
        var next = 0f;
        var done = false;
        LemonAction tick = null;
        tick = () =>
        {
            if (done) return;
            var now = Time.realtimeSinceStartup;
            if (started || now > until)
            {
                done = true;
                GlobalEvents.OnUpdate.Unsubscribe(tick);
                // not started by now (another language, a dialog): let the player see the lobby
                if (!started) LauncherWindow.Close();
                return;
            }
            if (now < next) return;
            next = now + 1;
            try
            {
                if (LobbyStart() is { } c)
                {
                    Click(Find("UnityEngine.UI.Button"), c);
                    RLog.Msg("[Launcher] pressed the lobby's START");
                    next = now + 4;
                }
            }
            catch (Exception e)
            {
                RLog.Error("[Launcher] lobby: " + e.Message);
            }
        };
        GlobalEvents.OnUpdate.Subscribe(tick);
    }

    static Component LobbyStart()
    {
        var tmp = Find("TMPro.TMP_Text");
        var button = Find("UnityEngine.UI.Button");
        var selectable = Find("UnityEngine.UI.Selectable");
        if (tmp == null || button == null) return null;
        var text = tmp.GetProperty("text")!;
        foreach (var o in UnityEngine.Object.FindObjectsOfType(Il2CppType.From(tmp)))
        {
            var t = (Component)Activator.CreateInstance(tmp, o.Pointer);
            if (!t.gameObject.activeInHierarchy || (text.GetValue(t) as string)?.Trim() != "START") continue;
            var c = t.GetComponentInParent(Il2CppType.From(button));
            if (!c) continue;
            if (selectable?.GetProperty("interactable")?.GetValue(Activator.CreateInstance(button, c.Pointer)) is false) continue;
            return c;
        }
        return null;
    }

    static object ReadState(SaveInfo save, Type manager, Type stateData)
    {
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(System.IO.Path.Combine(save.Folder, "SaveData.zip"));
            var entry = zip.GetEntry("GameStateSaveData.json");
            if (entry == null) return null;
            using var reader = new System.IO.StreamReader(entry.Open());
            using var outer = System.Text.Json.JsonDocument.Parse(reader.ReadToEnd());
            var json = outer.RootElement.GetProperty("Data").GetProperty("GameState").GetString();
            var deserialize = manager.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "Deserialize" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
            var data = deserialize?.MakeGenericMethod(stateData).Invoke(null, new object[] { json });
            if (data != null) RLog.Msg($"[Launcher] save {save.Id}: the game had no data for it, read from its file");
            return data;
        }
        catch (Exception e)
        {
            RLog.Msg($"[Launcher] save {save.Id}: its file could not be read either: {e.Message}");
            return null;
        }
    }

    // Same call as SonsSdk's --savegame: LoadMenu.LoadSlotActivated(id, SaveGameManager.GetData<GameStateData>(type, id)).
    static bool LoadSave(SaveInfo save)
    {
        try
        {
            var loadMenu = Find("Sons.Gui.LoadMenu");
            var manager = Find("Sons.Save.SaveGameManager");
            var stateData = Find("Sons.Save.GameStateData");
            var saveType = Find("Sons.Save.SaveGameType");
            if (loadMenu == null || manager == null || stateData == null || saveType == null)
                throw new Exception("game types not found");

            var panelName = save.Multiplayer ? "MultiPlayerLoadPanel" : "SinglePlayerLoadPanel";
            object panel = null;
            foreach (var o in Resources.FindObjectsOfTypeAll(Il2CppType.From(loadMenu)))
            {
                if (o.name != panelName) continue;
                panel = Activator.CreateInstance(loadMenu, o.Pointer);
                break;
            }
            if (panel == null) throw new Exception(panelName + " not found");

            if (save.Multiplayer)
            {
                // the menu's own path to the hosted saves sets the game up as a host first
                Press("BottomCanvas/BottomMenuPanel/MultiplayerButton");
                Press("TitleMenu/MultiPlayerModeDialog/ChoicesPanel/HostButton");
            }
            var type = Enum.Parse(saveType, save.Multiplayer ? "Multiplayer" : "SinglePlayer");
            var getData = manager.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "GetData" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2)
                .MakeGenericMethod(stateData);
            var data = getData.Invoke(null, new[] { type, (object)save.Id });
            // The game may not have set up its save folders yet (a load straight from the menu): once more after that.
            if (data == null)
            {
                manager.GetMethod("SetupSavePaths", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
                data = getData.Invoke(null, new[] { type, (object)save.Id });
            }
            // Still nothing: the save's own GameStateSaveData, read here as the game would.
            if (data == null) data = ReadState(save, manager, stateData);
            // (The game's own loader fails with a null reference on a save it cannot read.)
            if (data == null) throw new Exception($"the game could not read save {save.Id} ({save.Name}): its files may be damaged or missing");
            LoadBoost.Starting();
            try { loadMenu.GetMethod("LoadSlotActivated")!.Invoke(panel, new[] { (object)save.Id, data }); }
            catch { LoadBoost.End("load failed"); throw; }
            RLog.Msg($"[Launcher] loading save {save.Id} ({save.Name}){(save.Multiplayer ? " as host" : "")}");
            return true;
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] could not load the save: " + (e.InnerException ?? e));
            return false;
        }
    }
}
