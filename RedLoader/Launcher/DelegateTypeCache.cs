using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace RedLoader.Launcher;

/// <summary>
/// Patching a game method (Il2CppInterop's Harmony support) asks Harmony for a delegate type matching the method's
/// native signature. This Harmony builds each one as a whole new assembly with Mono.Cecil and loads it: about 17 ms per
/// patched method (measured 829 ms for 49 patches), and one more assembly loaded each time. Here every signature gets
/// one delegate type, built with Reflection.Emit in a single module, the same shape as Harmony's (a sealed
/// MulticastDelegate with Invoke, and UnmanagedFunctionPointer when a calling convention is given).
/// Off with REDLOADER_NO_DELEGATECACHE=1.
/// </summary>
internal static class DelegateTypeCache
{
    static readonly ConcurrentDictionary<string, Type> Types = new();
    static readonly object Gate = new();
    static ModuleBuilder module;

    public static void Apply()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("REDLOADER_NO_DELEGATECACHE") == "1") return;
            var target = typeof(HarmonyLib.DelegateTypeFactory).GetMethod("CreateDelegateType", new[] { typeof(Type), typeof(Type[]), typeof(CallingConvention?) });
            if (target == null) return;
            new HarmonyLib.Harmony("sotfmm.delegatetypes").Patch(target, prefix: new HarmonyLib.HarmonyMethod(typeof(DelegateTypeCache), nameof(Prefix)));
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] delegate type cache: " + e.Message);
        }
    }

    static bool Prefix(Type returnType, Type[] argTypes, CallingConvention? convention, ref Type __result)
    {
        try
        {
            var key = convention + "|" + returnType.TypeHandle.Value + "|" + string.Join(",", argTypes.Select(t => t.TypeHandle.Value));
            __result = Types.GetOrAdd(key, _ => Build(returnType, argTypes, convention));
            return false;
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] delegate type cache: " + e.Message);
            return true; // Harmony's own way
        }
    }

    static Type Build(Type returnType, Type[] argTypes, CallingConvention? convention)
    {
        lock (Gate)
        {
            module ??= AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SotfmmDelegateTypes"), AssemblyBuilderAccess.Run)
                                      .DefineDynamicModule("SotfmmDelegateTypes");
            var tb = module.DefineType("SotfmmDelegate" + Types.Count + "_" + Guid.NewGuid().ToString("N"), TypeAttributes.Sealed | TypeAttributes.Public, typeof(MulticastDelegate));
            var ctor = tb.DefineConstructor(MethodAttributes.RTSpecialName | MethodAttributes.HideBySig | MethodAttributes.Public, CallingConventions.Standard, new[] { typeof(object), typeof(IntPtr) });
            ctor.SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);
            var invoke = tb.DefineMethod("Invoke", MethodAttributes.HideBySig | MethodAttributes.Virtual | MethodAttributes.Public, returnType, argTypes);
            invoke.SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);
            if (convention.HasValue)
                tb.SetCustomAttribute(new CustomAttributeBuilder(typeof(UnmanagedFunctionPointerAttribute).GetConstructor(new[] { typeof(CallingConvention) })!, new object[] { convention.Value }));
            return tb.CreateType();
        }
    }
}
