using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using RedLoader.Unity.IL2CPP.Hook.Dobby;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// On NVIDIA cards the DLSS start (NGX, set up by HDRP before the first frame) reads the driver's settings database
/// (DRS) four times on the main thread: NGX's own session, two look-ups of the game's profile and DLSS's own session,
/// 0.3 to 1.5 s each, about 3 s in all. Here the database is read once on a background thread as soon as the loader
/// starts, and until the first scene is up those main-thread reads get that session: same file, same answers. NGX and
/// DLSS only read them. A session that changes or saves settings first gets its own real read, so no change ever goes
/// to the shared copy, and sharing stops for good. NVIDIA's code reaches these hooks through small native jumps: once the
/// game is up, a session NGX keeps gets its own read (in the background) and the jumps go straight to the driver, so no
/// .NET code is left on any NVIDIA path afterwards (nor at exit, after .NET is gone).
/// OFF since 1.7.4, for tests only with REDLOADER_NVSHARE=1: with it (1.7.2-1.7.3) the game ended silently in its very
/// first scene on GeForce cards without DLSS (GTX 9xx-16xx, MX), at every start of those players (their game logs stop
/// at the first "Unloading 6 Unused Serialized files", no crash report of Unity's); 1.7.0-1.7.1 started fine there.
/// REDLOADER_NVTIMES=1 logs each call. Never on the dedicated server, nor without the NVIDIA driver (no nvapi64.dll).
/// </summary>
internal static unsafe class NvSettingsShare
{
    const uint IdInitialize = 0x0150E828, IdCreateSession = 0x0694D52E, IdLoad = 0x375DBD6B, IdDestroy = 0xDAD9CFF8;

    enum Kind { Load, Destroy, Read, Write, FromFile }

    // NvAPI_DRS_* that take a session first (ids from nvapi_interface.h; 0xA782EA46 is the driver's second way to read
    // the database: the same loader as LoadSettings, NGX uses it for its profile look-up)
    static readonly (uint id, Kind kind, string name)[] Table =
    {
        (0x375DBD6B, Kind.Load, "LoadSettings"),
        (0xA782EA46, Kind.Load, "LoadSettings2"),
        (0xDAD9CFF8, Kind.Destroy, "DestroySession"),
        (0xDA8466A0, Kind.Read, "GetBaseProfile"),
        (0x617BFF9F, Kind.Read, "GetCurrentGlobalProfile"),
        (0x1DAE4FBC, Kind.Read, "GetNumProfiles"),
        (0x2BE25DF8, Kind.Read, "SaveSettingsToFile"),
        (0x61CD6FD6, Kind.Read, "GetProfileInfo"),
        (0x7E4A9A0B, Kind.Read, "FindProfileByName"),
        (0xBC371EE0, Kind.Read, "EnumProfiles"),
        (0xEEE566B2, Kind.Read, "FindApplicationByName"),
        (0xED1F8C69, Kind.Read, "GetApplicationInfo"),
        (0x73BF8338, Kind.Read, "GetSetting"),
        (0x7FA2173A, Kind.Read, "EnumApplications"),
        (0xAE3039DA, Kind.Read, "EnumSettings"),
        (0xFCBC7E14, Kind.Write, "SaveSettings"),
        (0x5927B094, Kind.Write, "RestoreAllDefaults"),
        (0x17093206, Kind.Write, "DeleteProfile"),
        (0x1C89C5DF, Kind.Write, "SetCurrentGlobalProfile"),
        (0xFA5F6134, Kind.Write, "RestoreProfileDefault"),
        (0xCC176068, Kind.Write, "CreateProfile"),
        (0x16ABD3A9, Kind.Write, "SetProfileInfo"),
        (0x4347A9DE, Kind.Write, "CreateApplication"),
        (0xC5EA85A1, Kind.Write, "DeleteApplicationEx"),
        (0x2C694BC6, Kind.Write, "DeleteApplication"),
        (0x577DD202, Kind.Write, "SetSetting"),
        (0x53F0381E, Kind.Write, "RestoreProfileDefaultSetting"),
        (0xE4A26362, Kind.Write, "DeleteProfileSetting"),
        (0xD3EDE889, Kind.FromFile, "LoadSettingsFromFile"),
    };

    static readonly nint[] orig = new nint[Table.Length];
    // the .NET side of each jump: the wrappers below, then the nvapi_QueryInterface hook
    static readonly nint[] managed =
    {
        (nint)(delegate* unmanaged<nint, int>)&W0, (nint)(delegate* unmanaged<nint, int>)&W1,
        (nint)(delegate* unmanaged<nint, int>)&W2, (nint)(delegate* unmanaged<nint, nint, int>)&W3,
        (nint)(delegate* unmanaged<nint, nint, int>)&W4, (nint)(delegate* unmanaged<nint, nint, int>)&W5,
        (nint)(delegate* unmanaged<nint, nint, int>)&W6, (nint)(delegate* unmanaged<nint, nint, nint, int>)&W7,
        (nint)(delegate* unmanaged<nint, nint, nint, int>)&W8, (nint)(delegate* unmanaged<nint, nint, nint, int>)&W9,
        (nint)(delegate* unmanaged<nint, nint, nint, nint, int>)&W10, (nint)(delegate* unmanaged<nint, nint, nint, nint, int>)&W11,
        (nint)(delegate* unmanaged<nint, nint, nint, nint, int>)&W12, (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, int>)&W13,
        (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, int>)&W14, (nint)(delegate* unmanaged<nint, int>)&W15,
        (nint)(delegate* unmanaged<nint, int>)&W16, (nint)(delegate* unmanaged<nint, nint, int>)&W17,
        (nint)(delegate* unmanaged<nint, nint, int>)&W18, (nint)(delegate* unmanaged<nint, nint, int>)&W19,
        (nint)(delegate* unmanaged<nint, nint, nint, int>)&W20, (nint)(delegate* unmanaged<nint, nint, nint, int>)&W21,
        (nint)(delegate* unmanaged<nint, nint, nint, int>)&W22, (nint)(delegate* unmanaged<nint, nint, nint, int>)&W23,
        (nint)(delegate* unmanaged<nint, nint, nint, int>)&W24, (nint)(delegate* unmanaged<nint, nint, nint, int>)&W25,
        (nint)(delegate* unmanaged<nint, nint, nint, int>)&W26, (nint)(delegate* unmanaged<nint, nint, nint, int>)&W27,
        (nint)(delegate* unmanaged<nint, nint, int>)&W28, (nint)(delegate* unmanaged<uint, nint>)&OnQuery,
    };

    [UnmanagedCallersOnly] static int W0(nint h) => Load(0, h);
    [UnmanagedCallersOnly] static int W1(nint h) => Load(1, h);
    [UnmanagedCallersOnly] static int W2(nint h) => Destroy(2, h);
    [UnmanagedCallersOnly] static int W3(nint h, nint a) => Read(3, h, a, 0, 0, 0);
    [UnmanagedCallersOnly] static int W4(nint h, nint a) => Read(4, h, a, 0, 0, 0);
    [UnmanagedCallersOnly] static int W5(nint h, nint a) => Read(5, h, a, 0, 0, 0);
    [UnmanagedCallersOnly] static int W6(nint h, nint a) => Read(6, h, a, 0, 0, 0);
    [UnmanagedCallersOnly] static int W7(nint h, nint a, nint b) => Read(7, h, a, b, 0, 0);
    [UnmanagedCallersOnly] static int W8(nint h, nint a, nint b) => Read(8, h, a, b, 0, 0);
    [UnmanagedCallersOnly] static int W9(nint h, nint a, nint b) => Read(9, h, a, b, 0, 0);
    [UnmanagedCallersOnly] static int W10(nint h, nint a, nint b, nint c) => Read(10, h, a, b, c, 0);
    [UnmanagedCallersOnly] static int W11(nint h, nint a, nint b, nint c) => Read(11, h, a, b, c, 0);
    [UnmanagedCallersOnly] static int W12(nint h, nint a, nint b, nint c) => Read(12, h, a, b, c, 0);
    [UnmanagedCallersOnly] static int W13(nint h, nint a, nint b, nint c, nint d) => Read(13, h, a, b, c, d);
    [UnmanagedCallersOnly] static int W14(nint h, nint a, nint b, nint c, nint d) => Read(14, h, a, b, c, d);
    [UnmanagedCallersOnly] static int W15(nint h) => Write(15, h, 0, 0);
    [UnmanagedCallersOnly] static int W16(nint h) => Write(16, h, 0, 0);
    [UnmanagedCallersOnly] static int W17(nint h, nint a) => Write(17, h, a, 0);
    [UnmanagedCallersOnly] static int W18(nint h, nint a) => Write(18, h, a, 0);
    [UnmanagedCallersOnly] static int W19(nint h, nint a) => Write(19, h, a, 0);
    [UnmanagedCallersOnly] static int W20(nint h, nint a, nint b) => Write(20, h, a, b);
    [UnmanagedCallersOnly] static int W21(nint h, nint a, nint b) => Write(21, h, a, b);
    [UnmanagedCallersOnly] static int W22(nint h, nint a, nint b) => Write(22, h, a, b);
    [UnmanagedCallersOnly] static int W23(nint h, nint a, nint b) => Write(23, h, a, b);
    [UnmanagedCallersOnly] static int W24(nint h, nint a, nint b) => Write(24, h, a, b);
    [UnmanagedCallersOnly] static int W25(nint h, nint a, nint b) => Write(25, h, a, b);
    [UnmanagedCallersOnly] static int W26(nint h, nint a, nint b) => Write(26, h, a, b);
    [UnmanagedCallersOnly] static int W27(nint h, nint a, nint b) => Write(27, h, a, b);
    [UnmanagedCallersOnly] static int W28(nint h, nint a) => Write(28, h, a, 0);

    static readonly object gate = new(), use = new(), settle = new();
    static readonly Dictionary<nint, int> alias = new(); // a caller's session -> the load it asked for; served from `shared`
    static readonly ManualResetEventSlim ready = new(false);
    static delegate* unmanaged<uint, nint> query;
    static byte* code;  // one 16-byte jmp [slot] per entry (read/execute)
    static nint* slots; // where each jump goes: the .NET side, later the driver itself
    static nint destroyFn, shared;
    static volatile bool sharing, direct;
    static bool tried, active, times;
    static int mainThread, status = -1, reused;
    static double readStart, readMs, waitedMs;

    static int QueryJump => Table.Length;
    static nint Jump(int i) => (nint)(code + 16 * i);

    /// <summary>From the chainloader's start, on the main thread: long before HDRP starts DLSS.</summary>
    public static void Install()
    {
        if (tried) return;
        tried = true;
        // (off for everyone: see the summary)
        if (Environment.GetEnvironmentVariable("REDLOADER_NVSHARE") != "1" || LoaderEnvironment.IsDedicatedServer) return;
        times = Environment.GetEnvironmentVariable("REDLOADER_NVTIMES") == "1";
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvapi64.dll");
            if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out var nv)) return;
            if (!NativeLibrary.TryGetExport(nv, "nvapi_QueryInterface", out var qi)) return;
            if (!MakeJumps()) return;
            nint trampoline = 0;
            if (DobbyLib.Prepare(qi, Jump(QueryJump), &trampoline) != 0 || trampoline == 0) return;
            query = (delegate* unmanaged<uint, nint>)trampoline; // set before the hook goes live
            if (DobbyLib.Commit(qi) != 0) return;
            mainThread = GetCurrentThreadId();
            active = sharing = true;
            readStart = BootClock.Since;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Direct();
            new Thread(ReadShared) { IsBackground = true, Name = "NVIDIA settings read" }.Start();
        }
        catch (Exception e) { RLog.Warning("[Launcher] NVIDIA settings share: " + e.Message); }
    }

    /// <summary>The first scene is up: new reads are the driver's own again; kept sessions get theirs in the background.</summary>
    public static void StartupDone()
    {
        if (!active) return;
        active = false;
        sharing = false;
        if (GetCurrentThreadId() != mainThread) RLog.Warning("[Launcher] NVIDIA settings share: installed off the main thread");
        if (status == 0)
            RLog.Msg($"[Launcher] NVIDIA settings read once in the background ({readMs / 1000:F2} s from {readStart:F2} s); " +
                     $"DLSS start reused it {reused} time(s){(waitedMs > 1 ? $", waited {waitedMs / 1000:F2} s for it" : "")}");
        else if (ready.IsSet) RLog.Msg($"[Launcher] NVIDIA settings: background read failed ({status}), the driver read them as usual");
        new Thread(Settle) { IsBackground = true, Name = "NVIDIA settings settle" }.Start();
    }

    static bool MakeJumps()
    {
        var mem = (byte*)VirtualAlloc(0, 8192, 0x3000, 0x04); // commit + reserve, read/write
        if (mem == null) return false;
        code = mem;
        slots = (nint*)(mem + 4096);
        for (int i = 0; i < managed.Length; i++)
        {
            var p = code + 16 * i;
            p[0] = 0xFF; p[1] = 0x25; // jmp qword ptr [rip + rel32]
            *(int*)(p + 2) = (int)((byte*)(slots + i) - (p + 6));
            for (int k = 6; k < 16; k++) p[k] = 0xCC;
            slots[i] = managed[i];
        }
        uint old;
        if (!VirtualProtect((nint)code, 4096, 0x20, &old)) return false; // read/execute
        FlushInstructionCache(GetCurrentProcess(), (nint)code, 4096);
        return true;
    }

    /// <summary>Every jump straight to the driver: no .NET code on NVIDIA's calls from here on.</summary>
    static void Direct()
    {
        if (code == null || direct) return;
        direct = true;
        for (int i = 0; i < Table.Length; i++)
            if (orig[i] != 0) Volatile.Write(ref slots[i], orig[i]);
        Volatile.Write(ref slots[QueryJump], (nint)query);
    }

    static void ReadShared()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var init = query(IdInitialize);
            var r = init == 0 ? -1 : ((delegate* unmanaged<int>)init)();
            if (r == 0)
            {
                var create = query(IdCreateSession);
                var load = query(IdLoad);
                destroyFn = query(IdDestroy);
                if (create == 0 || load == 0 || destroyFn == 0) r = -3;
                else
                {
                    nint s = 0;
                    r = ((delegate* unmanaged<nint*, int>)create)(&s);
                    if (r == 0)
                    {
                        r = ((delegate* unmanaged<nint, int>)load)(s);
                        if (r != 0) ((delegate* unmanaged<nint, int>)destroyFn)(s);
                        else lock (gate)
                        {
                            if (sharing) shared = s;
                            else ((delegate* unmanaged<nint, int>)destroyFn)(s); // too late: the game is already up
                        }
                    }
                }
            }
            status = r;
        }
        catch { status = -2; }
        readMs = sw.Elapsed.TotalMilliseconds;
        ready.Set();
    }

    // after the first scene: each session NGX kept gets its own real read (off the main thread), then the shared one goes
    static void Settle()
    {
        var sw = Stopwatch.StartNew();
        var n = 0;
        try
        {
            if (!ready.IsSet) ready.Wait(60000);
            List<nint> left;
            lock (gate) left = new List<nint>(alias.Keys);
            foreach (var h in left)
            {
                lock (settle)
                {
                    int load;
                    lock (gate)
                        if (!alias.TryGetValue(h, out load)) continue;
                    Call(load, h, 0, 0, 0, 0);
                    lock (use) lock (gate) alias.Remove(h);
                    n++;
                }
            }
            lock (use) lock (gate)
            {
                if (shared != 0) ((delegate* unmanaged<nint, int>)destroyFn)(shared);
                shared = 0;
            }
            Direct();
            if (n > 0 || times) RLog.Msg($"[Launcher] NVIDIA settings: {n} kept session(s) read for themselves in the background ({sw.Elapsed.TotalSeconds:F2} s); calls go straight to the driver");
        }
        catch (Exception e) { RLog.Warning("[Launcher] NVIDIA settings settle: " + e.Message); }
    }

    [UnmanagedCallersOnly]
    static nint OnQuery(uint id)
    {
        var p = query(id);
        if (p == 0 || direct) return p;
        try
        {
            for (int i = 0; i < Table.Length; i++)
            {
                if (Table[i].id != id) continue;
                lock (gate)
                {
                    if (p == Jump(i)) return p;
                    if (orig[i] == 0) orig[i] = p;
                    return orig[i] == p ? Jump(i) : p; // another copy of nvapi: left alone
                }
            }
        }
        catch { }
        return p;
    }

    static int Load(int i, nint h)
    {
        if (h != 0 && sharing && GetCurrentThreadId() == mainThread)
        {
            var sw = Stopwatch.StartNew();
            if (!ready.IsSet) ready.Wait(15000);
            lock (gate)
            {
                if (sharing && shared != 0)
                {
                    waitedMs += sw.Elapsed.TotalMilliseconds;
                    alias[h] = i;
                    reused++;
                    Log($"{Table[i].name} at {BootClock.Since:F2} s: shared session (waited {sw.Elapsed.TotalMilliseconds:F0} ms)");
                    return 0;
                }
            }
        }
        lock (settle)
        {
            lock (gate) alias.Remove(h);
            return Call(i, h, 0, 0, 0, 0);
        }
    }

    static int Destroy(int i, nint h)
    {
        lock (settle)
        {
            lock (gate) alias.Remove(h);
            return Call(i, h, 0, 0, 0, 0);
        }
    }

    static int Read(int i, nint h, nint a, nint b, nint c, nint d)
    {
        lock (use)
        {
            bool served;
            lock (gate) served = shared != 0 && alias.ContainsKey(h);
            if (served) return Call(i, shared, a, b, c, d);
        }
        return Call(i, h, a, b, c, d);
    }

    static int Write(int i, nint h, nint a, nint b)
    {
        lock (settle)
        {
            int load;
            bool had;
            lock (gate)
            {
                had = alias.TryGetValue(h, out load);
                if (had)
                {
                    alias.Remove(h);
                    sharing = false;
                }
            }
            if (had)
            {
                // its own real read first (not for a load from a file, which fills the session itself)
                if (Table[i].kind != Kind.FromFile) Call(load, h, 0, 0, 0, 0);
                Log($"{Table[i].name} on a shared session: it got its own read, sharing off", true);
            }
            return Call(i, h, a, b, 0, 0);
        }
    }

    static int Call(int i, nint h, nint a, nint b, nint c, nint d)
    {
        if (!times) return ((delegate* unmanaged<nint, nint, nint, nint, nint, int>)orig[i])(h, a, b, c, d);
        var sw = Stopwatch.StartNew();
        var r = ((delegate* unmanaged<nint, nint, nint, nint, nint, int>)orig[i])(h, a, b, c, d);
        Log($"{Table[i].name} at {BootClock.Since:F2} s: {r} in {sw.Elapsed.TotalMilliseconds:F1} ms");
        return r;
    }

    static void Log(string what, bool always = false)
    {
        if (!times && !always) return;
        try { RLog.Msg("[Launcher] NVIDIA " + what); }
        catch { }
    }

    [DllImport("kernel32")] static extern int GetCurrentThreadId();
    [DllImport("kernel32")] static extern void* VirtualAlloc(nint address, nint size, uint type, uint protect);
    [DllImport("kernel32")] static extern bool VirtualProtect(nint address, nint size, uint protect, uint* old);
    [DllImport("kernel32")] static extern bool FlushInstructionCache(nint process, nint address, nint size);
    [DllImport("kernel32")] static extern nint GetCurrentProcess();
}
