using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using RedLoader.Unity.IL2CPP.Hook;
using RedLoader.Unity.IL2CPP.Hook.Dobby;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// At the first scene the game loads all its FMOD banks (85) one at a time, each a blocking loadBankFile: FMOD hands
/// the load to its own threads and the caller waits 30-60 ms per bank for the round trip, about 4 s on the main thread
/// before the first frame. Here, inside the game's FMOD_StudioSystem.LoadBanks, the same loads are queued without
/// waiting and FMOD's queue is flushed once at the end (it runs in order), so every bank is loaded before LoadBanks
/// returns, in about 0.5 s. Right after each load the game asks the bank for its path only to report errors; while a
/// bank is still loading that answer is "no path" (what FMOD says for banks without one) instead of "not ready".
/// The same file twice still goes FMOD's usual way. Skipped when something waits on the banks-loaded callback.
/// Off with REDLOADER_NO_FMODBATCH=1. Not on the dedicated server.
/// </summary>
internal static unsafe class FmodBatch
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void LoadBanksFn(IntPtr self, IntPtr method);

    const uint NonBlocking = 1;
    const int StateLoaded = 3, EventNotFound = 74;

    static bool tried, batching;
    static INativeDetour detour;
    static LoadBanksFn original;
    static IntPtr callbackField;
    static nint loadAt, pathAt, flushAt, stateAt, system;
    static delegate* unmanaged<nint, byte*, uint, nint*, int> loadOrig;
    static delegate* unmanaged<nint, byte*, int, int*, int> pathOrig;
    static int thread;
    static readonly HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<nint> queued = new();
    static readonly List<(nint bank, string file)> order = new();

    /// <summary>From the first il2cpp invoke (il2cpp is up; the first scene, which loads the banks, is not).</summary>
    public static void Install()
    {
        if (tried) return;
        tried = true;
        if (Environment.GetEnvironmentVariable("REDLOADER_NO_FMODBATCH") == "1" || LoaderEnvironment.IsDedicatedServer) return;
        try
        {
            var ga = NativeLibrary.Load("GameAssembly");
            var domainGet = (delegate* unmanaged[Cdecl]<IntPtr>)NativeLibrary.GetExport(ga, "il2cpp_domain_get");
            var open = (delegate* unmanaged[Cdecl]<IntPtr, byte*, IntPtr>)NativeLibrary.GetExport(ga, "il2cpp_domain_assembly_open");
            var image = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)NativeLibrary.GetExport(ga, "il2cpp_assembly_get_image");
            var cls = (delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, IntPtr>)NativeLibrary.GetExport(ga, "il2cpp_class_from_name");
            var method = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int, IntPtr>)NativeLibrary.GetExport(ga, "il2cpp_class_get_method_from_name");
            var fieldOf = (delegate* unmanaged[Cdecl]<IntPtr, byte*, IntPtr>)NativeLibrary.GetExport(ga, "il2cpp_class_get_field_from_name");

            var domain = domainGet();
            var asm = IntPtr.Zero;
            foreach (var name in new[] { "FMOD.Unity", "FMOD.Unity.dll" })
            {
                fixed (byte* n = Ascii(name)) asm = open(domain, n);
                if (asm != IntPtr.Zero) break;
            }
            if (asm == IntPtr.Zero) return;
            IntPtr klass, loadBanks;
            fixed (byte* ns = Ascii("")) fixed (byte* n = Ascii("FMOD_StudioSystem")) klass = cls(image(asm), ns, n);
            if (klass == IntPtr.Zero) return;
            fixed (byte* n = Ascii("LoadBanks")) loadBanks = method(klass, n, 0);
            fixed (byte* n = Ascii("OnLoadedBanksCallback")) callbackField = fieldOf(klass, n);
            if (loadBanks == IntPtr.Zero || callbackField == IntPtr.Zero) return;
            var code = *(IntPtr*)loadBanks; // MethodInfo.methodPointer
            if (code == IntPtr.Zero) return;
            detour = INativeDetour.CreateAndApply(code, (LoadBanksFn)OnLoadBanks, out original);
        }
        catch (Exception e) { RLog.Warning("[Launcher] FMOD bank batch: " + e.Message); }
    }

    static void OnLoadBanks(IntPtr self, IntPtr method)
    {
        bool batch;
        try { batch = Begin(); }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] FMOD bank batch: " + e.Message);
            batch = false;
        }
        if (!batch)
        {
            original(self, method);
            return;
        }
        var sw = Stopwatch.StartNew();
        try { original(self, method); }
        finally { End(sw); }
    }

    static bool Begin()
    {
        IntPtr waiting = IntPtr.Zero;
        il2cpp_field_static_get_value(callbackField, &waiting);
        if (waiting != IntPtr.Zero) return false; // something runs on "banks loaded": the game's own way
        var mod = GetModuleHandleW("fmodstudio.dll");
        if (mod == 0
            || !NativeLibrary.TryGetExport(mod, "FMOD_Studio_System_LoadBankFile", out loadAt)
            || !NativeLibrary.TryGetExport(mod, "FMOD_Studio_Bank_GetPath", out pathAt)
            || !NativeLibrary.TryGetExport(mod, "FMOD_Studio_System_FlushCommands", out flushAt)
            || !NativeLibrary.TryGetExport(mod, "FMOD_Studio_Bank_GetLoadingState", out stateAt))
            return false;
        nint load = 0, path = 0;
        if (DobbyLib.Prepare(loadAt, (nint)(delegate* unmanaged<nint, byte*, uint, nint*, int>)&OnLoadBankFile, &load) != 0 || load == 0)
            return false;
        if (DobbyLib.Prepare(pathAt, (nint)(delegate* unmanaged<nint, byte*, int, int*, int>)&OnGetPath, &path) != 0 || path == 0)
        {
            DobbyLib.Destroy(loadAt);
            return false;
        }
        loadOrig = (delegate* unmanaged<nint, byte*, uint, nint*, int>)load; // set before the hooks go live
        pathOrig = (delegate* unmanaged<nint, byte*, int, int*, int>)path;
        thread = GetCurrentThreadId();
        files.Clear();
        queued.Clear();
        order.Clear();
        system = 0;
        batching = true;
        if (DobbyLib.Commit(loadAt) != 0 || DobbyLib.Commit(pathAt) != 0)
        {
            batching = false;
            DobbyLib.Destroy(loadAt);
            DobbyLib.Destroy(pathAt);
            return false;
        }
        return true;
    }

    static void End(Stopwatch sw)
    {
        batching = false;
        var failed = 0;
        try
        {
            if (system != 0) ((delegate* unmanaged<nint, int>)flushAt)(system); // every queued load done, in order
            foreach (var (bank, file) in order)
            {
                int state = 0;
                var r = ((delegate* unmanaged<nint, int*, int>)stateAt)(bank, &state);
                if (state == StateLoaded) continue;
                failed++;
                RLog.Warning($"[Launcher] FMOD bank {Path.GetFileName(file)} did not load (state {state}, result {r})");
            }
        }
        catch (Exception e) { RLog.Warning("[Launcher] FMOD bank batch: " + e.Message); }
        finally
        {
            DobbyLib.Destroy(loadAt);
            DobbyLib.Destroy(pathAt);
        }
        RLog.Msg($"[Launcher] FMOD banks: {order.Count} loaded together in {sw.Elapsed.TotalSeconds:F2} s{(failed > 0 ? $", {failed} failed" : "")}");
    }

    [UnmanagedCallersOnly]
    static int OnLoadBankFile(nint sys, byte* file, uint flags, nint* bank)
    {
        var queue = false;
        try
        {
            queue = batching && file != null && bank != null && (flags & NonBlocking) == 0 && GetCurrentThreadId() == thread
                    && files.Add(Marshal.PtrToStringUTF8((nint)file) ?? "");
        }
        catch { }
        if (!queue) return loadOrig(sys, file, flags, bank);
        var r = loadOrig(sys, file, flags | NonBlocking, bank);
        if (r == 0 && *bank != 0)
        {
            system = sys;
            queued.Add(*bank);
            order.Add((*bank, Marshal.PtrToStringUTF8((nint)file) ?? ""));
        }
        return r;
    }

    [UnmanagedCallersOnly]
    static int OnGetPath(nint bank, byte* path, int size, int* retrieved)
    {
        if (batching && queued.Contains(bank)) return EventNotFound; // still loading: "no path" rather than "not ready"
        return pathOrig(bank, path, size, retrieved);
    }

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern void il2cpp_field_static_get_value(IntPtr field, void* value);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    static extern nint GetModuleHandleW(string name);

    [DllImport("kernel32")]
    static extern int GetCurrentThreadId();

    static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s + "\0");
}
