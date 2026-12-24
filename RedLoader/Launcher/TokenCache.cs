using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using HarmonyLib;
using Il2Cpp = Il2CppInterop.Runtime.IL2CPP;

namespace RedLoader.Launcher;

/// <summary>
/// Every game class mods touch resolves all its methods once (in the static constructor of its interop wrapper), and
/// Il2CppInterop finds each method by walking the class's whole method list: n² native calls for a class of n methods.
/// One walk per class into a map gives the same answers (the first method with each token, as the walk did).
/// Off with REDLOADER_NO_TOKENCACHE=1.
/// </summary>
internal static class TokenCache
{
    static readonly ConcurrentDictionary<IntPtr, Dictionary<long, IntPtr>> Classes = new();

    public static void Apply()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("REDLOADER_NO_TOKENCACHE") == "1") return;
            var target = AccessTools.Method(typeof(Il2Cpp), nameof(Il2Cpp.GetIl2CppMethodByToken));
            if (target == null) return;
            new HarmonyLib.Harmony("sotfmm.tokencache").Patch(target, prefix: new HarmonyMethod(typeof(TokenCache), nameof(Prefix)));
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] token cache: " + e.Message);
        }
    }

    static Dictionary<long, IntPtr> Map(IntPtr clazz)
    {
        var map = new Dictionary<long, IntPtr>();
        IntPtr iter = IntPtr.Zero, method;
        while ((method = Il2Cpp.il2cpp_class_get_methods(clazz, ref iter)) != IntPtr.Zero)
            map.TryAdd(Il2Cpp.il2cpp_method_get_token(method), method);
        return map;
    }

    static bool Prefix(IntPtr clazz, int token, ref IntPtr __result)
    {
        if (clazz == IntPtr.Zero) return true;
        if (!Classes.GetOrAdd(clazz, Map).TryGetValue((uint)token, out var method)) return true; // (the original reports it)
        __result = method;
        return false;
    }
}
