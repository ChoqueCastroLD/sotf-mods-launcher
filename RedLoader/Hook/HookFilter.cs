using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace RedLoader.Unity.IL2CPP.Hook;

/// <summary>
/// SotF Mods Launcher: a few bytes of machine code in front of Il2CppInterop's two hottest hooks. Unity calls
/// Class::FromIl2CppType and MetadataCache::GetTypeInfoFromTypeDefinitionIndex tens of millions of times while it boots
/// and loads the world (counted: 18 and 12 million), and each call went native -> managed -> native even though only
/// classes injected by mods need the managed hook. Injected classes always have negative ids (Il2CppInterop hands them
/// out counting down from -3), so the filter sends negative ids to the managed hook, exactly as before, and every other
/// call straight to the original function. Off with REDLOADER_NO_HOOKFILTER=1.
/// </summary>
internal sealed unsafe class HookFilter
{
    // test rcx,rcx / je orig / mov rax,[rcx] / test rax,rax / js managed / orig: jmp [cell] / managed: jmp [cell]
    static readonly byte[] FromType =
    {
        0x48, 0x85, 0xC9, 0x74, 0x08, 0x48, 0x8B, 0x01, 0x48, 0x85, 0xC0, 0x78, 0x06,
        0xFF, 0x25, 13, 0, 0, 0, // jmp [rip+13] -> cell at 32
        0xFF, 0x25, 15, 0, 0, 0, // jmp [rip+15] -> cell at 40
    };
    // test ecx,ecx / js managed / orig: jmp [cell] / managed: jmp [cell]
    static readonly byte[] ByIndex =
    {
        0x85, 0xC9, 0x78, 0x06,
        0xFF, 0x25, 6, 0, 0, 0, // jmp [rip+6] -> cell at 16
        0xFF, 0x25, 8, 0, 0, 0, // jmp [rip+8] -> cell at 24
    };

    readonly IntPtr page;
    readonly nint* original;

    public nint Entry => page;

    HookFilter(byte[] code, int originalCell, int managedCell, nint managed)
    {
        page = VirtualAlloc(IntPtr.Zero, 64, 0x3000, 0x40); // MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE
        if (page == IntPtr.Zero) throw new InvalidOperationException("no memory for the hook filter");
        Marshal.Copy(code, 0, page, code.Length);
        original = (nint*)((byte*)page + originalCell);
        // until the original's trampoline is known, everything goes to the managed hook (as without the filter)
        *original = managed;
        *(nint*)((byte*)page + managedCell) = managed;
        FlushInstructionCache(GetCurrentProcess(), page, 64);
    }

    /// <summary>The filter for this hook's managed detour, or null (not one of the two, or not x64).</summary>
    public static HookFilter For(Delegate detour, nint managed)
    {
        try
        {
            if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !OperatingSystem.IsWindows()) return null;
            if (Environment.GetEnvironmentVariable("REDLOADER_NO_HOOKFILTER") == "1") return null;
            return detour?.Method?.DeclaringType?.Name switch
            {
                "Class_FromIl2CppType_Hook" => new HookFilter(FromType, 32, 40, managed),
                "MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook" => new HookFilter(ByIndex, 16, 24, managed),
                _ => null,
            };
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] hook filter: " + e.Message);
            return null;
        }
    }

    /// <summary>Set once the detour's trampoline exists, before the detour is committed (so no call sees a half state).</summary>
    public void SetOriginal(nint trampoline)
    {
        if (trampoline == 0) return;
        Volatile.Write(ref *original, trampoline);
        FlushInstructionCache(GetCurrentProcess(), page, 64);
        VirtualProtect(page, 64, 0x20, out _); // PAGE_EXECUTE_READ from now on
    }

    [DllImport("kernel32")] static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protect);
    [DllImport("kernel32")] static extern bool VirtualProtect(IntPtr address, nuint size, uint protect, out uint old);
    [DllImport("kernel32")] static extern bool FlushInstructionCache(IntPtr process, IntPtr address, nuint size);
    [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
}
