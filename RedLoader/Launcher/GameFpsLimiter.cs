using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace RedLoader.Launcher;

/// <summary>
/// The game's frame limiter (Sons.FpsLimiter) puts its cap back every frame, and logs "Fps Limiter set to X" with a
/// stack trace each time it finds another value there. Setting Application.targetFrameRate around it (a world load or
/// the hidden title start-up uncapped, a preloaded world held at 10 fps) made the two fight every frame: about 41,000
/// log entries per world load, and whichever ran last that frame won. Instead the limiter is asked through its own
/// switches, its "unlimited" override and its fps lock, so it keeps that value itself. A scene's own fps override (the
/// title has one) wins over both: while uncapped, those read 240, the game's own "unlimited", and get their value back
/// after. Everything is put back once the last user is done.
/// </summary>
internal static unsafe class GameFpsLimiter
{
    const int Unlimited = 240; // what the game's settings call unlimited (its limiter turns it into -1)
    static bool tried;
    static IntPtr unlimited, locked, overrides;
    static int targetFpsOffset = -1;
    static readonly HashSet<string> unlimitedBy = new();
    static readonly List<(uint handle, int fps)> patched = new();
    static bool unlimitedWas, lockHeld;
    static int lockedWas, lockedTo;

    static bool Ready()
    {
        if (tried) return unlimited != IntPtr.Zero;
        tried = true;
        try
        {
            var domain = il2cpp_domain_get();
            var asm = IntPtr.Zero;
            foreach (var name in new[] { "Sons.FpsUtility", "Sons.FpsUtility.dll" })
            {
                fixed (byte* n = Ascii(name)) asm = il2cpp_domain_assembly_open(domain, n);
                if (asm != IntPtr.Zero) break;
            }
            if (asm == IntPtr.Zero) return false;
            var image = il2cpp_assembly_get_image(asm);
            IntPtr klass, overrideClass;
            fixed (byte* ns = Ascii("Sons")) fixed (byte* n = Ascii("FpsLimiter")) klass = il2cpp_class_from_name(image, ns, n);
            fixed (byte* ns = Ascii("Sons")) fixed (byte* n = Ascii("FpsLimiterOverride")) overrideClass = il2cpp_class_from_name(image, ns, n);
            if (klass == IntPtr.Zero) return false;
            il2cpp_runtime_class_init(klass); // its static constructor must not run after us
            IntPtr u, l, o;
            fixed (byte* n = Ascii("_unlimitedGlobalOverride")) u = il2cpp_class_get_field_from_name(klass, n);
            fixed (byte* n = Ascii("_lockedTargetFps")) l = il2cpp_class_get_field_from_name(klass, n);
            fixed (byte* n = Ascii("_overrides")) o = il2cpp_class_get_field_from_name(klass, n);
            if (u == IntPtr.Zero || l == IntPtr.Zero) return false;
            if (overrideClass != IntPtr.Zero && o != IntPtr.Zero)
            {
                IntPtr f;
                fixed (byte* n = Ascii("_targetFps")) f = il2cpp_class_get_field_from_name(overrideClass, n);
                if (f != IntPtr.Zero) { targetFpsOffset = il2cpp_field_get_offset(f); overrides = o; }
            }
            unlimited = u;
            locked = l;
            return true;
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] game fps limiter: " + e.Message);
            return false;
        }
    }

    /// <summary>The limiter sets no cap while anyone (a load, the hidden title start-up) wants none.</summary>
    public static void Unlimit(string who)
    {
        if (!Ready()) return;
        if (unlimitedBy.Count == 0) unlimitedWas = GetUnlimited();
        unlimitedBy.Add(who);
        SetUnlimited(true);
        PatchOverrides();
    }

    /// <summary>The cap came back while uncapped: a scene's override added since (it is uncapped too).</summary>
    public static void Reassert()
    {
        if (unlimitedBy.Count > 0) PatchOverrides();
    }

    public static void Release(string who)
    {
        if (!unlimitedBy.Remove(who) || unlimitedBy.Count > 0) return;
        SetUnlimited(unlimitedWas);
        foreach (var (handle, fps) in patched)
        {
            var o = il2cpp_gchandle_get_target(handle);
            // its own value back, unless the game set another meanwhile
            if (o != IntPtr.Zero && *(int*)(o + targetFpsOffset) == Unlimited) *(int*)(o + targetFpsOffset) = fps;
            il2cpp_gchandle_free(handle);
        }
        patched.Clear();
    }

    /// <summary>The limiter holds this cap (below its "unlimited" override, which a load may still hold for a frame).</summary>
    public static void Lock(int fps)
    {
        if (!Ready()) return;
        if (!lockHeld) lockedWas = GetInt(locked);
        lockHeld = true;
        lockedTo = fps;
        il2cpp_field_static_set_value(locked, &fps);
    }

    public static void Unlock()
    {
        if (!lockHeld) return;
        lockHeld = false;
        // the game's own lock back, unless it set another one meanwhile
        if (GetInt(locked) == lockedTo) { var v = lockedWas; il2cpp_field_static_set_value(locked, &v); }
    }

    // the scenes' live overrides (List<FpsLimiterOverride>) read "unlimited"; each kept alive by a handle until put back
    static void PatchOverrides()
    {
        if (overrides == IntPtr.Zero) return;
        IntPtr list = IntPtr.Zero;
        il2cpp_field_static_get_value(overrides, &list);
        if (list == IntPtr.Zero) return;
        var items = *(IntPtr*)(list + 0x10);
        var size = *(int*)(list + 0x18);
        if (items == IntPtr.Zero || size <= 0 || size > *(int*)(items + 0x18)) return;
        for (var i = 0; i < size; i++)
        {
            var o = *(IntPtr*)(items + 0x20 + i * 8);
            if (o == IntPtr.Zero) continue;
            var fps = *(int*)(o + targetFpsOffset);
            if (fps < 0 || fps == Unlimited) continue;
            patched.Add((il2cpp_gchandle_new(o, 0), fps));
            *(int*)(o + targetFpsOffset) = Unlimited;
        }
    }

    static bool GetUnlimited()
    {
        long v = 0;
        il2cpp_field_static_get_value(unlimited, &v);
        return (v & 0xFF) != 0;
    }

    static void SetUnlimited(bool on)
    {
        var b = on ? (byte)1 : (byte)0;
        il2cpp_field_static_set_value(unlimited, &b);
    }

    static int GetInt(IntPtr field)
    {
        long v = 0;
        il2cpp_field_static_get_value(field, &v);
        return (int)v;
    }

    static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s + "\0");

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr il2cpp_domain_get();

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr il2cpp_domain_assembly_open(IntPtr domain, byte* name);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr il2cpp_assembly_get_image(IntPtr assembly);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr il2cpp_class_from_name(IntPtr image, byte* ns, byte* name);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr il2cpp_class_get_field_from_name(IntPtr klass, byte* name);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern int il2cpp_field_get_offset(IntPtr field);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern void il2cpp_runtime_class_init(IntPtr klass);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern void il2cpp_field_static_get_value(IntPtr field, void* value);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern void il2cpp_field_static_set_value(IntPtr field, void* value);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern uint il2cpp_gchandle_new(IntPtr obj, byte pinned);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr il2cpp_gchandle_get_target(uint handle);

    [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
    static extern void il2cpp_gchandle_free(uint handle);
}
