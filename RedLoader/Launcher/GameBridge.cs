using System;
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

            // the game reaches its title behind the menu (muted): the choice is carried out once PLAY is pressed
            init.Subscribe(AtTitle, unsubscribeOnFirstInvocation: true);
            // its window stays hidden until then
            WhenPlayed(GameWindowHold.Release);
            start.Subscribe(() => started = true, unsubscribeOnFirstInvocation: true);
            // the game keeps its own loading screen up after the scene loads: stay until the player is really in the world
            var spawned = events.GetField("OnAfterSpawn")?.GetValue(null) as MelonEvent ?? start;
            spawnedEvent = spawned;
            activatedEvent = events.GetField("OnGameActivated")?.GetValue(null) as MelonEvent;
            activatedEvent?.Subscribe(() =>
            {
                if (Request is not { Save: null }) return;
                // a new game is loaded when its intro cutscene starts: the game's own frame pacing for it (a save: once in
                // the world), and the cutscene is shown, long before the player spawns
                LoadBoost.End("new game on");
                if (LauncherWindow.Active) { RLog.Msg($"[Launcher] new game on at {since.Elapsed.TotalSeconds:0.0} s"); LauncherWindow.Close(); }
            });
            spawned.Subscribe(() =>
            {
                if (inWorld) return;
                inWorld = true;
                if (!LauncherWindow.Active) return;
                RLog.Msg($"[Launcher] in the world at {since.Elapsed.TotalSeconds:0.0} s");
                LoadEta.Reached();
                LauncherWindow.Close();
            });
            // the player quits to the title from the game: the launcher comes back, like a Minecraft launcher when the game closes
            LemonAction<int, string> title = (_, name) =>
            {
                if (name != "SonsTitleScene") return;
                inWorld = false;
                if (!LauncherWindow.Active && LauncherWindow.Played) Reenter();
            };
            GlobalEvents.OnSceneWasLoaded.Subscribe(title);
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] " + e);
            LauncherWindow.Close();
        }
    }

    static void AtTitle()
    {
        LoadEta.AtTitle();
        TitleShot.Take();
        // the title's music is held while the menu is up
        if (!LauncherWindow.Played) Mute(true);
        WhenPlayed(OnPlay);
    }

    static void OnPlay()
    {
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

    static bool inWorld;
    static MelonEvent spawnedEvent, activatedEvent;
    public static bool InWorld => inWorld;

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

    static Type Find(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name)).FirstOrDefault(t => t != null);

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
            loadMenu.GetMethod("LoadSlotActivated")!.Invoke(panel, new[] { (object)save.Id, data });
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
