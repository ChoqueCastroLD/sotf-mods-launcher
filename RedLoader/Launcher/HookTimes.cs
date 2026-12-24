using System;
using System.Diagnostics;
using System.Reflection;

namespace RedLoader.Launcher;

/// <summary>Diagnostic: how long Il2CppInterop takes to find each function it hooks (REDLOADER_HOOKTIMES=1).</summary>
internal static class HookTimes
{
    public static void Run()
    {
        var ih = typeof(Il2CppInterop.Runtime.IL2CPP).Assembly.GetType("Il2CppInterop.Runtime.Injection.InjectorHelpers")!;
        const BindingFlags sf = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        foreach (var f in ih.GetFields(sf))
        {
            var hook = f.GetValue(null);
            var find = hook?.GetType().GetMethod("FindTargetMethod", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (find == null) continue;
            var sw = Stopwatch.StartNew();
            object r = null;
            try { r = find.Invoke(hook, null); } catch (Exception e) { r = e.InnerException?.Message ?? e.Message; }
            RLog.Msg($"[boot] find {f.Name}: {sw.Elapsed.TotalMilliseconds:0} ms -> {(r is IntPtr p ? "0x" + p.ToString("X") : r)}");
        }
        var ci = ih.GetMethod("FindClassInit", sf);
        if (ci != null)
        {
            var sw = Stopwatch.StartNew();
            try { ci.Invoke(null, null); } catch (Exception e) { RLog.Msg("[boot] FindClassInit " + (e.InnerException?.Message ?? e.Message)); }
            RLog.Msg($"[boot] find ClassInit: {sw.Elapsed.TotalMilliseconds:0} ms");
        }
        var setup = ih.GetMethod("Setup", sf);
        var s2 = Stopwatch.StartNew();
        setup?.Invoke(null, null);
        RLog.Msg($"[boot] InjectorHelpers.Setup (after the finds above): {s2.Elapsed.TotalMilliseconds:0} ms");
    }
}
