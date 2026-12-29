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
        /// <summary>What its title menu shows (a modpack or a server's profile can trim it down, or pin a server).</summary>
        public MenuSetup Menu { get; set; } = new();
        /// <summary>Mods this profile keeps at a version of its own (a server's versions, or the one a server's install replaced): id → version.</summary>
        public Dictionary<string, string> Versions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A profile's title menu: CONTINUE, SINGLE PLAYER and MULTIPLAYER can be hidden (a single-player modpack hides
    /// MULTIPLAYER; a server's modpack can show only PLAY ON its server), and a pinned server is shown first.
    /// </summary>
    public class MenuSetup
    {
        public bool HideContinue { get; set; }
        public bool HideSingle { get; set; }
        public bool HideMulti { get; set; }
        /// <summary>The pinned server: api:&lt;id&gt; (featured), ip:&lt;ip&gt;:&lt;port&gt; (dedicated) or p2p:&lt;name&gt; (a player's game).</summary>
        public string ServerKey { get; set; } = "";
        public string ServerName { get; set; } = "";
        /// <summary>ip:game port of a dedicated server, so it can be found when it is not in the lists.</summary>
        public string ServerAddress { get; set; } = "";
        public int ServerQueryPort { get; set; }
        /// <summary>Typed once on this PC; never exported.</summary>
        public string ServerPassword { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore] public bool HasServer => !string.IsNullOrEmpty(ServerKey);
        /// <summary>Nothing to play from the title but the pinned server.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool ServerOnly => HasServer && HideContinue && HideSingle && HideMulti;
        /// <summary>Something must stay playable: with no server, SINGLE PLAYER comes back.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public bool ShowSingle => !HideSingle || (!HasServer && HideMulti);
    }

    class Index
    {
        public string Active { get; set; } = Default;
        public List<int> Seen { get; set; } = new();
        public List<Profile> Profiles { get; set; } = new();
        /// <summary>The sotf-mods Mods Manager's profiles were brought in once.</summary>
        public bool ManagerImported { get; set; }
    }

    public const string Default = "Default", Vanilla = "Vanilla";

    /// <summary>The built-in profile that plays without any mod: own saves and game settings, no mod list.</summary>
    public static bool IsVanilla(Profile p) => p.Name == Vanilla;
    public static string EmptyMods => Path.Combine(Dir(Vanilla), "NoMods");
    static Index index;
    /// <summary>No profiles.json was there: the launcher starts for the first time on this game (shows the welcome card).</summary>
    public static bool FirstRun;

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
            FirstRun = true;
            // first run: everything there is belongs to the Default profile
            var ids = AllSaveIds();
            index = new Index { Seen = ids.ToList(), Profiles = { new Profile { Name = Default, Saves = ids.ToList() } } };
        }
        if (index.Profiles.All(p => p.Name != Default)) index.Profiles.Insert(0, new Profile { Name = Default });
        if (index.Profiles.All(p => p.Name != Vanilla)) index.Profiles.Insert(1, new Profile { Name = Vanilla });
        if (index.Profiles.All(p => p.Name != index.Active)) index.Active = Default;
        foreach (var p in index.Profiles) { p.Menu ??= new MenuSetup(); p.Saves ??= new(); p.ModsOn ??= new(); p.ModsOff ??= new(); p.Brought ??= new(); p.Versions = new(p.Versions ?? new(), StringComparer.OrdinalIgnoreCase); }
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
            if (File.Exists(GameOptions.CfgPath)) CopyOver(GameOptions.CfgPath, Path.Combine(dir, "SonsGameSettings.cfg"), false);
            if (IsVanilla(p)) { Write(); return; }
            var ud = Path.Combine(dir, "UserData");
            if (Directory.Exists(ud)) DeleteTree(ud);
            Directory.CreateDirectory(ud);
            foreach (var f in ModSettingFiles()) CopyOver(f, Path.Combine(ud, Path.GetFileName(f)), false);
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
        if (File.Exists(cfg)) CopyOver(cfg, GameOptions.CfgPath, true);
        var ud = Path.Combine(dir, "UserData");
        // Vanilla loads no mods: their files and settings stay as the last profile left them
        if (!IsVanilla(to) && Directory.Exists(ud))
        {
            // the current profile's mod settings were just copied away, so they can go
            foreach (var f in ModSettingFiles()) DeleteFile(f);
            foreach (var f in Directory.GetFiles(ud)) CopyOver(f, Path.Combine(UserData, Path.GetFileName(f)), true);
        }
        foreach (var (id, on) in IsVanilla(to) ? new() : LauncherWindow.ReadModStates())
        {
            // a mod installed while another profile was in use is off here until it is turned on
            var want = to.ModsOn.Contains(id);
            if (on != want) LauncherWindow.SetMod(id, want);
        }
        // the versions it keeps of its own (a server's profile, or one a server's install would have changed)
        if (!IsVanilla(to)) ModVersions.Apply(to);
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
    public static string ForServer(string name, List<string> on, ICollection<string> fresh, ServerMods.Server sv = null)
    {
        var made = ForServerProfile(name, on, fresh, sv);
        // a server's own profile shows PLAY ON it first on the title
        var p = Ensure().Profiles.FirstOrDefault(x => x.Name == made);
        if (p != null && sv != null && !p.Menu.HasServer) { Pin(p, sv); Write(); }
        return made;
    }

    /// <summary>The name ForServer gives a server's profile (as Unique shortens it, without the number).</summary>
    public static string ServerProfileName(string name) => Shorten(new string(name.Where(c => !char.IsControl(c)).ToArray()));

    /// <summary>
    /// The profile a server's mods go into: the one it is pinned to (other than Default and Vanilla), else the one with its
    /// name. Found by the pin first, so a long or renamed name still finds it (a second "Server x 2" is never made).
    /// </summary>
    public static Profile ServerProfile(ServerMods.Server sv, string name)
    {
        var idx = Ensure();
        var key = sv != null ? Favorites.KeyOf(sv) : "";
        var shortName = ServerProfileName(name);
        return (key != "" ? idx.Profiles.FirstOrDefault(p => p.Name != Default && !IsVanilla(p) && p.Menu.ServerKey == key && p.Name.StartsWith("Server", StringComparison.OrdinalIgnoreCase)) : null)
               ?? idx.Profiles.FirstOrDefault(p => p.Name != Default && !IsVanilla(p) && p.Name == shortName);
    }

    public static void Save() => Write();

    static string ForServerProfile(string name, List<string> on, ICollection<string> fresh, ServerMods.Server sv)
    {
        var idx = Ensure();
        var p = ServerProfile(sv, name);
        if (p == null) return CreateWith(name, on, fresh);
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

    public static void Pin(Profile p, ServerMods.Server sv)
    {
        var m = p.Menu;
        if (sv == null) { m.ServerKey = m.ServerName = m.ServerAddress = m.ServerPassword = ""; m.ServerQueryPort = 0; m.HideContinue = m.HideSingle = m.HideMulti = false; Write(); return; }
        var key = Favorites.KeyOf(sv);
        if (m.ServerKey != key) m.ServerPassword = "";
        // a password typed for this server in another profile comes along
        if (m.ServerPassword == "")
            m.ServerPassword = Ensure().Profiles.Select(x => x.Menu).FirstOrDefault(x => x.ServerKey == key && x.ServerPassword != "")?.ServerPassword ?? "";
        m.ServerKey = key;
        m.ServerName = sv.Name;
        m.ServerAddress = sv.Dedicated && sv.Ip != "" ? sv.Ip + ":" + sv.Port : "";
        m.ServerQueryPort = sv.QueryPort;
        Write();
    }

    public static void ChangeMenu(Profile p, Action<MenuSetup> change)
    {
        change(p.Menu);
        Write();
    }

    // ---------------------------------------------------------------- saved games between profiles

    /// <summary>Which profile a save belongs to now ("" if none).</summary>
    public static string OwnerOf(int id) => Ensure().Profiles.FirstOrDefault(p => p.Saves.Contains(id))?.Name ?? "";

    /// <summary>Moves a saved game to another profile (nothing on disk changes).</summary>
    public static void GiveSave(int id, string to)
    {
        var idx = Ensure();
        var target = idx.Profiles.FirstOrDefault(p => p.Name == to);
        if (target == null) return;
        foreach (var p in idx.Profiles) p.Saves.Remove(id);
        target.Saves.Add(id);
        Write();
    }

    /// <summary>
    /// A copy of a saved game under a new id, for a profile (single player or multiplayer: a single-player world can
    /// be hosted, a hosted one played alone). The original is not touched. Returns the new id.
    /// </summary>
    public static int CopySave(SaveInfo save, string to, bool multiplayer)
    {
        var idx = Ensure();
        var steamDir = Path.GetDirectoryName(Path.GetDirectoryName(save.Folder))!;
        var used = AllSaveIds();
        var id = 1;
        while (used.Contains(id) || idx.Seen.Contains(id)) id++;
        var dest = Path.Combine(steamDir, multiplayer ? "Multiplayer" : "SinglePlayer", id.ToString("D10"));
        Directory.CreateDirectory(dest);
        try
        {
            foreach (var f in Directory.GetFiles(save.Folder, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(save.Folder, f);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dest, rel))!);
                File.Copy(f, Path.Combine(dest, rel));
            }
        }
        catch
        {
            try { Directory.Delete(dest, true); } catch { }
            throw;
        }
        idx.Seen.Add(id);
        (idx.Profiles.FirstOrDefault(p => p.Name == to) ?? Active).Saves.Add(id);
        Write();
        return id;
    }

    static string Bin => Path.Combine(Root, "DeletedSaves");

    /// <summary>
    /// A deleted saved game goes to _Redloader/Profiles/DeletedSaves (kept 30 days), never straight away: UNDO puts it back.
    /// Returns where it went.
    /// </summary>
    public static string TrashSave(SaveInfo save)
    {
        var idx = Ensure();
        var owner = OwnerOf(save.Id);
        var kind = save.Multiplayer ? "Multiplayer" : "SinglePlayer";
        var steam = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(save.Folder)));
        Directory.CreateDirectory(Bin);
        var to = Path.Combine(Bin, $"{steam}~{kind}~{Path.GetFileName(save.Folder)}~{Safe(owner)}~{DateTime.UtcNow.Ticks}");
        Directory.Move(save.Folder, to);
        foreach (var p in idx.Profiles) p.Saves.Remove(save.Id);
        Write();
        return to;
    }

    /// <summary>Puts a deleted saved game back where it was, in the profile it was in.</summary>
    public static bool RestoreSave(string binDir)
    {
        var parts = Path.GetFileName(binDir).Split('~');
        if (parts.Length < 5 || !Directory.Exists(binDir)) return false;
        var dest = Path.Combine(Saves.GameData, "Saves", parts[0], parts[1], parts[2]);
        if (Directory.Exists(dest)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        Directory.Move(binDir, dest);
        if (int.TryParse(parts[2], out var id))
        {
            var idx = Ensure();
            if (!idx.Seen.Contains(id)) idx.Seen.Add(id);
            (idx.Profiles.FirstOrDefault(p => Safe(p.Name) == parts[3]) ?? Active).Saves.Add(id);
            Write();
        }
        return true;
    }

    /// <summary>Deleted saved games older than 30 days go for good.</summary>
    public static void EmptyBin()
    {
        try
        {
            if (!Directory.Exists(Bin)) return;
            foreach (var d in Directory.GetDirectories(Bin))
            {
                var parts = Path.GetFileName(d).Split('~');
                if (parts.Length >= 5 && long.TryParse(parts[4], out var t) && DateTime.UtcNow - new DateTime(t, DateTimeKind.Utc) > TimeSpan.FromDays(30))
                    try { Directory.Delete(d, true); } catch { }
            }
        }
        catch { }
    }

    /// <summary>
    /// The launcher's own data (profiles, favourites, settings) is copied to _Redloader/Profiles/Backups the first time a
    /// new launcher version starts, so an update can never lose it. The last 5 are kept.
    /// </summary>
    public static void BackupOnUpdate()
    {
        try
        {
            var mark = Path.Combine(Root, "version.txt");
            var was = File.Exists(mark) ? File.ReadAllText(mark).Trim() : "";
            if (was == SelfUpdate.Version) return;
            if (File.Exists(IndexPath))
            {
                var dir = Path.Combine(Root, "Backups", $"{DateTime.Now:yyyy-MM-dd_HHmm}-{(was == "" ? "before" : was)}");
                Directory.CreateDirectory(dir);
                File.Copy(IndexPath, Path.Combine(dir, "profiles.json"), true);
                foreach (var f in new[] { "favorites.txt", "launcher-settings.json" })
                {
                    var from = Path.Combine(Catalog.CacheDir, f);
                    if (File.Exists(from)) File.Copy(from, Path.Combine(dir, f), true);
                }
                foreach (var old in Directory.GetDirectories(Path.Combine(Root, "Backups")).OrderByDescending(x => x).Skip(5))
                    try { Directory.Delete(old, true); } catch { }
                RLog.Msg($"[Launcher] {(was == "" ? "first start of" : "updated " + was + " ->")} {SelfUpdate.Version}: launcher data backed up");
            }
            Directory.CreateDirectory(Root);
            File.WriteAllText(mark, SelfUpdate.Version);
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] data backup: " + e.Message);
        }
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

    // Some players make SonsGameSettings.cfg (or a mod's settings) read-only so nothing changes it. File.Copy keeps that
    // flag on the copy, and the next copy over it or delete of it was refused ("Access to the path ... is denied"),
    // which stopped the profile's snapshot halfway (its mods on/off were not kept). Copies kept in a profile are left
    // writable; a file put back in the game keeps the flag it had there.
    static void CopyOver(string from, string to, bool keepReadOnly)
    {
        var wasReadOnly = File.Exists(to) && Writable(to);
        File.Copy(from, to, true);
        var a = File.GetAttributes(to);
        var want = keepReadOnly && wasReadOnly ? a | FileAttributes.ReadOnly : a & ~FileAttributes.ReadOnly;
        if (want != a) File.SetAttributes(to, want);
    }

    /// <summary>Clears the read-only flag of an existing file (and hidden/system: Windows refuses to copy over those
    /// too); true if it was read-only.</summary>
    static bool Writable(string file)
    {
        var a = File.GetAttributes(file);
        var open = a & ~(FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System);
        if (open != a) File.SetAttributes(file, open == 0 ? FileAttributes.Normal : open);
        return (a & FileAttributes.ReadOnly) != 0;
    }

    static void DeleteFile(string file)
    {
        if (!File.Exists(file)) return;
        Writable(file);
        File.Delete(file);
    }

    static void DeleteTree(string dir)
    {
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) Writable(f);
        Directory.Delete(dir, true);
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

    static string Shorten(string name)
    {
        name = new string(name.Where(c => !Path.GetInvalidFileNameChars().Contains(c)).ToArray()).Trim();
        if (name.Length == 0) name = "Profile";
        if (name.Length > 24)
        {
            // cut at a word, not in the middle of one
            var cut = name.LastIndexOf(' ', 24);
            name = name.Substring(0, cut >= 12 ? cut : 24).TrimEnd();
        }
        return name;
    }

    /// <summary>Forgets the password saved for this server in every profile (it no longer works).</summary>
    public static bool ForgetPassword(string key)
    {
        var any = false;
        foreach (var p in Ensure().Profiles)
            if (p.Menu.ServerKey == key && p.Menu.ServerPassword != "") { p.Menu.ServerPassword = ""; any = true; }
        if (any) Write();
        return any;
    }

    /// <summary>
    /// The old sotf-mods Mods Manager kept its other profiles as folders of mod files in &lt;game&gt;/.sotfmm-profiles (the
    /// active one is what is in Mods, so it already is Default). Each becomes a launcher profile, once: its mods go to
    /// Mods-disabled (a mod already installed stays as it is and is used), and its mods are on in it. Nothing is switched.
    /// </summary>
    public static void ImportManager()
    {
        var idx = Ensure();
        if (idx.ManagerImported) return;
        var root = Path.Combine(LoaderEnvironment.GameRootDirectory, ".sotfmm-profiles");
        try
        {
            if (!Directory.Exists(root)) return;
            var activeFile = Path.Combine(root, "active.txt");
            var active = File.Exists(activeFile) ? File.ReadAllText(activeFile).Trim() : "Default";
            Directory.CreateDirectory(Catalog.DisabledDir);
            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (string.Equals(name, active, StringComparison.OrdinalIgnoreCase)) continue;
                var on = new List<string>();
                foreach (var path in Directory.GetFileSystemEntries(dir))
                {
                    var file = Path.GetFileName(path);
                    if (file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) on.Add(file[..^4]);
                    if (file.EndsWith(".dll.disabled", StringComparison.OrdinalIgnoreCase)) file = file[..^".disabled".Length];
                    var inMods = Path.Combine(Catalog.ModsDir, file);
                    var to = Path.Combine(Catalog.DisabledDir, file);
                    if (File.Exists(inMods) || Directory.Exists(inMods) || File.Exists(to) || Directory.Exists(to)) continue;
                    if (Directory.Exists(path)) Directory.Move(path, to); else File.Move(path, to);
                }
                var p = new Profile { Name = Unique(name == Default || name == Vanilla ? name + " (Mods Manager)" : name), ModsOn = on };
                idx.Profiles.Add(p);
                RLog.Msg($"[Launcher] Mods Manager profile {name} brought in as {p.Name}: {on.Count} mods");
            }
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] Mods Manager profiles: " + e.Message);
        }
        idx.ManagerImported = true;
        Write();
    }

    static string Unique(string name)
    {
        name = Shorten(name);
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
            // (an antivirus or a cloud sync may hold the file for a moment)
            for (var tries = 0; ; tries++)
            {
                try { File.Move(tmp, IndexPath, true); break; }
                catch (IOException) when (tries < 5) { System.Threading.Thread.Sleep(200); }
            }
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] could not write profiles.json: " + e.Message);
        }
    }
}
