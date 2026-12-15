using System;
using System.Linq;
using System.Reflection;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// After PLAY the launcher keeps covering the game until the player is in the world: once the title scene is up
/// (SonsSdk's OnSdkInitialized) the chosen save is loaded the same way SonsSdk's own --savegame argument does it,
/// and the launcher closes on OnGameStart. Everything is reflection, so the loader still builds without game assemblies.
/// </summary>
internal static class GameBridge
{
    /// <summary>Save to load straight away (SinglePlayer or Multiplayer host), or null to stop at the game's title menu.</summary>
    public static SaveInfo Request;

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

            init.Subscribe(() =>
            {
                if (Request == null) { LauncherWindow.Close(); return; }
                LauncherWindow.SetStatus("Loading " + Request.Name);
                if (!LoadSave(Request)) LauncherWindow.Close();
            }, unsubscribeOnFirstInvocation: true);
            start.Subscribe(LauncherWindow.Close, unsubscribeOnFirstInvocation: true);
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] " + e);
            LauncherWindow.Close();
        }
    }

    // Same call as SonsSdk's --savegame: LoadMenu.LoadSlotActivated(id, SaveGameManager.GetData<GameStateData>(type, id)).
    static bool LoadSave(SaveInfo save)
    {
        try
        {
            var asms = AppDomain.CurrentDomain.GetAssemblies();
            Type Find(string name) => asms.Select(a => a.GetType(name)).FirstOrDefault(t => t != null);
            var loadMenu = Find("Sons.Gui.LoadMenu");
            var manager = Find("Sons.Save.SaveGameManager");
            var stateData = Find("Sons.Save.GameStateData");
            var saveType = Find("Sons.Save.SaveGameType");
            if (loadMenu == null || manager == null || stateData == null || saveType == null)
                throw new Exception("game types not found");

            var panelName = save.Multiplayer ? "MultiplayerLoadPanel" : "SinglePlayerLoadPanel";
            var il2cppType = Il2CppInterop.Runtime.Il2CppType.From(loadMenu);
            object panel = null;
            foreach (var o in UnityEngine.Resources.FindObjectsOfTypeAll(il2cppType))
            {
                if (o.name != panelName) continue;
                panel = Activator.CreateInstance(loadMenu, o.Pointer);
                break;
            }
            if (panel == null) throw new Exception(panelName + " not found");

            var type = Enum.Parse(saveType, save.Multiplayer ? "Multiplayer" : "SinglePlayer");
            var getData = manager.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(m => m.Name == "GetData" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2)
                .MakeGenericMethod(stateData);
            var data = getData.Invoke(null, new[] { type, (object)save.Id });
            loadMenu.GetMethod("LoadSlotActivated")!.Invoke(panel, new[] { (object)save.Id, data });
            RLog.Msg($"[Launcher] loading save {save.Id} ({save.Name})");
            return true;
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] could not load the save: " + (e.InnerException ?? e));
            return false;
        }
    }
}
