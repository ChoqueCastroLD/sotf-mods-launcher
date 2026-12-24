using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using RedLoader.Bootstrap;
using RedLoader.Unity.IL2CPP.Hook;
using RedLoader.Unity.IL2CPP.UnityEngine;
using RedLoader.Unity.IL2CPP.Utils;
using Il2CppInterop.Runtime.InteropTypes;
using RedLoader;
using RedLoader.Bootstrap;
using RedLoader.Scripting;
using RedLoader.Support;
using RedLoader.Support.Preferences;
using RedLoader.Utils;
using UnityEngine;
using Color = System.Drawing.Color;

namespace RedLoader.Unity.IL2CPP;

public class IL2CPPChainloader : BaseChainloader
{
    private static RuntimeInvokeDetourDelegate originalInvoke;

    private static INativeDetour RuntimeInvokeDetour { get; set; }

    public static IL2CPPChainloader Instance { get; set; }

    /// <summary>
    ///     Register and add a Unity Component (for example MonoBehaviour) into Redloader global manager.
    ///     Automatically registers the type with Il2Cpp type system if it isn't initialised already.
    /// </summary>
    /// <typeparam name="T">Type of the component to add.</typeparam>
    public static T AddUnityComponent<T>() where T : Il2CppObjectBase => AddUnityComponent(typeof(T)).Cast<T>();

    /// <summary>
    ///     Register and add a Unity Component (for example MonoBehaviour) into BepInEx global manager.
    ///     Automatically registers the type with Il2Cpp type system if it isn't initialised already.
    /// </summary>
    /// <param name="t">Type of the component to add</param>
    public static Il2CppObjectBase AddUnityComponent(Type t) => Il2CppUtils.AddComponent(t);

    /// <summary>
    ///     Occurs after a plugin is instantiated and just before <see cref="BasePlugin.Load"/> is called.
    /// </summary>
    // public event Action<PluginInfo, Assembly, ModBase> PluginLoad;

    public override void Initialize(string gameExePath = null)
    {
        base.Initialize(gameExePath);
        Instance = this;

        if (!NativeLibrary.TryLoad("GameAssembly", typeof(IL2CPPChainloader).Assembly, null, out var il2CppHandle))
        {
            // Logger.Log(LogLevel.Fatal,
            //            "Could not locate Il2Cpp game assembly (GameAssembly.dll, UserAssembly.dll or libil2cpp.so). The game might be obfuscated or use a yet unsupported build of Unity.");
            RLog.Error("Could not locate Il2Cpp game assembly (GameAssembly.dll, UserAssembly.dll or libil2cpp.so). The game might be obfuscated or use a yet unsupported build of Unity.");
            return;
        }

        var runtimeInvokePtr = NativeLibrary.GetExport(il2CppHandle, "il2cpp_runtime_invoke");
        // PreloaderLogger.Log.Log(LogLevel.Debug, $"Runtime invoke pointer: 0x{runtimeInvokePtr.ToInt64():X}");
        RLog.Debug($"Runtime invoke pointer: 0x{runtimeInvokePtr.ToInt64():X}");
        RuntimeInvokeDetourDelegate invokeMethodDetour = OnInvokeMethod;

        RuntimeInvokeDetour =
            INativeDetour.CreateAndApply(runtimeInvokePtr, invokeMethodDetour, out originalInvoke);
        // PreloaderLogger.Log.Log(LogLevel.Debug, "Runtime invoke patched");
        RLog.Debug("Runtime invoke patched");
        // on the main thread, before Unity sets up graphics (the first il2cpp invoke can come from a loading thread)
        RedLoader.Launcher.NvSettingsShare.Install();
    }

    private static IntPtr OnInvokeMethod(IntPtr method, IntPtr obj, IntPtr parameters, IntPtr exc)
    {
        RedLoader.Launcher.FmodBatch.Install();
        var methodName = Marshal.PtrToStringAnsi(Il2CppInterop.Runtime.IL2CPP.il2cpp_method_get_name(method));

        var unhook = false;

        if (methodName == "Internal_ActiveSceneChanged")
            try
            {
                unhook = true;
                RedLoader.Launcher.JitStats.MainThread();
                RedLoader.Launcher.BootClock.Mark("first scene active (Unity's own start)");
                RedLoader.Launcher.NvSettingsShare.StartupDone();
                // Harmony was set up while Unity started (ConsoleSetOutFix); the two speed-ups patch with it now
                try { RedLoader.Preloader.RuntimeFixes.ConsoleSetOutFix.Warmup?.Wait(); } catch { }
                RedLoader.Launcher.TokenCache.Apply();
                RedLoader.Launcher.DelegateTypeCache.Apply();
                RedLoader.Launcher.BootClock.Mark("harmony ready + speed-ups");

                Il2CppInteropManager.PreloadInteropAssemblies();
                RedLoader.Launcher.BootClock.Mark("interop preload");
                SplashWindow.SetProgressSteps(3);
                
                if (Environment.GetEnvironmentVariable("REDLOADER_HOOKTIMES") == "1") RedLoader.Launcher.HookTimes.Run();
                RedLoader.Launcher.HookCache.Apply();
                RedLoader.Launcher.BootClock.Mark("il2cpp hooks");
                SceneHandler.Init();
                RedLoader.Launcher.BootClock.Mark("scene events");
                GlobalBehaviour.Init();
                RedLoader.Launcher.HookCache.Save();
                RedLoader.Launcher.BootClock.Mark("scene handler + global behaviour");

                // SotF Mods Launcher: picks the mods of the profile in use
                if (!Preloader.AwaitLauncher()) throw new OperationCanceledException("started without mods");
                RedLoader.Launcher.BootClock.Mark("launcher choice");

                // TODO: Better implementation of this
                var sdk = Assembly.LoadFrom(Path.Combine(LoaderEnvironment.LoaderAssemblyDirectory, "SonsSdk.dll"));
                ModProcessor = (IModProcessor)Activator.CreateInstance(sdk.DefinedTypes.First(x=>typeof(IModProcessor).IsAssignableFrom(x)));

                RedLoader.Launcher.BootClock.Mark("sdk assembly");
                Instance.Execute();
                RedLoader.Launcher.BootClock.Mark("mods loaded and initialized");
                RedLoader.Launcher.JitProfile.ModsLoaded();
                SplashWindow.SetProgressSteps(4);
                
                GlobalEvents.OnApplicationStart.Invoke();
                RedLoader.Launcher.BootClock.Mark("OnApplicationStart");
                RegisterTypeInIl2Cpp.SetReady();
                RedLoader.Launcher.PatchTimes.Apply();
                RedLoader.Launcher.BootClock.Mark("injected types registered");
                GlobalEvents.MelonHarmonyInit.Invoke();
                RedLoader.Launcher.BootClock.Mark("Harmony patches");
                RedLoader.Launcher.PatchTimes.Report();
                
                UnityMappers.RegisterMappers();
                
                if(CorePreferences.RedirectUnityLogs.Value)
                    UnityPatches.CreateAndApply();
                
                RedLoader.Launcher.BootClock.Mark("mappers + unity patches");
                ModProcessor.InitAfterUnity();
                RedLoader.Launcher.BootClock.Mark("sdk InitAfterUnity");
                SplashWindow.SetProgressSteps(5);
                
                if(CorePreferences.EnableScriptLoader.Value)
                    RedScriptManager.Init();
            }
            catch (Exception ex)
            {
                // Logger.Log(LogLevel.Fatal, "Unable to execute IL2CPP chainloader");
                // Logger.Log(LogLevel.Error, ex);
                RLog.Error("Unable to execute IL2CPP chainloader");
                RLog.Error(ex);
            }

        var result = originalInvoke(method, obj, parameters, exc);

        if (unhook)
        {
            RedLoader.Launcher.JitProfile.Watch();
            RedLoader.Launcher.BootClock.Mark("first scene callback done");
            RuntimeInvokeDetour.Dispose();

            // PreloaderLogger.Log.Log(LogLevel.Debug, "Runtime invoke unpatched");
            RLog.Debug("Runtime invoke unpatched");
        }

        return result;
    }

    protected override void InitializeLoggers()
    {
        base.InitializeLoggers();

        // if (!ConfigDiskWriteUnityLog.Value) DiskLogListener.BlacklistedSources.Add("Unity");

        // ChainloaderLogHelper.RewritePreloaderLogs();

        // Logger.Sources.Add(new IL2CPPLogSource());
    }

    // public override ModBase LoadPlugin(PluginInfo pluginInfo, Assembly pluginAssembly)
    // {
    //     var type = pluginAssembly.GetType(pluginInfo.TypeName);
    //
    //     var pluginInstance = (ModBase) Activator.CreateInstance(type);
    //
    //     PluginLoad?.Invoke(pluginInfo, pluginAssembly, pluginInstance);
    //     //pluginInstance.Load();
    //
    //     return pluginInstance;
    // }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr RuntimeInvokeDetourDelegate(IntPtr method, IntPtr obj, IntPtr parameters, IntPtr exc);
}
