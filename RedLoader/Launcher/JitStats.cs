using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Runtime.InteropServices;

namespace RedLoader.Launcher;

/// <summary>
/// Diagnostics only (REDLOADER_JITSTATS=1): which code the runtime compiles, and how long it takes, per assembly-ish
/// group (the namespace's first part) and per thread (Unity's main thread or not), reported at each boot mark.
/// </summary>
internal sealed class JitStats : EventListener
{
    static JitStats instance;
    static uint mainThread;
    readonly ConcurrentDictionary<ulong, (DateTime at, string group, bool main)> started = new();
    readonly ConcurrentDictionary<string, (double ms, int n)> phase = new();

    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    public static void Start()
    {
        if (instance != null || Environment.GetEnvironmentVariable("REDLOADER_JITSTATS") != "1") return;
        instance = new JitStats();
        AppDomain.CurrentDomain.AssemblyLoad += (_, a) => RLog.Msg($"[jit] assembly {a.LoadedAssembly.GetName().Name} at {BootClock.Since:0.0} s" + (a.LoadedAssembly.IsDynamic ? " (dynamic)" : ""));
    }

    /// <summary>Called on Unity's main thread once it runs managed code.</summary>
    public static void MainThread() { if (instance != null && mainThread == 0) mainThread = GetCurrentThreadId(); }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x10);
    }

    static string Group(string ns)
    {
        if (string.IsNullOrEmpty(ns)) return "(dynamic)";
        var dot = ns.IndexOf('.');
        var head = dot < 0 ? ns : ns.Substring(0, dot);
        if (head.StartsWith("Il2Cpp") && head != "Il2CppInterop") return "Il2Cpp*";
        if (head is "UnityEngine" or "Unity" or "TMPro" or "Sons" or "Endnight" or "Bolt" or "Photon") return "Il2Cpp*";
        if (head.StartsWith("<")) return "(compiler)";
        if (head.StartsWith("DMD") || head.StartsWith("(") || head.Contains("Trampoline")) return "(dynamic)";
        return head;
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        try
        {
            if (e.EventName is "MethodJittingStarted_V1" && e.Payload is { Count: > 4 })
            {
                var id = Convert.ToUInt64(e.Payload[0]);
                started[id] = (e.TimeStamp, Group(e.Payload[4] as string), mainThread != 0 && e.OSThreadId == mainThread);
            }
            else if (e.EventName is "MethodLoadVerbose_V1" or "MethodLoadVerbose_V2" && e.Payload is { Count: > 0 })
            {
                var id = Convert.ToUInt64(e.Payload[0]);
                if (!started.TryRemove(id, out var s)) return;
                var key = (s.main ? "main " : "other ") + s.group;
                var ms = (e.TimeStamp - s.at).TotalMilliseconds;
                phase.AddOrUpdate(key, (ms, 1), (_, v) => (v.ms + ms, v.n + 1));
            }
        }
        catch { }
    }

    /// <summary>The compile time since the last report, biggest groups first.</summary>
    public static void Report(string what)
    {
        var me = instance;
        if (me == null) return;
        var snap = new List<KeyValuePair<string, (double ms, int n)>>();
        foreach (var k in me.phase.Keys.ToArray())
            if (me.phase.TryRemove(k, out var v)) snap.Add(new(k, v));
        if (snap.Count == 0) return;
        var main = snap.Where(p => p.Key.StartsWith("main ")).Sum(p => p.Value.ms);
        var parts = snap.OrderByDescending(p => p.Value.ms).Take(12).Select(p => $"{p.Key} {p.Value.ms:0} ms/{p.Value.n}");
        RLog.Msg($"[jit] {what}: main thread {main:0} ms, all {snap.Sum(p => p.Value.ms):0} ms | " + string.Join(", ", parts));
    }
}
