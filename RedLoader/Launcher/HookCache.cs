using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// Il2CppInterop finds the game's internal functions it hooks by disassembling and scanning GameAssembly.dll, about a
/// second on every start (measured 1.1 s), although they only move when the game is updated. Their places are kept per
/// GameAssembly build (size + date) with 32 bytes of each function to check against, and the hooks are set up from them
/// before Il2CppInterop would look; anything that does not match is left to Il2CppInterop's own search.
/// Off with REDLOADER_NO_HOOKCACHE=1.
/// </summary>
internal static class HookCache
{
    const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    const BindingFlags Inst = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    const int CheckFrom = 16, CheckLength = 32; // past the few bytes a detour writes at the start

    static Type helpers;
    static bool used;
    static string FilePath => Path.Combine(LoaderEnvironment.LoaderDirectory, "cache", "il2cpp-hooks.txt");

    static (nint start, nint size) Module()
    {
        var m = (System.Diagnostics.ProcessModule)helpers.GetField("Il2CppModule", Static)!.GetValue(null)!;
        return (m.BaseAddress, m.ModuleMemorySize);
    }

    static string Stamp()
    {
        var m = (System.Diagnostics.ProcessModule)helpers.GetField("Il2CppModule", Static)!.GetValue(null)!;
        var fi = new FileInfo(m.FileName);
        return $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{helpers.Assembly.GetName().Version}";
    }

    static unsafe string Bytes(nint at) => Convert.ToHexString(new ReadOnlySpan<byte>((byte*)at + CheckFrom, CheckLength));

    /// <summary>Before the first class is injected: the hooks set up from the kept places (when they still match).</summary>
    public static void Apply()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("REDLOADER_NO_HOOKCACHE") == "1") return;
            helpers = typeof(Il2CppInterop.Runtime.IL2CPP).Assembly.GetType("Il2CppInterop.Runtime.Injection.InjectorHelpers");
            if (helpers == null || !File.Exists(FilePath)) return;
            var lines = File.ReadAllLines(FilePath);
            if (lines.Length == 0 || lines[0] != "stamp=" + Stamp()) return;
            var (start, size) = Module();
            var kept = new Dictionary<string, (nint at, string bytes)>();
            foreach (var l in lines.Skip(1))
            {
                var p = l.Split('=', ',');
                if (p.Length != 3) continue;
                var rva = Convert.ToInt64(p[1], 16);
                if (rva <= 0 || rva + CheckFrom + CheckLength >= size) continue;
                kept[p[0]] = ((nint)(start + rva), p[2]);
            }
            var detourApply = typeof(Il2CppInterop.Runtime.IL2CPP).Assembly.GetType("Il2CppInterop.Runtime.Injection.Detour")!.GetMethod("Apply", Static)!;
            int done = 0;
            foreach (var f in helpers.GetFields(Static))
            {
                var hook = f.GetValue(null);
                var baseType = hook?.GetType().BaseType;
                if (baseType == null || !baseType.IsGenericType || baseType.GetGenericTypeDefinition().Name != "Hook`1") continue;
                if (!kept.TryGetValue(f.Name, out var k) || Bytes(k.at) != k.bytes) continue;
                if ((bool)baseType.GetField("_isApplied", Inst)!.GetValue(hook)!) continue;
                // what Hook<T>.ApplyHook does, with the place already known
                var t = baseType.GetGenericArguments()[0];
                var detour = hook.GetType().GetMethod("GetDetour", Inst)!.Invoke(hook, null);
                baseType.GetField("_detour", Inst)!.SetValue(hook, detour);
                var args = new object[] { k.at, detour, null };
                detourApply.MakeGenericMethod(t).Invoke(null, args);
                baseType.GetField("_original", Inst)!.SetValue(hook, args[2]);
                baseType.GetField("_method", Inst)!.SetValue(hook, Marshal.GetDelegateForFunctionPointer(k.at, t));
                baseType.GetField("_isApplied", Inst)!.SetValue(hook, true);
                done++;
            }
            var classInit = helpers.GetField("ClassInit", Static);
            if (classInit != null && classInit.GetValue(null) == null && kept.TryGetValue("ClassInit", out var ci) && Bytes(ci.at) == ci.bytes)
            {
                classInit.SetValue(null, Marshal.GetDelegateForFunctionPointer(ci.at, classInit.FieldType));
                done++;
            }
            used = done > 0;
            RLog.Msg($"[Launcher] il2cpp hooks: {done} set up from the kept places");
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] il2cpp hooks cache: " + e.Message);
        }
    }

    /// <summary>After the first class was injected: the places Il2CppInterop found, kept for the next start.</summary>
    public static void Save()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("REDLOADER_NO_HOOKCACHE") == "1") return;
            helpers ??= typeof(Il2CppInterop.Runtime.IL2CPP).Assembly.GetType("Il2CppInterop.Runtime.Injection.InjectorHelpers");
            if (helpers == null) return;
            var (start, size) = Module();
            var lines = new List<string> { "stamp=" + Stamp() };
            void Add(string name, nint at)
            {
                var rva = (long)at - (long)start;
                if (at == 0 || rva <= 0 || rva + CheckFrom + CheckLength >= size) return;
                lines.Add($"{name}={rva:X},{Bytes(at)}");
            }
            foreach (var f in helpers.GetFields(Static))
            {
                var hook = f.GetValue(null);
                var baseType = hook?.GetType().BaseType;
                if (baseType == null || !baseType.IsGenericType || baseType.GetGenericTypeDefinition().Name != "Hook`1") continue;
                if (baseType.GetField("_method", Inst)!.GetValue(hook) is Delegate m) Add(f.Name, Marshal.GetFunctionPointerForDelegate(m));
            }
            if (helpers.GetField("ClassInit", Static)?.GetValue(null) is Delegate init) Add("ClassInit", Marshal.GetFunctionPointerForDelegate(init));
            var text = string.Join("\n", lines);
            if (File.Exists(FilePath) && File.ReadAllText(FilePath) == text) return;
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, text);
            RLog.Msg($"[Launcher] il2cpp hooks: {lines.Count - 1} places kept for the next start" + (used ? " (updated)" : ""));
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] il2cpp hooks cache: " + e.Message);
        }
    }
}
