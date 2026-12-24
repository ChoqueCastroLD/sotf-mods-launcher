using System;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using RedLoader.IL2CPP.RuntimeFixes;
using RedLoader.Preloader.Core;
using RedLoader.Preloader.Core.Patching;
using RedLoader.Preloader.RuntimeFixes;
using RedLoader.Unity.Common;
using RedLoader.Unity.IL2CPP.UnityEngine;
using MonoMod.Utils;
using RedLoader;
using RedLoader.Unity.IL2CPP.Utils;
using RedLoader.Utils;
using RedLoader.Launcher;

namespace RedLoader.Unity.IL2CPP;

public static class Preloader
{
    // private static PreloaderConsoleListener PreloaderLog { get; set; }

    // internal static ManualLogSource Log => PreloaderLogger.Log;

    // TODO: This is not needed, maybe remove? (Instance is saved in IL2CPPChainloader itself)
    private static IL2CPPChainloader Chainloader { get; set; }

    public static void Run()
    {
        // SotF Mods Launcher: the menu opens first and the loader gets ready behind it (interop, patchers, the
        // interop preload, Unity's own start); the choice is awaited right before mods are read (AwaitLauncher), so
        // they can still be switched on/off, and Unity has not made its window yet.
        RedLoader.Launcher.JitStats.Start();
        RedLoader.Launcher.JitProfile.Begin();
        BootClock.Mark("preloader entered");
        var launcher = LauncherWindow.ShouldShow();
        if (launcher)
        {
            SelfUpdate.Boot();
            Profiles.BackupOnUpdate();
            Session.ReadLast();
            Profiles.KeepVanillaEmpty();
            LauncherWindow.Open();
            GameWindowHold.Begin();
        }

        try
        {
            HarmonyBackendFix.Initialize();
            BootClock.Mark("harmony backend");
            ConsoleSetOutFix.Apply();
            BootClock.Mark("console fix");
            UnityInfo.Initialize(LoaderEnvironment.GameExecutablePath, LoaderEnvironment.UnityGameDataDirectory);
            BootClock.Mark("unity info");

            ConsoleManager.Initialize(false, true);

            // PreloaderLog = new PreloaderConsoleListener();
            // Logger.Listeners.Add(PreloaderLog);
            
            if (ConsoleManager.ConsoleEnabled)
            {
                ConsoleManager.CreateConsole();
                if(!LoaderEnvironment.IsDedicatedServer)
                    ConsoleManager.SetConsoleRect(CorePreferences.ConsoleRect.Value);
                // Logger.Listeners.Add(new ConsoleLogListener());
            }

            if (launcher)
            {
                SplashWindow.TotalProgressSteps = 5;
            }
            else if (!LoaderEnvironment.IsDedicatedServer)
            {
                SplashWindow.CreateWindow();
                SplashWindow.HookLog();
                SplashWindow.TotalProgressSteps = 5;
                GlobalEvents.OnApplicationLateStart.Subscribe(() =>
                {
                    SplashWindow.UnhookLog();
                    SplashWindow.CloseWindow();
                });
            }

            RedirectStdErrFix.Apply();

            // ChainloaderLogHelper.PrintLogInfo(Log);

            // Logger.Log(LogLevel.Info, $"Running under Unity {UnityInfo.Version}");
            // Logger.Log(LogLevel.Info, $"Runtime version: {Environment.Version}");
            // Logger.Log(LogLevel.Info, $"Runtime information: {RuntimeInformation.FrameworkDescription}");
            //
            // Logger.Log(LogLevel.Debug, $"Game executable path: {Paths.ExecutablePath}");
            // Logger.Log(LogLevel.Debug, $"Interop assembly directory: {Il2CppInteropManager.IL2CPPInteropAssemblyPath}");
            // Logger.Log(LogLevel.Debug, $"BepInEx root path: {Paths.BepInExRootPath}");
            
            RLog.Msg($"Running under Unity {UnityInfo.Version}");
            RLog.Msg($"Runtime version: {Environment.Version}");
            RLog.Msg($"Runtime information: {RuntimeInformation.FrameworkDescription}");
            
            RLog.Msg($"Game executable path: {LoaderEnvironment.GameExecutablePath}");
            RLog.Msg($"Interop assembly directory: {Il2CppInteropManager.IL2CPPInteropAssemblyPath}");
            RLog.Msg($"Redloader root path: {LoaderEnvironment.LoaderDirectory}");

            if (PlatformHelper.Is(Platform.Wine) && !Environment.Is64BitProcess)
            {
                if (!NativeLibrary.TryGetExport(NativeLibrary.Load("ntdll"), "RtlRestoreContext", out var _))
                {
                    RLog.Warning("Your wine version doesn't support CoreCLR properly, expect crashes! Upgrade to wine 7.16 or higher.");
                }
            }

            NativeLibrary.SetDllImportResolver(typeof(Il2CppInterop.Runtime.IL2CPP).Assembly, DllImportResolver);

            Il2CppInteropManager.Initialize();
            BootClock.Mark("interop manager");
            SplashWindow.SetProgressSteps(1);
            
            using (var assemblyPatcher = new AssemblyPatcher((data, _) => Assembly.Load(data)))
            {
                assemblyPatcher.AddPatchersFromDirectory(LoaderEnvironment.PatcherPluginPath);

                RLog.Msg($"{assemblyPatcher.PatcherContext.PatcherPlugins.Count} patcher{(assemblyPatcher.PatcherContext.PatcherPlugins.Count == 1 ? "" : "s")} loaded");

                // SotF Mods Launcher: without patchers, reading every interop assembly for them is wasted (0.1-0.5 s)
                if (assemblyPatcher.PatcherContext.PatcherPlugins.Count > 0)
                {
                    assemblyPatcher.LoadAssemblyDirectories(Il2CppInteropManager.IL2CPPInteropAssemblyPath);

                    RLog.Msg($"{assemblyPatcher.PatcherContext.PatcherPlugins.Count} assemblies discovered");

                    assemblyPatcher.PatchAndLoad();
                }
            }
            
            SplashWindow.SetProgressSteps(2);
            BootClock.Mark("assembly patcher");

            // the heavy part of the chainloader start, while the player is still in the menu
            if (launcher) System.Threading.Tasks.Task.Run(Il2CppInteropManager.PreloadInteropAssemblies);


            // Logger.Listeners.Remove(PreloaderLog);


            Chainloader = new IL2CPPChainloader();

            Chainloader.Initialize();
            BootClock.Mark("chainloader initialized");
        }
        catch (Exception ex)
        {
            // Log.Log(LogLevel.Fatal, ex);
            RLog.Error(ex);

            throw;
        }
    }

    /// <summary>Called by the chainloader right before mods are read. False: start without mods.</summary>
    internal static bool AwaitLauncher()
    {
        if (!LauncherWindow.Active) return true;
        // the game does not wait for PLAY: it goes on to its (hidden) title screen with the active profile's mods,
        // and a menu change to them restarts it at PLAY (Speculative)
        LauncherWindow.WaitReady();
        if (Profiles.IsVanilla(Profiles.Active)) LoaderEnvironment.UseModsDirectory(Profiles.EmptyMods);
        Session.Acknowledge();
        Session.Begin();
        Speculative.Started();
        GameBridge.WatchScenes();
        LoadBoost.Watch();
        HiddenPacing.Watch();
        Launcher.ModSettings.Watch();
        GlobalEvents.OnApplicationLateStart.Subscribe(GameBridge.Attach);
        return true;
    }

    private static IntPtr DllImportResolver(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName == "GameAssembly")
        {
            return NativeLibrary.Load(Il2CppInteropManager.GameAssemblyPath, assembly, searchPath);
        }

        return IntPtr.Zero;
    }
}
