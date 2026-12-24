using System;
using System.Diagnostics;

namespace RedLoader.Launcher;

/// <summary>Start-up timeline: each step logged with its own length and the time since the process started.</summary>
internal static class BootClock
{
    static readonly DateTime ProcessStart = Process.GetCurrentProcess().StartTime;
    static double last = -1;

    public static double Since => (DateTime.Now - ProcessStart).TotalSeconds;

    public static void Mark(string what)
    {
        var now = Since;
        RLog.Msg($"[boot] {what}  +{(last < 0 ? now : now - last):0.000} s  (at {now:0.000} s)  jit {System.Runtime.JitInfo.GetCompilationTime().TotalSeconds:0.00} s / {System.Runtime.JitInfo.GetCompiledMethodCount()} methods");
        last = now;
        JitStats.Report(what);
    }
}
