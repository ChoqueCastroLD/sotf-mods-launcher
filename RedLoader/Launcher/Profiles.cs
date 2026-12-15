using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// Profiles: each one has its own saved games, game settings, mod settings and set of enabled mods.
/// Only the active profile is "live" (Mods / Mods-disabled, UserData, SonsGameSettings.cfg); the others are kept
/// as snapshots in _Redloader/Profiles/&lt;name&gt;/. Saved games never move: Steam Cloud syncs the Saves folder, so a
/// profile owns save ids instead, and a save that appears while a profile was active becomes that profile's.
/// </summary>
internal static class Profiles
{
    public class Profile
    {
        public string Name { get; set; } = "";
        public List<int> Saves { get; set; } = new();
        public List<string> ModsOn { get; set; } = new();
        public List<string> ModsOff { get; set; } = new();
        public bool Favorite { get; set; }
        public DateTime LastUsed { get; set; }
        /// <summary>Mods downloaded just for this profile (a modpack): deleting it removes them unless another profile uses them.</summary>
        public List<string> Brought { get; set; } = new();
    }

    class Index
    {
        public string Active { get; set; } = Default;
        public List<int> Seen { get; set; } = new();
        public List<Profile> Profiles { get; set; } = new();
    }

    public const string Default = "Default", Vanilla = "Vanilla";

    /// <summary>The built-in profile that plays without any mod: own saves and game settings, no mod list.</summary>
    public static bool IsVanilla(Profile p) => p.Name == Vanilla;
    public static string EmptyMods => Path.Combine(Dir(Vanilla), "NoMods");
    static Index index;

    static string Root => Path.Combine(LoaderEnvironment.GameRootDirectory, "_Redloader", "Profiles");
    static string IndexPath => Path.Combine(Root, "profiles.json");
    static string UserData => Path.Combine(LoaderEnvironment.GameRootDirectory, "UserData");
    static string Dir(string name) => Path.Combine(Root, Safe(name));

    public static IReadOnlyList<Profile> All => Ensure().Profiles;
    public static Profile Active => Ensure().Profiles.First(p => p.Name == index.Active);

    static Index Ensure()
    {
        if (index != null) return index;
        try
        {
            if (File.Exists(IndexPath)) index = JsonSerializer.Deserialize<Index>(File.ReadAllText(IndexPath));
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] profiles.json unreadable: " + e.Message);
        }
        if (index == null)
        {
            // first run: everything there is belongs to the Default profile
            var ids = AllSaveIds();
            index = new Index { Seen = ids.ToList(), Profiles = { new Profile { Name = Default, Saves = ids.ToList() } } };
        }
        if (index.Profiles.All(p => p.Name != Default)) index.Profiles.Insert(0, new Profile { Name = Default });
        if (index.Profiles.All(p => p.Name != Vanilla)) index.Profiles.Insert(1, new Profile { Name = Vanilla });
        if (index.Profiles.All(p => p.Name != index.Active)) index.Active = Default;
        Write();
        return index;
    }

    /// <summary>
    /// Vanilla's mod folder must stay empty. 1.2.0 could turn mods on into it (after a Vanilla start): they go back to Mods.
    /// </summary>
    public static void KeepVanillaEmpty()
    {
        try
        {
            var empty = EmptyMods;
            Directory.CreateDirectory(empty);
            foreach (var path in Directory.GetFileSystemEntries(empty))
            {
                var to = Path.Combine(Catalog.ModsDir, Path.GetFileName(path));
                if (File.Exists(to) || Directory.Exists(to)) { if (Directory.Exists(path)) Catalog.FreeDir(path); else Catalog.Free(path); continue; }
                if (Directory.Exists(path)) Directory.Move(path, to); else File.Move(path, to);
            }
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] vanilla mods folder: " + e.Message);
        }
    }

    /// <summary>Saves made since the last start go to the profile that was active then.</summary>
    public static void Claim()
    {
        var idx = Ensure();
        var ids = AllSaveIds();
        var fresh = ids.Where(i => !idx.Seen.Contains(i)).ToList();
        if (fresh.Count > 0)
        {
            Active.Saves.AddRange(fresh);
            RLog.Msg($"[Launcher] {fresh.Count} new save(s) -> profile {idx.Active}");
        }
        idx.Seen = ids.ToList();
        Write();
    }

    public static bool Owns(Profile p, int saveId) => p.Saves.Contains(saveId);

    /// <summary>Keeps the active profile's snapshot up to date (before PLAY and before switching).</summary>
    public static void Snapshot()
    {
        var p = Active;
        var dir = Dir(p.Name);
        try
        {
            Directory.CreateDirectory(dir);
            if (File.Exists(GameOptions.CfgPath)) File.Copy(GameOptions.CfgPath, Path.Combine(dir, "SonsGameSettings.cfg"), true);
            if (IsVanilla(p)) { Write(); return; }
            var ud = Path.Combine(dir, "UserData");
            if (Directory.Exists(ud)) Directory.Delete(ud, true);
            Directory.CreateDirectory(ud);
            foreach (var f in ModSettingFiles()) File.Copy(f, Path.Combine(ud, Path.GetFileName(f)), true);
            var mods = LauncherWindow.ReadModStates();
            p.ModsOn = mods.Where(m => m.on).Select(m => m.id).ToList();
            p.ModsOff = mods.Where(m => !m.on).Select(m => m.id).ToList();
            Write();
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] profile snapshot failed: " + e.Message);
        }
    }

    /// <summary>Makes another profile the live one. False (nothing changed) if the current one could not be kept.</summary>
    public static bool Switch(string name)
    {
        var idx = Ensure();
        var to = idx.Profiles.FirstOrDefault(p => p.Name == name);
        if (to == null || to.Name == idx.Active) return false;
        Snapshot();
        if (!IsVanilla(Active) && !Directory.Exists(Path.Combine(Dir(idx.Active), "UserData"))) return false;

        var dir = Dir(to.Name);
        var cfg = Path.Combine(dir, "SonsGameSettings.cfg");
        if (File.Exists(cfg)) File.Copy(cfg, GameOptions.CfgPath, true);
        var ud = Path.Combine(dir, "UserData");
        // Vanilla loads no mods: their files and settings stay as the last profile left them
        if (!IsVanilla(to) && Directory.Exists(ud))
        {
            // the current profile's mod settings were just copied away, so they can go
            foreach (var f in ModSettingFiles()) File.Delete(f);
            foreach (var f in Directory.GetFiles(ud)) File.Copy(f, Path.Combine(UserData, Path.GetFileName(f)), true);
        }
        foreach (var (id, on) in IsVanilla(to) ? new() : LauncherWindow.ReadModStates())
        {
            // a mod installed while another profile was in use is off here until it is turned on
            var want = to.ModsOn.Contains(id);
            if (on != want) LauncherWindow.SetMod(id, want);
        }
        idx.Active = to.Name;
        to.LastUsed = DateTime.Now;
        Write();
        GameOptions.Load();
        return true;
    }

    /// <summary>A new profile with the current settings and mods, and no saved games; it becomes the active one.</summary>
    public static string Create(string name)
    {
        var idx = Ensure();
        name = Unique(string.IsNullOrWhiteSpace(name) ? "Profile" : name.Trim());
        Snapshot();
        var from = IsVanilla(Active) ? idx.Profiles.First(x => x.Name == Default) : Active;
        Active.LastUsed = DateTime.Now;
        var p = new Profile { Name = name, LastUsed = DateTime.Now, ModsOn = from.ModsOn.ToList(), ModsOff = from.ModsOff.ToList() };
        idx.Profiles.Add(p);
        idx.Active = name;
        Write();
        Snapshot();
        return name;
    }

    /// <summary>A new profile (a modpack) with exactly these mods on and every other installed mod off; it becomes the active one.</summary>
    public static string CreateWith(string name, List<string> on, ICollection<string> fresh = null)
    {
        var idx = Ensure();
        Snapshot();
        // mods that were only just downloaded for the new profile stay off in the one that was in use
        if (fresh != null && fresh.Count > 0 && !IsVanilla(Active))
        {
            Active.ModsOn.RemoveAll(id => fresh.Contains(id, StringComparer.OrdinalIgnoreCase));
            foreach (var id in fresh) if (!Active.ModsOff.Contains(id, StringComparer.OrdinalIgnoreCase)) Active.ModsOff.Add(id);
        }
        Active.LastUsed = DateTime.Now;
        name = Unique(string.IsNullOrWhiteSpace(name) ? "Modpack" : name.Trim());
        foreach (var (id, isOn) in LauncherWindow.ReadModStates())
        {
            var want = on.Contains(id, StringComparer.OrdinalIgnoreCase);
            if (isOn != want) LauncherWindow.SetMod(id, want);
        }
        var p = new Profile { Name = name, LastUsed = DateTime.Now, Brought = fresh?.ToList() ?? new() };
        idx.Profiles.Add(p);
        idx.Active = name;
        Write();
        Snapshot();
        return name;
    }

    /// <summary>
    /// A server's profile (from SERVERS › JOIN): made the first time, used again after, with exactly these mods on.
    /// It becomes the active one. Its name is returned.
    /// </summary>
    public static string ForServer(string name, List<string> on, ICollection<string> fresh)
    {
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length > 40) name = name.Substring(0, 40).Trim();
        var idx = Ensure();
        var p = idx.Profiles.FirstOrDefault(x => x.Name == name);
        if (p == null || IsVanilla(p) || p.Name == Default) return CreateWith(name, on, fresh);
        if (idx.Active != p.Name)
        {
            // mods that were only just downloaded for the server stay off in the profile that was in use
            // (off on disk before the switch keeps them in the snapshot as off)
            if (fresh != null && !IsVanilla(Active))
                foreach (var id in fresh) LauncherWindow.SetMod(id, false);
            if (!Switch(p.Name)) throw new Exception("could not leave profile " + Active.Name);
        }
        foreach (var (id, isOn) in LauncherWindow.ReadModStates())
        {
            var want = on.Contains(id, StringComparer.OrdinalIgnoreCase);
            if (isOn != want) LauncherWindow.SetMod(id, want);
        }
        if (fresh != null) foreach (var id in fresh) if (!p.Brought.Contains(id, StringComparer.OrdinalIgnoreCase)) p.Brought.Add(id);
        p.LastUsed = DateTime.Now;
        Write();
        Snapshot();
        return p.Name;
    }

    /// <summary>Shown under the profile button: the favourites, or else the three used last (never the one in use).</summary>
    public static List<Profile> Quick()
    {
        var others = Ensure().Profiles.Where(p => p.Name != index.Active).ToList();
        var fav = others.Where(p => p.Favorite).ToList();
        return fav.Count > 0 ? fav : others.OrderByDescending(p => p.LastUsed).Take(3).ToList();
    }

    public static void SetFavorite(string name, bool on)
    {
        var p = Ensure().Profiles.FirstOrDefault(x => x.Name == name);
        if (p == null) return;
        p.Favorite = on;
        Write();
    }

    public static bool Rename(string from, string to)
    {
        var idx = Ensure();
        var p = idx.Profiles.FirstOrDefault(x => x.Name == from);
        to = to?.Trim();
        if (p == null || from == Default || from == Vanilla || string.IsNullOrEmpty(to) || to == from) return false;
        to = Unique(to);
        try
        {
            if (Directory.Exists(Dir(from))) Directory.Move(Dir(from), Dir(to));
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] rename failed: " + e.Message);
            return false;
        }
        p.Name = to;
        if (idx.Active == from) idx.Active = to;
        Write();
        return true;
    }

    /// <summary>Removes a profile that is not the active one; its saved games go to Default, never deleted.</summary>
    public static bool Delete(string name)
    {
        var idx = Ensure();
        var p = idx.Profiles.FirstOrDefault(x => x.Name == name);
        if (p == null || name == Default || name == Vanilla || name == idx.Active) return false;
        idx.Profiles.First(x => x.Name == Default).Saves.AddRange(p.Saves);
        idx.Profiles.Remove(p);
        try { if (Directory.Exists(Dir(name))) Directory.Delete(Dir(name), true); }
        catch (Exception e) { RLog.Error("[Launcher] " + e.Message); }
        Write();
        // like deleting a launcher instance: the mods its modpack brought go with it, unless another profile has them on
        if (p.Brought is { Count: > 0 })
        {
            var used = new HashSet<string>(LauncherWindow.ReadModStates().Where(m => m.on).Select(m => m.id), StringComparer.OrdinalIgnoreCase);
            foreach (var other in idx.Profiles) if (other.Name != idx.Active) used.UnionWith(other.ModsOn);
            foreach (var id in p.Brought.Where(id => !used.Contains(id)))
                Catalog.Remove(Catalog.ById(id), id);
        }
        return true;
    }

    // Mod settings live in UserData; _Redloader.cfg is the loader's own and stays shared.
    static IEnumerable<string> ModSettingFiles() => Directory.Exists(UserData)
        ? Directory.GetFiles(UserData).Where(f => !Path.GetFileName(f).Equals("_Redloader.cfg", StringComparison.OrdinalIgnoreCase))
        : Enumerable.Empty<string>();

    static HashSet<int> AllSaveIds()
    {
        var set = new HashSet<int>();
        var root = Path.Combine(Saves.GameData, "Saves");
        if (!Directory.Exists(root)) return set;
        foreach (var profile in Directory.GetDirectories(root))
        foreach (var kind in new[] { "SinglePlayer", "Multiplayer" })
        {
            var d = Path.Combine(profile, kind);
            if (!Directory.Exists(d)) continue;
            foreach (var s in Directory.GetDirectories(d))
                if (int.TryParse(Path.GetFileName(s), out var id)) set.Add(id);
        }
        return set;
    }

    static string Unique(string name)
    {
        name = new string(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim();
        if (name.Length == 0) name = "Profile";
        if (name.Length > 24)
        {
            // cut at a word, not in the middle of one
            var cut = name.LastIndexOf(' ', 24);
            name = name.Substring(0, cut >= 12 ? cut : 24).TrimEnd();
        }
        var n = name;
        for (int i = 2; Ensure().Profiles.Any(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)); i++) n = $"{name} {i}";
        return n;
    }

    static string Safe(string name) => new(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());

    static void Write()
    {
        try
        {
            Directory.CreateDirectory(Root);
            var tmp = IndexPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(index, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, IndexPath, true);
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] could not write profiles.json: " + e.Message);
        }
    }
}
