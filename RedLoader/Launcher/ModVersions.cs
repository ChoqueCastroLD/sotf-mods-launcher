using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// One mod, several versions: the game has one Mods folder, so joining a server that runs an older (or newer) version
/// of a mod would change it for every profile. The version it replaces is kept in _Redloader/Profiles/ModVersions/&lt;id&gt;/&lt;version&gt;
/// and the other profiles are pinned to it (Profile.Versions); switching profile puts the pinned versions back in place.
/// </summary>
internal static class ModVersions
{
    static string Root => Path.Combine(LoaderEnvironment.GameRootDirectory, "_Redloader", "Profiles", "ModVersions");

    static string Stash(string id, string version) => Path.Combine(Root, id, Safe(version));

    static string Safe(string v) => string.Concat((v ?? "").Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '+' or '_' ? c : '_'));

    /// <summary>Where the mod is now: its dll in Mods, Mods/Libs or Mods-disabled, and the folder beside it.</summary>
    static (string dll, string dir) Where(string id)
    {
        foreach (var root in new[] { Catalog.ModsDir, Path.Combine(Catalog.ModsDir, "Libs"), Catalog.DisabledDir })
        {
            var dll = Path.Combine(root, id + ".dll");
            if (File.Exists(dll)) return (dll, Path.Combine(root, id));
        }
        return (null, null);
    }

    public static string Current(string id)
    {
        var (dll, dir) = Where(id);
        return dll == null ? null : Catalog.ManifestVersion(Path.Combine(dir, "manifest.json"));
    }

    public static bool Has(string id, string version) => version != "" && File.Exists(Path.Combine(Stash(id, version), id + ".dll"));

    /// <summary>Copies the mod as it is now into its version's folder (once per version).</summary>
    public static void Keep(string id)
    {
        try
        {
            var (dll, dir) = Where(id);
            if (dll == null) return;
            var version = Catalog.ManifestVersion(Path.Combine(dir, "manifest.json"));
            if (version == "" || Has(id, version)) return;
            var to = Stash(id, version);
            var tmp = to + ".part";
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
            Directory.CreateDirectory(tmp);
            File.Copy(dll, Path.Combine(tmp, id + ".dll"));
            if (Directory.Exists(dir)) CopyDir(dir, Path.Combine(tmp, id));
            Directory.Move(tmp, to); // whole or not at all
            RLog.Msg($"[Launcher] kept {id} {version} for the profiles that use it");
        }
        catch (Exception e) { RLog.Warning($"[Launcher] could not keep {id}: {e.Message}"); }
    }

    /// <summary>
    /// A server's install is about to replace these mods: the versions there now are kept, and every profile that does not
    /// pin them yet stays on them (except <paramref name="except"/>, the server's own profile).
    /// </summary>
    public static void BeforeReplace(IEnumerable<(string id, string version)> wanted, string except)
    {
        foreach (var (id, version) in wanted)
        {
            var now = Current(id);
            if (string.IsNullOrEmpty(now) || string.IsNullOrEmpty(version) || now == version) continue;
            Keep(id);
            if (!Has(id, now)) continue; // could not be kept: nothing to pin to
            foreach (var p in Profiles.All)
                if (p.Name != except && !Profiles.IsVanilla(p) && !p.Versions.ContainsKey(id)) p.Versions[id] = now;
        }
    }

    /// <summary>Puts the versions this profile pins in place (the ones there now are kept first). The game must not be running mods from them: called before a restart.</summary>
    public static void Apply(Profiles.Profile p)
    {
        if (p.Versions.Count == 0) return;
        foreach (var (id, version) in p.Versions.ToList())
        {
            var now = Current(id);
            if (now == null || now == version) continue;
            if (!Has(id, version)) { RLog.Warning($"[Launcher] {id} {version} for profile {p.Name} is not kept: {now} stays"); continue; }
            try
            {
                Keep(id);
                var (dll, dir) = Where(id);
                Catalog.Free(dll);
                Catalog.FreeDir(dir);
                var from = Stash(id, version);
                File.Copy(Path.Combine(from, id + ".dll"), dll);
                if (Directory.Exists(Path.Combine(from, id))) CopyDir(Path.Combine(from, id), dir);
                RLog.Msg($"[Launcher] {id} {now} → {version} for profile {p.Name}");
            }
            catch (Exception e) { RLog.Warning($"[Launcher] could not put {id} {version} back: {e.Message}"); }
        }
    }

    /// <summary>Kept versions no profile pins any more go (run on the worker at start).</summary>
    public static void Prune()
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            var pinned = new HashSet<string>(Profiles.All.SelectMany(p => p.Versions.Select(kv => kv.Key + "/" + Safe(kv.Value))), StringComparer.OrdinalIgnoreCase);
            foreach (var modDir in Directory.GetDirectories(Root))
            {
                var id = Path.GetFileName(modDir);
                foreach (var vDir in Directory.GetDirectories(modDir))
                {
                    var v = Path.GetFileName(vDir);
                    if (v.EndsWith(".part") || !pinned.Contains(id + "/" + v))
                        try { Directory.Delete(vDir, true); } catch { }
                }
                if (!Directory.EnumerateFileSystemEntries(modDir).Any()) try { Directory.Delete(modDir); } catch { }
            }
        }
        catch (Exception e) { RLog.Warning("[Launcher] kept versions: " + e.Message); }
    }

    static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }
}
