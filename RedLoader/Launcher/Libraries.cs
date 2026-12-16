using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace RedLoader.Launcher;

/// <summary>
/// A mod that is on needs its libraries on too. Crash reports showed mods failing at the start of every game because a
/// library they use was installed but off (or not installed), and the site does not always know what a mod needs: the
/// mod's own dll does (the assemblies it references).
/// </summary>
public static partial class LauncherWindow
{
    static bool librariesAsked;

    /// <summary>When the menu opens: libraries that are installed but off, and used by a mod that is on, are turned on.</summary>
    static void WakeLibraries()
    {
        try
        {
            if (Profiles.IsVanilla(Profiles.Active)) return;
            var off = new Dictionary<string, Mod>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in mods.Where(m => !m.On)) off[m.Id] = m;
            if (off.Count == 0) return;
            var woken = new List<string>();
            var todo = new Queue<Mod>(mods.Where(m => m.On));
            while (todo.Count > 0 && off.Count > 0)
            {
                var m = todo.Dequeue();
                foreach (var name in References(Path.Combine(Catalog.ModsDir, m.Id + ".dll")))
                {
                    if (!off.TryGetValue(name, out var lib) || !SetMod(lib.Id, true)) continue;
                    lib.On = true;
                    off.Remove(name);
                    woken.Add($"{lib.Name ?? lib.Id} (for {m.Name ?? m.Id})");
                    todo.Enqueue(lib); // a library may need another
                }
            }
            if (woken.Count == 0) return;
            RLog.Msg("[Launcher] turned on, needed by mods that are on: " + string.Join(", ", woken));
            Catalog.Tell("Turned on because a mod needs it: " + string.Join(", ", woken) + ".", false);
            Telemetry.Count("library.woken");
        }
        catch (Exception e) { RLog.Warning("[Launcher] libraries: " + e.Message); }
    }

    /// <summary>The assemblies a dll references (names only).</summary>
    static List<string> References(string dll)
    {
        var names = new List<string>();
        try
        {
            if (!File.Exists(dll)) return names;
            using var file = File.OpenRead(dll);
            using var pe = new PEReader(file);
            if (!pe.HasMetadata) return names;
            var md = pe.GetMetadataReader();
            foreach (var h in md.AssemblyReferences) names.Add(md.GetString(md.GetAssemblyReference(h).Name));
        }
        catch { /* not a .NET dll, or unreadable: nothing to learn from it */ }
        return names;
    }

    /// <summary>Once the list of sotf-mods.com is here: libraries a mod that is on needs, and that are not installed at
    /// all, are installed (the same as pressing INSTALL on them).</summary>
    static void InstallMissingLibraries()
    {
        if (librariesAsked || Catalog.Mods.Count == 0) return;
        librariesAsked = true;
        try
        {
            if (Profiles.IsVanilla(Profiles.Active)) return;
            var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in mods.Where(m => m.On).ToList())
            {
                if (Catalog.ById(m.Id) is not { } entry) continue;
                foreach (var dep in Catalog.DepsOf(entry))
                {
                    if (Catalog.Installed.ContainsKey(dep.Id) || !asked.Add(dep.Id)) continue;
                    RLog.Msg($"[Launcher] {m.Id} needs {dep.Id}, which is not installed: installing it");
                    Catalog.Install(dep);
                    Telemetry.Count("library.installed");
                }
            }
        }
        catch (Exception e) { RLog.Warning("[Launcher] missing libraries: " + e.Message); }
    }
}
