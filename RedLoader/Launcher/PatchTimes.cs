using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace RedLoader.Launcher;

/// <summary>Diagnostic (REDLOADER_PATCHTIMES=1): where the mods' Harmony patching time goes.</summary>
internal static class PatchTimes
{
    static readonly ConcurrentDictionary<string, (long ticks, int n)> Totals = new();
    [ThreadStatic] static System.Collections.Generic.Stack<long> starts;

    public static void Apply()
    {
        if (Environment.GetEnvironmentVariable("REDLOADER_PATCHTIMES") != "1") return;
        var h = new HarmonyLib.Harmony("sotfmm.patchtimes");
        void Time(MethodBase m, string label)
        {
            if (m == null) { RLog.Msg("[boot] patchtimes: no " + label); return; }
            h.Patch(m, prefix: new HarmonyMethod(typeof(PatchTimes), nameof(Pre)) { priority = Priority.First },
                       postfix: new HarmonyMethod(typeof(PatchTimes), nameof(Post)) { priority = Priority.Last });
            Labels[m] = label;
        }
        var asm = AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "Il2CppInterop.HarmonySupport");
        var p = asm.GetType("Il2CppInterop.HarmonySupport.Il2CppDetourMethodPatcher")!;
        Time(AccessTools.Method(p, "PrepareOriginal"), "PrepareOriginal (DMD of the wrapper)");
        Time(AccessTools.Method(p, "DetourTo"), "DetourTo (native trampoline + detour)");
        Time(AccessTools.Method(p, "CopyOriginal"), "CopyOriginal");
        Time(AccessTools.Method(typeof(HarmonyLib.PatchProcessor), "Patch"), "PatchProcessor.Patch (whole patch)");
        Time(AccessTools.Constructor(typeof(MonoMod.Utils.DynamicMethodDefinition), new[] { typeof(MethodBase) }), "new DynamicMethodDefinition");
        foreach (var g in typeof(MonoMod.Utils.DynamicMethodDefinition).GetMethods(BindingFlags.Instance | BindingFlags.Public).Where(m => m.Name == "Generate"))
            Time(g, "DMD.Generate(" + string.Join(",", g.GetParameters().Select(x => x.ParameterType.Name)) + ")");
        Time(AccessTools.Method(p, "GenerateNativeToManagedTrampoline"), "GenerateNativeToManagedTrampoline");
        Time(AccessTools.Method(AccessTools.TypeByName("HarmonyLib.Public.Patching.HarmonyManipulator"), "Manipulate", new[] { typeof(MethodBase), typeof(PatchInfo), typeof(MonoMod.Cil.ILContext) }), "HarmonyManipulator.Manipulate");
        Time(AccessTools.Method(AccessTools.TypeByName("HarmonyLib.DelegateTypeFactory"), "CreateDelegateType", new[] { typeof(MethodInfo), typeof(System.Runtime.InteropServices.CallingConvention?) }), "DelegateTypeFactory.CreateDelegateType");
        Time(AccessTools.Method(typeof(RedLoader.Unity.IL2CPP.Hook.Il2CppInteropDetourProvider), "Create").MakeGenericMethod(typeof(Delegate)), "DetourProvider.Create");
    }

    static readonly ConcurrentDictionary<MethodBase, string> Labels = new();

    static void Pre() { (starts ??= new()).Push(Stopwatch.GetTimestamp()); }

    static void Post(MethodBase __originalMethod)
    {
        if (starts == null || starts.Count == 0) return;
        var dt = Stopwatch.GetTimestamp() - starts.Pop();
        var label = Labels.TryGetValue(__originalMethod, out var l) ? l : __originalMethod.Name;
        Totals.AddOrUpdate(label, (dt, 1), (_, v) => (v.ticks + dt, v.n + 1));
    }

    public static void Report()
    {
        if (Environment.GetEnvironmentVariable("REDLOADER_PATCHTIMES") != "1") return;
        var all = HarmonyLib.Harmony.GetAllPatchedMethods().ToList();
        RLog.Msg($"[boot] patchtimes patched methods: {all.Count}, with prefixes/postfixes/transpilers/finalizers: {all.Sum(m => { var i = HarmonyLib.Harmony.GetPatchInfo(m); return i.Prefixes.Count + i.Postfixes.Count + i.Transpilers.Count + i.Finalizers.Count; })}");
        var f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
        foreach (var (k, v) in Totals.OrderByDescending(x => x.Value.ticks))
            RLog.Msg($"[boot] patchtimes {k}: {v.ticks * 1000.0 / Stopwatch.Frequency:0} ms over {v.n} calls");
    }
}
