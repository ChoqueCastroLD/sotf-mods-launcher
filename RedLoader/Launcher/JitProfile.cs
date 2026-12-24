using System;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// The runtime's own multicore JIT: a start records which methods get compiled (from the mods being loaded to the
/// title, then the first world load), and the next start compiles them ahead on a spare core, so Unity's main thread
/// finds them ready instead of stopping to compile them (about 1–3 s of a world load went to compiling the game's
/// interop code, SonsSdk and the mods on the main thread). Profiles live in _RedLoader/cache/jit. A profile stays
/// open until the point it is meant for is reached (the runtime itself would close it 12 s after its first method,
/// and handing out what was compiled ahead stops with it): its write timer is the one call to SetThreadpoolTimer from
/// coreclr with exactly 12 s and a 2 s window, and is not armed. Off with REDLOADER_NO_JITPROFILE=1.
/// </summary>
internal static unsafe class JitProfile
{
    static bool on, bootStarted, loadStarted, loadDone;
    static readonly object gate = new();

    public static void Begin()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("REDLOADER_NO_JITPROFILE") == "1" || Environment.ProcessorCount < 2 ||
                LoaderEnvironment.IsDedicatedServer || !Environment.Is64BitProcess || !OperatingSystem.IsWindows()) return;
            if (!KeepProfilesOpen()) return;
            var dir = Path.Combine(LoaderEnvironment.LoaderDirectory, "cache", "jit");
            Directory.CreateDirectory(dir);
            // profiles of mod sets not used for a month go
            foreach (var f in Directory.GetFiles(dir, "*.jitprofile"))
                try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(30)) File.Delete(f); } catch { }
            ProfileOptimization.SetProfileRoot(dir);
            on = true;
        }
        catch (Exception e) { RLog.Warning("[Launcher] jit profile: " + e.Message); }
    }

    /// <summary>All mods are loaded (every assembly the start-up uses is in, so the runtime never loads one ahead).
    /// Each set of mods has its own profiles (a profile of other mods stops at the first mod that is not there).</summary>
    public static void ModsLoaded()
    {
        if (!on || bootStarted) return;
        bootStarted = true;
        try
        {
            var mods = Path.GetFullPath(LoaderEnvironment.ModsDirectory);
            var names = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location) && Path.GetFullPath(a.Location).StartsWith(mods, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.GetName().Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
            uint h = 2166136261;
            foreach (var c in string.Join("|", names).ToLowerInvariant()) h = (h ^ c) * 16777619;
            key = h.ToString("x8");
        }
        catch { key = "mods"; }
        Start($"boot-{key}.jitprofile");
    }

    static string key = "mods";

    /// <summary>After mods are loaded: the title (SonsSdk set up), the first world load and the player in the world.</summary>
    public static void Watch()
    {
        if (!on) return;
        try
        {
            var sdk = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SonsSdk");
            var events = sdk?.GetType("SonsSdk.SdkEvents");
            (events?.GetField("OnSdkInitialized")?.GetValue(null) as MelonEvent)?.Subscribe(TitleReady, unsubscribeOnFirstInvocation: true);
            var spawned = (events?.GetField("OnAfterSpawn")?.GetValue(null) ?? events?.GetField("OnGameStart")?.GetValue(null)) as MelonEvent;
            spawned?.Subscribe(InWorld, unsubscribeOnFirstInvocation: true);
            LemonAction<int, string> loaded = (_, name) => { if (name == "SonsMainLoading") LoadBegins(); };
            GlobalEvents.OnSceneWasLoaded.Subscribe(loaded);
        }
        catch (Exception e) { RLog.Warning("[Launcher] jit profile: " + e.Message); }
    }

    /// <summary>The title is up: the start-up profile is written a little later (the mods' own title set-up runs a
    /// frame each after this), unless a load started meanwhile (that writes it too).</summary>
    static void TitleReady()
    {
        System.Threading.Tasks.Task.Delay(8000).ContinueWith(_ => { lock (gate) if (!loadStarted) Stop(); });
    }

    /// <summary>The first world load of this start begins.</summary>
    static void LoadBegins()
    {
        lock (gate)
        {
            if (loadStarted) return;
            loadStarted = true;
        }
        Start($"load-{key}.jitprofile");
    }

    /// <summary>In the world: the load profile is written.</summary>
    static void InWorld()
    {
        if (!loadStarted || loadDone) return;
        loadDone = true;
        lock (gate) Stop();
    }

    static void Start(string name)
    {
        try { ProfileOptimization.StartProfile(name); }
        catch (Exception e) { RLog.Warning("[Launcher] jit profile: " + e.Message); }
    }

    static void Stop()
    {
        try { ProfileOptimization.StartProfile(null); }
        catch (Exception e) { RLog.Warning("[Launcher] jit profile: " + e.Message); }
    }

    // ------------------------------------------------------------ coreclr's 12 s profile write timer, not armed

    static bool KeepProfilesOpen()
    {
        var core = GetModuleHandle("coreclr.dll");
        if (core == IntPtr.Zero) return false;
        var slot = ImportSlot((byte*)core, "KERNEL32.dll", "SetThreadpoolTimer");
        if (slot == null) return false;
        // rcx timer, rdx due time (FILETIME*), r8d period, r9d window: a relative 12 s due time with a 2000 ms window
        // is the multicore JIT's profile writer (MulticoreJitRecorder::PreRecordFirstMethod); it is passed on with no
        // due time, which leaves the new timer unarmed. Every other call goes straight on.
        var code = new byte[]
        {
            0x48, 0x85, 0xD2,                         // test rdx, rdx
            0x74, 0x1A,                               // jz orig
            0x41, 0x81, 0xF9, 0xD0, 0x07, 0, 0,       // cmp r9d, 2000
            0x75, 0x11,                               // jne orig
            0x49, 0xBA, 0, 0, 0, 0, 0, 0, 0, 0,       // mov r10, -120000000 (12 s in 100 ns units, relative)
            0x4C, 0x39, 0x12,                         // cmp [rdx], r10
            0x75, 0x02,                               // jne orig
            0x31, 0xD2,                               // xor edx, edx
            0xFF, 0x25, 0, 0, 0, 0,                   // orig: jmp [rip]
            0, 0, 0, 0, 0, 0, 0, 0,                   // SetThreadpoolTimer
        };
        if (code.Length != 45) return false;
        BitConverter.GetBytes(-120_000_000L).CopyTo(code, 16);
        BitConverter.GetBytes((long)*slot).CopyTo(code, 37);
        var page = VirtualAlloc(IntPtr.Zero, 64, 0x3000, 0x04); // MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE
        if (page == IntPtr.Zero) return false;
        Marshal.Copy(code, 0, page, code.Length);
        VirtualProtect(page, 64, 0x20, out _); // PAGE_EXECUTE_READ
        FlushInstructionCache(GetCurrentProcess(), page, 64);
        if (!VirtualProtect((IntPtr)slot, 8, 0x04, out var old)) return false;
        *slot = page;
        VirtualProtect((IntPtr)slot, 8, old, out _);
        return true;
    }

    /// <summary>The import address table slot of dll!function in a loaded module, or null.</summary>
    static IntPtr* ImportSlot(byte* module, string dll, string function)
    {
        var nt = module + *(int*)(module + 0x3C);
        if (*(uint*)nt != 0x4550 || *(ushort*)(nt + 24) != 0x20B) return null; // "PE\0\0", PE32+
        var rva = *(uint*)(nt + 24 + 112 + 8); // optional header, data directory 1 (imports)
        if (rva == 0) return null;
        for (var d = module + rva; *(uint*)(d + 12) != 0; d += 20)
        {
            if (!string.Equals(Ascii(module + *(uint*)(d + 12)), dll, StringComparison.OrdinalIgnoreCase)) continue;
            var names = (ulong*)(module + (*(uint*)d != 0 ? *(uint*)d : *(uint*)(d + 16)));
            var iat = (IntPtr*)(module + *(uint*)(d + 16));
            for (var i = 0; names[i] != 0; i++)
            {
                if ((names[i] >> 63) != 0) continue; // by ordinal
                if (Ascii(module + (uint)names[i] + 2) == function) return iat + i;
            }
        }
        return null;
    }

    static string Ascii(byte* p)
    {
        var n = 0;
        while (p[n] != 0 && n < 256) n++;
        return Encoding.ASCII.GetString(p, n);
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32")] static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protect);
    [DllImport("kernel32")] static extern bool VirtualProtect(IntPtr address, nuint size, uint protect, out uint old);
    [DllImport("kernel32")] static extern bool FlushInstructionCache(IntPtr process, IntPtr address, nuint size);
    [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
}
