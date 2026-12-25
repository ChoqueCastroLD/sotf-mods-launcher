using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// sotf-mods.com in the launcher: the list of mods, libraries, builds and modpacks (cached on disk so it shows at
/// once, refreshed in the background), what is installed, and the install / update / remove jobs. Jobs run one at a
/// time on a worker thread; the window only reads the published state and redraws when it changes.
/// </summary>
internal static class Catalog
{
    public const string Site = "https://sotf-mods.com";

    public class Entry
    {
        public string Id = "", Name = "", Slug = "", User = "", Author = "";
        public string Category = "", Short = "", Description = "", Type = "Mod", Side = "";
        public bool Nsfw, Mp, AllPlayers, Trusted;
        public int Downloads, Week, Pieces;
        public string Latest = "", Image = "", BuildGuid = "", Source = "";
        public DateTime Released;
        public List<string> Images = new(), Deps = new(), Clashes = new();
        public bool IsBuild => Type == "Build";
        /// <summary>The site's multiplayer role (all_players, client_side, host_only, singleplayer_only, unknown).</summary>
        public string Role = "";
        /// <summary>Only the host or the server runs it (an anti-cheat, a server listing): never got to join or with a
        /// modpack, only when chosen by hand.</summary>
        public bool HostOnly => Role == "host_only" || Side == "server";
    }

    public class Pack
    {
        public string Name = "", Slug = "", User = "", Author = "", Image = "", Description = "";
        public int Mods, Downloads;
        public DateTime Updated;
    }

    /// <summary>A mod on disk: where it is and what its manifest says.</summary>
    public class Local
    {
        public string Id, Version;
        public bool On, Lib;
    }

    public static volatile List<Entry> Mods = new();
    public static volatile List<Pack> Packs = new();
    public static volatile Dictionary<string, Local> Installed = new(StringComparer.OrdinalIgnoreCase);
    public static volatile HashSet<string> Builds = new(StringComparer.OrdinalIgnoreCase); // installed build guids
    public static volatile int Scans;
    public static volatile string State = "loading"; // loading | ready | offline
    public static Action Changed = () => { };

    // the job in hand
    public static volatile string Doing = "";
    public static volatile float Progress = -1;
    static volatile string message = "";
    /// <summary>The last thing said about mods (shown on the Mods page for a while: an old line would read as news later).</summary>
    public static string Message { get => message; set { message = value ?? ""; MessageAt = DateTime.UtcNow; } }
    public static DateTime MessageAt;
    public static bool MessageFresh => message != "" && (DateTime.UtcNow - MessageAt).TotalSeconds < (MessageFailed ? 90 : 30);
    public static volatile bool MessageFailed;
    public static readonly ConcurrentDictionary<string, bool> Pending = new(StringComparer.OrdinalIgnoreCase);
    // only downloads and installs hold PLAY back; the silent list refresh and rescans do not
    public static bool Working => Volatile.Read(ref named) > 0;
    static int named;

    static readonly ConcurrentQueue<(string what, Action run)> jobs = new();
    static readonly AutoResetEvent wake = new(false);
    static Thread worker;
    public static readonly HttpClient Http = MakeClient();

    static HttpClient MakeClient()
    {
        // (slow connections far from the site took longer than a minute to start a download)
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(150) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SotfModsLauncher/" + SelfUpdate.Version);
        return c;
    }

    public static string Game => LoaderEnvironment.GameRootDirectory;
    public static string ModsDir => Path.Combine(Game, "Mods");
    public static string DisabledDir => Path.Combine(Game, "Mods-disabled");
    public static string CacheDir => Path.Combine(Game, "_Redloader", "cache");
    static string LocalBuildings => Path.Combine(ModsDir, "BuildShare", "LocalBuildings");

    // ---------------------------------------------------------------- start

    public static void Start()
    {
        if (worker != null) return;
        worker = new Thread(Work) { IsBackground = true, Name = "Launcher catalog" };
        worker.Start();
        SelfUpdate.BootOk();
        SelfUpdate.Clean();
        // the launcher's own update on a thread of its own, at once: a build that fails some PCs a few seconds after its
        // menu opens (1.7.2-1.7.3 on GeForce cards without DLSS) is replaced at the first start that gets this far, not
        // once the mod list is in; and a slow or unreachable GitHub never holds up the mod list
        // (an exception left on a thread of its own would end the game)
        new Thread(() => { try { SelfUpdate.Check(); } catch { } }) { IsBackground = true, Name = "Launcher self-update" }.Start();
        Queue("", Refresh);
        Queue("", Profiles.EmptyBin);
        Queue("", ModVersions.Prune);
        Queue("", EmptyTrash);
    }

    // The game runs behind the menu with its mods loaded: their files can be moved but not overwritten or deleted.
    // In the way files go to cache/trash (same drive, so a rename) and are deleted on a later start.
    static string Trash => Path.Combine(CacheDir, "trash");

    internal static void Free(string path)
    {
        if (!File.Exists(path)) return;
        try { File.Delete(path); return; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        Directory.CreateDirectory(Trash);
        File.Move(path, Path.Combine(Trash, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(path)));
    }

    internal static void FreeDir(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, true); return; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        Directory.CreateDirectory(Trash);
        Directory.Move(dir, Path.Combine(Trash, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(dir)));
    }

    static void EmptyTrash()
    {
        if (!Directory.Exists(Trash)) return;
        foreach (var f in Directory.GetFiles(Trash)) try { File.Delete(f); } catch { }
        foreach (var d in Directory.GetDirectories(Trash)) try { Directory.Delete(d, true); } catch { }
    }

    static void Work()
    {
        try { Rescan(); } catch (Exception e) { RLog.Error("[Launcher] " + e.Message); }
        try { LoadCache(); }
        catch (Exception e)
        {
            // a cache left half-written (the PC turned off, a full disk) is just made again from the site
            RLog.Msg("[Launcher] catalog cache unreadable, made again: " + e.Message);
            try { File.Delete(Path.Combine(CacheDir, "catalog.json")); } catch { }
        }
        Changed();
        while (true)
        {
            if (!jobs.TryDequeue(out var job)) { wake.WaitOne(); continue; }
            Doing = job.what;
            Progress = -1;
            Changed();
            try { job.run(); }
            catch (Exception e)
            {
                if (job.what != "") Say(job.what + " failed: " + Reason(e), true);
                RLog.Error("[Launcher] " + job.what + ": " + e);
            }
            finally
            {
                if (job.what != "") Interlocked.Decrement(ref named);
                Doing = "";
                Progress = -1;
                if (jobs.IsEmpty) Pending.Clear();
                try { Rescan(); } catch { }
                Changed();
            }
        }
    }

    static string Reason(Exception e) => e switch
    {
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Gone or System.Net.HttpStatusCode.NotFound } => "it is no longer on sotf-mods.com",
        HttpRequestException => "no connection to sotf-mods.com",
        TaskCanceledException or OperationCanceledException => "sotf-mods.com did not answer",
        UnauthorizedAccessException => "no permission to write to the game folder",
        IOException io => io.Message,
        _ => e.Message,
    };

    static void Queue(string what, Action run)
    {
        if (what != "") Interlocked.Increment(ref named);
        jobs.Enqueue((what, run));
        wake.Set();
        Changed();
    }

    public static void Tell(string text, bool failed = false) => Say(text, failed);

    /// <summary>Looks at the mod folders again (files may have changed while the launcher was open).</summary>
    public static void RescanSoon() => Queue("", () => { });

    static void Say(string text, bool failed = false)
    {
        if (failed) Telemetry.Failed("mods", text);
        Message = text;
        MessageFailed = failed;
        Changed();
    }

    // ---------------------------------------------------------------- the list

    static void Refresh()
    {
        try
        {
            var list = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var kind in new[] { "Mod", "Library", "Build" })
            foreach (var nsfw in new[] { "", "&nsfw=true" })
            for (int page = 1, pages = 1; page <= pages && page <= 20; page++)
            {
                using var doc = JsonDocument.Parse(GetString($"{Site}/api/mods?type={kind}{nsfw}&approved=true&limit=1000&page={page}"));
                if (doc.RootElement.TryGetProperty("meta", out var meta) && meta.TryGetProperty("pages", out var p) && p.TryGetInt32(out var n)) pages = n;
                foreach (var m in doc.RootElement.GetProperty("data").EnumerateArray())
                {
                    var e = ParseMod(m);
                    if (e.Id != "" || e.IsBuild) list[e.IsBuild ? "build:" + e.Slug + ":" + e.User : e.Id] = e;
                }
            }
            var packs = new List<Pack>();
            using (var doc = JsonDocument.Parse(GetString($"{Site}/api/modpacks?limit=100")))
                foreach (var m in doc.RootElement.GetProperty("data").EnumerateArray())
                    packs.Add(new Pack
                    {
                        Name = Str(m, "name"), Slug = Str(m, "slug"), Image = Str(m, "imageUrl"), User = Str(Obj(m, "user"), "slug"), Author = Str(Obj(m, "user"), "name"),
                        Mods = Int(m, "modsCount"), Downloads = Int(m, "downloads"), Updated = Date(m, "updatedAt"),
                    });
            Roles(list);
            Mods = list.Values.ToList();
            Packs = packs;
            State = "ready";
            Directory.CreateDirectory(CacheDir);
            File.WriteAllText(Path.Combine(CacheDir, "catalog.json"), JsonSerializer.Serialize(new CacheFile { Mods = Mods, Packs = Packs }, CacheJson));
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] sotf-mods.com: " + e.Message);
            State = Mods.Count > 0 ? "ready" : "offline";
            if (Mods.Count == 0) Say("sotf-mods.com is not reachable right now. Installed mods still work.", true);
        }
    }

    /// <summary>The multiplayer role of each mod, from the site's newer list (the older one does not have it). Missing
    /// roles are just unknown: nothing else depends on this list.</summary>
    static void Roles(Dictionary<string, Entry> list)
    {
        try
        {
            for (int page = 1, pages = 1; page <= pages && page <= 30; page++)
            {
                using var doc = JsonDocument.Parse(GetString($"{Site}/api/v2/mods?pageSize=100&page={page}"));
                if (doc.RootElement.TryGetProperty("totalPages", out var tp) && tp.TryGetInt32(out var n)) pages = n;
                foreach (var m in doc.RootElement.GetProperty("items").EnumerateArray())
                    if (Str(m, "manifestId") is { Length: > 0 } id && list.TryGetValue(id, out var e)) e.Role = Str(m, "multiplayerRole");
            }
        }
        catch (Exception e) { RLog.Msg("[Launcher] sotf-mods.com roles: " + e.Message); }
        RLog.Msg("[Launcher] host-only mods (never got to join): " + string.Join(", ", list.Values.Where(x => x.HostOnly).Select(x => x.Id)));
    }

    class CacheFile
    {
        public List<Entry> Mods;
        public List<Pack> Packs;
    }

    static readonly JsonSerializerOptions CacheJson = new() { IncludeFields = true };

    static void LoadCache()
    {
        var f = Path.Combine(CacheDir, "catalog.json");
        if (!File.Exists(f)) return;
        var c = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(f), CacheJson);
        if (c?.Mods == null) return;
        Mods = c.Mods;
        Packs = c.Packs ?? new();
        State = "ready";
    }

    static Entry ParseMod(JsonElement m)
    {
        var e = new Entry
        {
            Id = Str(m, "mod_id"), Name = Str(m, "name"), Slug = Str(m, "slug"), Short = Placeholder(Str(m, "shortDescription")), Description = Placeholder(Str(m, "description")),
            Type = Str(m, "type") is { Length: > 0 } t ? t : "Mod", Side = Str(m, "modSide"), Nsfw = Bool(m, "isNSFW"), Mp = Bool(m, "isMultiplayerCompatible"),
            AllPlayers = Bool(m, "requiresAllPlayers"), Downloads = Int(m, "downloads"), Week = Int(m, "lastWeekDownloads"), Latest = Str(m, "latestVersion"),
            Image = Str(m, "imageUrl"), BuildGuid = Str(m, "buildGuid"), Pieces = Int(m, "numberOfElements"), Source = Str(m, "sourceUrl"),
            Released = Date(m, "lastReleasedAt") is var d && d != default ? d : Date(m, "updatedAt"),
        };
        var u = Obj(m, "user");
        e.User = Str(u, "slug");
        e.Author = Str(u, "name");
        e.Trusted = Bool(u, "isTrusted");
        e.Category = Str(Obj(m, "category"), "name");
        e.Deps = Strings(m, "dependencies");
        e.Clashes = Strings(m, "incompatibilities");
        if (m.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
            foreach (var i in imgs.EnumerateArray())
                if (Str(i, "url") is { Length: > 0 } url && !e.Images.Contains(url)) e.Images.Add(url);
        if (e.Image != "" && !e.Images.Contains(e.Image)) e.Images.Insert(0, e.Image);
        else if (e.Image != "") { e.Images.Remove(e.Image); e.Images.Insert(0, e.Image); }
        if (e.IsBuild && !e.Deps.Contains("BuildShare")) e.Deps.Add("BuildShare");
        return e;
    }

    static JsonElement Obj(JsonElement m, string k) => m.ValueKind == JsonValueKind.Object && m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;
    static string Str(JsonElement m, string k) => m.ValueKind == JsonValueKind.Object && m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static bool Bool(JsonElement m, string k) => m.ValueKind == JsonValueKind.Object && m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
    static int Int(JsonElement m, string k) => m.ValueKind == JsonValueKind.Object && m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
    static DateTime Date(JsonElement m, string k) => DateTime.TryParse(Str(m, k), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d) ? d.ToLocalTime() : default;

    static List<string> Strings(JsonElement m, string k)
    {
        var list = new List<string>();
        if (m.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String && x.GetString() is { Length: > 0 } s) list.Add(s);
                else if (x.ValueKind == JsonValueKind.Object && Str(x, "mod_id") is { Length: > 0 } id) list.Add(id);
        return list;
    }

    // the site fills empty build descriptions with this
    static string Placeholder(string t) => t.Trim().Equals("My Description", StringComparison.OrdinalIgnoreCase) ? "" : t;

    /// <summary>A page of sotf-mods.com, asked again (twice, after 3 and 10 s) when the connection drops or times out.</summary>
    static string GetString(string url)
    {
        for (var tries = 0; ; tries++)
        {
            try { return Http.GetStringAsync(url).GetAwaiter().GetResult(); }
            catch (Exception e) when (tries < 2 && e is HttpRequestException { StatusCode: null } or TaskCanceledException or IOException)
            {
                Thread.Sleep(tries == 0 ? 3000 : 10000);
            }
        }
    }

    public static Entry ById(string id) => id == null ? null : Mods.FirstOrDefault(m => !m.IsBuild && m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    // ---------------------------------------------------------------- what is installed

    /// <summary>Reads Mods, Mods-disabled and Mods/Libs; the window shows this snapshot.</summary>
    public static void Rescan()
    {
        var map = new Dictionary<string, Local>(StringComparer.OrdinalIgnoreCase);
        void Scan(string root, bool on, bool lib)
        {
            if (!Directory.Exists(root)) return;
            foreach (var dll in Directory.GetFiles(root, "*.dll"))
            {
                var id = Path.GetFileNameWithoutExtension(dll);
                if (map.ContainsKey(id)) continue;
                map[id] = new Local { Id = id, On = on, Lib = lib, Version = ManifestVersion(Path.Combine(root, id, "manifest.json")) };
            }
        }
        Scan(ModsDir, true, false);
        Scan(Path.Combine(ModsDir, "Libs"), true, true);
        Scan(DisabledDir, false, false);
        Installed = map;

        var builds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(LocalBuildings))
            foreach (var f in Directory.GetFiles(LocalBuildings, "*.json"))
            {
                builds.Add(Path.GetFileNameWithoutExtension(f));
                var g = BuildGuidOf(f);
                if (g != null) builds.Add(g);
            }
        Builds = builds;
        Scans++;
    }

    internal static string ManifestVersion(string file)
    {
        try
        {
            if (!File.Exists(file)) return "";
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return Str(doc.RootElement, "version");
        }
        catch { return ""; }
    }

    static readonly Regex GuidRx = new("\"Guid\"\\s*:\\s*\"(\\w+)\"");

    static string BuildGuidOf(string file)
    {
        try
        {
            using var r = new StreamReader(file);
            var buf = new char[2048];
            var m = GuidRx.Match(new string(buf, 0, r.Read(buf, 0, buf.Length)));
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    public static bool IsInstalled(Entry e) => e.IsBuild
        ? Builds.Contains(e.BuildGuid) || Builds.Contains(e.Slug)
        : Installed.ContainsKey(e.Id);

    public static Local LocalOf(Entry e) => e.IsBuild ? null : Installed.GetValueOrDefault(e.Id);

    /// <summary>True when sotf-mods.com has a newer version than the manifest on disk.</summary>
    public static bool HasUpdate(Entry e)
    {
        var l = LocalOf(e);
        if (l == null || string.IsNullOrEmpty(l.Version) || string.IsNullOrEmpty(e.Latest)) return false;
        if (Version.TryParse(Norm(l.Version), out var a) && Version.TryParse(Norm(e.Latest), out var b)) return b > a;
        return !string.Equals(l.Version.TrimStart('v', 'V'), e.Latest.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
    }

    static string Norm(string v)
    {
        v = v.Trim().TrimStart('v', 'V');
        var m = Regex.Match(v, @"^\d+(\.\d+){0,3}");
        if (!m.Success) return v;
        return m.Value.Contains('.') ? m.Value : m.Value + ".0";
    }

    public static List<Entry> Updates() => Mods.Where(m => !m.IsBuild && HasUpdate(m)).OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Every dependency found on sotf-mods.com, deepest first, each once.</summary>
    public static List<Entry> DepsOf(Entry e)
    {
        var order = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { e.Id };
        void Walk(Entry x)
        {
            foreach (var id in x.Deps)
            {
                if (!seen.Add(id)) continue;
                var d = ById(id);
                if (d == null) continue;
                Walk(d);
                order.Add(d);
            }
        }
        Walk(e);
        return order;
    }

    /// <summary>Installed mods that say they do not work with e (or that e says it does not work with).</summary>
    public static List<string> ClashesWith(Entry e) => Installed.Values
        .Where(l => !l.Id.Equals(e.Id, StringComparison.OrdinalIgnoreCase)
                    && (e.Clashes.Contains(l.Id, StringComparer.OrdinalIgnoreCase) || (ById(l.Id)?.Clashes.Contains(e.Id, StringComparer.OrdinalIgnoreCase) ?? false)))
        .Select(l => ById(l.Id)?.Name ?? l.Id).ToList();

    /// <summary>Installed mods that need this one.</summary>
    public static List<string> UsedBy(string id) => Installed.Values
        .Where(l => ById(l.Id)?.Deps.Contains(id, StringComparer.OrdinalIgnoreCase) ?? false)
        .Select(l => ById(l.Id)?.Name ?? l.Id).ToList();

    // ---------------------------------------------------------------- jobs

    /// <summary>Installs (or updates, or turns back on) a mod or build with whatever it needs.</summary>
    public static void Install(Entry e)
    {
        var deps = DepsOf(e).Where(d => !Installed.TryGetValue(d.Id, out var l) || !l.On || HasUpdate(d)).ToList();
        foreach (var x in deps.Append(e)) Pending[Key(x)] = true;
        var update = IsInstalled(e) && HasUpdate(e);
        Queue((update ? "Updating " : "Installing ") + e.Name, () =>
        {
            foreach (var d in deps) InstallOne(d);
            InstallOne(e, keepOff: update);
            Say(e.Name + (e.IsBuild ? "" : " " + e.Latest) + (update ? " updated" : " installed") + (deps.Count > 0 ? " with " + string.Join(", ", deps.Select(d => d.Name)) : ""));
        });
    }

    public static void UpdateAll()
    {
        var list = Updates();
        if (list.Count == 0) return;
        foreach (var x in list) Pending[Key(x)] = true;
        Queue("Updating " + list.Count + " mod" + (list.Count == 1 ? "" : "s"), () =>
        {
            int i = 0;
            foreach (var e in list)
            {
                Doing = $"Updating {e.Name} ({++i} of {list.Count})";
                InstallOne(e, keepOff: true);
            }
            Say(list.Count == 1 ? list[0].Name + " updated" : list.Count + " mods updated");
        });
    }

    public static void Remove(Entry e, string localId = null)
    {
        var id = e?.Id ?? localId;
        var name = e?.Name ?? localId;
        Pending[e != null ? Key(e) : id] = true;
        Queue("Removing " + name, () =>
        {
            if (e != null && e.IsBuild)
            {
                if (Directory.Exists(LocalBuildings))
                    foreach (var f in Directory.GetFiles(LocalBuildings, "*.json"))
                        if (Path.GetFileNameWithoutExtension(f).Equals(e.Slug, StringComparison.OrdinalIgnoreCase) || BuildGuidOf(f) == e.BuildGuid)
                            File.Delete(f);
            }
            else
            {
                ValidId(id);
                foreach (var root in new[] { ModsDir, Path.Combine(ModsDir, "Libs"), DisabledDir })
                {
                    foreach (var ext in new[] { ".dll", ".pdb", ".dll.disabled" })
                        Free(Path.Combine(root, id + ext));
                    FreeDir(Path.Combine(root, id));
                }
            }
            Say(name + " removed");
        });
    }

    public static string Key(Entry e) => e.IsBuild ? "build:" + e.Slug : e.Id;

    static void ValidId(string id)
    {
        if (string.IsNullOrEmpty(id) || !Regex.IsMatch(id, @"^[\w.\- ]+$")) throw new Exception("invalid mod id " + id);
    }

    /// <summary>Downloads and installs the latest version. keepOff: an update of a mod that is off leaves it off.</summary>
    static void InstallOne(Entry e, bool keepOff = false, string version = null)
    {
        var url = $"{Site}/api/mods/slug/{Uri.EscapeDataString(e.User)}/{Uri.EscapeDataString(e.Slug)}/download/{Uri.EscapeDataString(string.IsNullOrEmpty(version) ? e.Latest : version)}";
        var tmp = Path.Combine(Path.GetTempPath(), "sotfml-" + Path.GetRandomFileName());
        try
        {
            Download(url, tmp, e.Name);
            Doing = "Installing " + e.Name;
            Progress = -1;
            Changed();
            if (e.IsBuild)
            {
                Directory.CreateDirectory(LocalBuildings);
                // a build already there under another name is replaced, not duplicated
                string target = null;
                foreach (var f in Directory.GetFiles(LocalBuildings, "*.json"))
                    if (BuildGuidOf(f) is { } g && g == e.BuildGuid) target = f;
                File.Copy(tmp, target ?? Path.Combine(LocalBuildings, Safe(e.Slug) + ".json"), true);
                return;
            }
            ValidId(e.Id);
            // a disabled copy comes back first so its folder and files are updated in place
            var wasOff = File.Exists(Path.Combine(DisabledDir, e.Id + ".dll"));
            if (wasOff) LauncherWindow.SetMod(e.Id, true);
            try { Place(e, tmp); }
            finally { if (wasOff && keepOff) LauncherWindow.SetMod(e.Id, false); }
            // installed or updated by hand: the profile in use takes that version, even if it kept one of its own
            if (version == null && Profiles.Active.Versions.Remove(e.Id)) Profiles.Save();
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    // a mod download is a zip or a bare dll
    static void Place(Entry e, string tmp)
    {
        var stray = Path.Combine(ModsDir, e.Id + ".dll.disabled");
        Free(stray);
        bool zip;
        using (var s = File.OpenRead(tmp)) zip = s.ReadByte() == 'P' && s.ReadByte() == 'K';
        if (zip) Extract(tmp);
        else
        {
            var lib = Path.Combine(ModsDir, "Libs", e.Id + ".dll");
            var dll = File.Exists(lib) ? lib : Path.Combine(ModsDir, e.Id + ".dll");
            Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
            Free(dll);
            File.Copy(tmp, dll);
        }
    }

    static string Safe(string name) => Regex.Replace(name, @"[^\w.\-]", "_");

    static void Download(string url, string file, string what)
    {
        for (var tries = 0; ; tries++)
        {
            try { DownloadOnce(url, file, what); return; }
            catch (Exception e) when (tries < 2 && e is HttpRequestException { StatusCode: null } or TaskCanceledException or IOException)
            {
                Doing = $"Downloading {what}: the connection dropped, trying again";
                Changed();
                Thread.Sleep(tries == 0 ? 3000 : 10000);
            }
        }
    }

    static void DownloadOnce(string url, string file, string what)
    {
        Doing = "Downloading " + what;
        Progress = 0;
        Changed();
        using var resp = Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;
        using var src = resp.Content.ReadAsStream();
        using var dst = File.Create(file);
        var buf = new byte[81920];
        long got = 0;
        int n;
        long lastTick = Environment.TickCount64;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            dst.Write(buf, 0, n);
            got += n;
            if (got > 512L << 20) throw new Exception("the download is too big");
            if (Environment.TickCount64 - lastTick > 50)
            {
                lastTick = Environment.TickCount64;
                Progress = total > 0 ? (float)got / total : -1;
                Changed();
            }
        }
        Progress = 1;
    }

    /// <summary>Zips that already contain Mods/ or _Redloader/ go to the game folder, the rest into Mods. Nothing outside the game folder is written.</summary>
    static void Extract(string zipFile)
    {
        var root = Path.GetFullPath(Game).TrimEnd('\\') + "\\";
        using var zip = ZipFile.OpenRead(zipFile);
        var into = zip.Entries.Any(x => x.FullName.StartsWith("Mods/", StringComparison.OrdinalIgnoreCase) || x.FullName.StartsWith("_Redloader/", StringComparison.OrdinalIgnoreCase)) ? "" : "Mods\\";
        foreach (var x in zip.Entries)
        {
            var dest = Path.GetFullPath(Path.Combine(root, into + x.FullName));
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // zip-slip
            if (x.Name == "") { Directory.CreateDirectory(dest); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            Free(dest);
            x.ExtractToFile(dest);
        }
    }

    /// <summary>
    /// Joining a server: its mods (the versions it has) are got, then a profile of its own ("Server name") has them on,
    /// with this PC's other mods that do not matter to it; then <paramref name="then"/> runs on the menu's thread.
    /// </summary>
    public static void ForServer(ServerMods.Server s, ServerMods.Plan plan, Action then)
    {
        foreach (var (e, _) in plan.Get) Pending[Key(e)] = true;
        Queue("Getting the mods of " + s.Name, () =>
        {
            var fresh = plan.Get.Where(g => !Installed.ContainsKey(g.e.Id)).Select(g => g.e.Id).ToList();
            // the versions this changes stay as they are for the other profiles
            var sp = Profiles.ServerProfile(s, "Server " + s.Name);
            ModVersions.BeforeReplace(plan.Get.Select(g => (g.e.Id, g.version)), sp?.Name ?? Profiles.ServerProfileName("Server " + s.Name));
            // a server's profile used before follows the server's versions now (switching to it must not put old ones back)
            if (sp != null && s.Mods != null)
                foreach (var (id, v) in s.Mods)
                    if (!string.IsNullOrEmpty(v)) sp.Versions[id] = v;
            int i = 0;
            foreach (var (e, version) in plan.Get)
            {
                Doing = $"{s.Name}: {e.Name} {(version != "" ? version : e.Latest)} ({++i} of {plan.Get.Count})";
                InstallOne(e, version: version);
            }
            Rescan();
            var made = Profiles.ForServer("Server " + s.Name, plan.On, fresh, s);
            // and the server's profile keeps the server's versions, whatever the others do later
            var mp = Profiles.All.FirstOrDefault(x => x.Name == made);
            if (mp != null)
            {
                foreach (var (id, v) in s.Mods ?? new())
                {
                    if (string.IsNullOrEmpty(v)) continue;
                    if (ModVersions.Current(id) == v) { mp.Versions[id] = v; ModVersions.Keep(id); }
                    else mp.Versions.Remove(id); // not to be had in that version: it uses what there is
                }
                Profiles.Save();
            }
            LauncherWindow.OnUi(LauncherWindow.Reload);
            Say(plan.Get.Count > 0 ? $"{plan.Get.Count} mod{(plan.Get.Count == 1 ? "" : "s")} got for {s.Name}; profile {made} in use" : $"Profile {made} in use for {s.Name}");
            // after this job (PLAY waits while a download job runs)
            Queue("", () => LauncherWindow.OnUi(then));
        });
    }

    // ---------------------------------------------------------------- modpacks

    public class PackMod
    {
        public string Id, Name, Note;
        public bool Available;
    }

    static readonly ConcurrentDictionary<string, List<PackMod>> packMods = new();

    /// <summary>The mods in a modpack (fetched once, null while loading).</summary>
    public static List<PackMod> ModsOf(Pack p)
    {
        var key = p.User + "/" + p.Slug;
        if (packMods.TryGetValue(key, out var list)) return list;
        packMods[key] = null;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var result = new List<PackMod>();
            try
            {
                using var doc = JsonDocument.Parse(GetString($"{Site}/api/modpacks/slug/{Uri.EscapeDataString(p.User)}/{Uri.EscapeDataString(p.Slug)}"));
                var data = doc.RootElement.GetProperty("data");
                if (Str(data, "description") is { Length: > 0 } d) p.Description = d;
                foreach (var m in data.GetProperty("mods").EnumerateArray())
                    result.Add(new PackMod { Id = Str(m, "mod_id"), Name = Str(m, "name"), Note = Str(m, "note"), Available = !m.TryGetProperty("available", out var a) || a.ValueKind != JsonValueKind.False });
            }
            catch (Exception e) { RLog.Warning("[Launcher] modpack: " + e.Message); }
            packMods[key] = result;
            Changed();
        });
        return null;
    }

    /// <summary>A modpack becomes a new profile: its mods (latest versions, with what they need) on, everything else off.</summary>
    public static void InstallPack(Pack p)
    {
        Pending["pack:" + p.Slug] = true;
        Queue("Installing modpack " + p.Name, () =>
            Import(GetString($"{Site}/api/modpacks/slug/{Uri.EscapeDataString(p.User)}/{Uri.EscapeDataString(p.Slug)}/download"), "Modpack " + p.Name));
    }

    /// <summary>A .sotfprofile file (from this launcher or the SotF Mods Manager) as a new profile.</summary>
    public static void ImportFile(string file)
    {
        var json = File.ReadAllText(file);
        Queue("Importing " + Path.GetFileNameWithoutExtension(file), () => Import(json, Path.GetFileNameWithoutExtension(file)));
    }

    // {"profile": name, "mods": [{"id", "name", "user", "slug", "version", "note"}], "configs": {"url", "sha256"}}
    static void Import(string json, string what)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ids = new List<string>();
        if (root.TryGetProperty("mods", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var m in list.EnumerateArray())
                if (Str(m, "id") is { Length: > 0 } id && !ids.Contains(id, StringComparer.OrdinalIgnoreCase)) ids.Add(id);
        if (State != "ready") throw new Exception("the list from sotf-mods.com is not loaded yet");
        var found = ids.Select(ById).Where(x => x != null).ToList();
        var missing = ids.Count - found.Count;
        // host-only mods (an anti-cheat, a server listing) belong to whoever runs the server, not to its players
        var hostOnly = found.Where(e => e.HostOnly).Select(e => e.Name).ToList();
        found = found.Where(e => !e.HostOnly).ToList();
        var all = new List<Entry>();
        foreach (var e in found)
            foreach (var x in DepsOf(e).Append(e))
                if (!all.Contains(x)) all.Add(x);
        var fresh = all.Where(e => !e.IsBuild && !Installed.ContainsKey(e.Id)).Select(e => e.Id).ToList();
        // a mod the pack updates stays on its version in the profiles there are now (the pack's profile, made after, gets the new one)
        // (saved with the index when the pack's profile is made)
        ModVersions.BeforeReplace(all.Where(e => !e.IsBuild && Installed.ContainsKey(e.Id) && HasUpdate(e)).Select(e => (e.Id, e.Latest)), null);
        int i = 0;
        foreach (var e in all)
        {
            i++;
            if (Installed.ContainsKey(e.Id) && !HasUpdate(e)) continue;
            Doing = $"{what}: {e.Name} ({i} of {all.Count})";
            // (by its version, so the profile in use keeps the version it was just pinned to: the pack's profile takes the new one)
            InstallOne(e, version: string.IsNullOrEmpty(e.Latest) ? null : e.Latest);
        }
        Rescan();
        var on = all.Select(x => x.Id).ToList();
        var name = Str(root, "profile") is { Length: > 0 } n ? n : what;
        string made = null;
        var menu = ReadMenu(root);
        LauncherWindow.OnUi(() =>
        {
            made = Profiles.CreateWith(name, on, fresh);
            if (menu != null && Profiles.All.FirstOrDefault(x => x.Name == made) is { } p) Profiles.ChangeMenu(p, m =>
            {
                m.HideContinue = menu.HideContinue; m.HideSingle = menu.HideSingle; m.HideMulti = menu.HideMulti;
                m.ServerKey = menu.ServerKey; m.ServerName = menu.ServerName; m.ServerAddress = menu.ServerAddress; m.ServerQueryPort = menu.ServerQueryPort;
            });
            LauncherWindow.Reload();
        });
        if (root.TryGetProperty("configs", out var cfg) && cfg.ValueKind == JsonValueKind.Object) ApplyConfigs(cfg);
        Say($"{what} is now profile {made}: {all.Count} mod{(all.Count == 1 ? "" : "s")}" + (missing > 0 ? $", {missing} not on sotf-mods.com any more" : "")
            + (hostOnly.Count > 0 ? $" (left out, only the host needs {(hostOnly.Count == 1 ? "it" : "them")}: {string.Join(", ", hostOnly)})" : ""), missing > 0);
    }

    // "launcher": {"menu": {"hideContinue", "hideSingle", "hideMulti"}, "server": {"key", "name", "address", "queryPort"}}
    // (only this launcher reads it; the Mods Manager ignores it). The server password is never in it.
    static Profiles.MenuSetup ReadMenu(JsonElement root)
    {
        if (!root.TryGetProperty("launcher", out var l) || l.ValueKind != JsonValueKind.Object) return null;
        var m = new Profiles.MenuSetup();
        bool B(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
        if (l.TryGetProperty("menu", out var menu) && menu.ValueKind == JsonValueKind.Object)
        {
            m.HideContinue = B(menu, "hideContinue");
            m.HideSingle = B(menu, "hideSingle");
            m.HideMulti = B(menu, "hideMulti");
        }
        if (l.TryGetProperty("server", out var sv) && sv.ValueKind == JsonValueKind.Object && Str(sv, "key") is { Length: > 4 } key
            && (key.StartsWith("api:") || key.StartsWith("ip:") || key.StartsWith("p2p:")))
        {
            m.ServerKey = key.Length > 200 ? key[..200] : key;
            m.ServerName = new string((Str(sv, "name") ?? "").Where(c => !char.IsControl(c)).Take(80).ToArray());
            m.ServerAddress = Str(sv, "address") is { Length: < 80 } a && System.Text.RegularExpressions.Regex.IsMatch(a, @"^[\w.\-]+:\d{1,5}$") ? a : "";
            m.ServerQueryPort = sv.TryGetProperty("queryPort", out var q) && q.TryGetInt32(out var qp) && qp is > 0 and < 65536 ? qp : 0;
        }
        return m;
    }

    /// <summary>The active profile's mods from sotf-mods.com, in the format the Mods Manager and modpacks use.</summary>
    public static int Export(string file, string profile)
    {
        var mods = Installed.Values.Where(l => l.On && !l.Lib).Select(l => ById(l.Id)).Where(e => e != null)
            .Select(e => new Dictionary<string, string> { ["id"] = e.Id, ["name"] = e.Name, ["user"] = e.User, ["slug"] = e.Slug, ["version"] = e.Latest }).ToList();
        var data = new Dictionary<string, object> { ["profile"] = profile, ["game"] = "Sons of the Forest", ["mods"] = mods };
        var m = Profiles.All.FirstOrDefault(x => x.Name == profile)?.Menu;
        if (m != null && (m.HideContinue || m.HideSingle || m.HideMulti || m.HasServer))
        {
            var launcher = new Dictionary<string, object> { ["menu"] = new Dictionary<string, bool> { ["hideContinue"] = m.HideContinue, ["hideSingle"] = m.HideSingle, ["hideMulti"] = m.HideMulti } };
            if (m.HasServer) launcher["server"] = new Dictionary<string, object> { ["key"] = m.ServerKey, ["name"] = m.ServerName, ["address"] = m.ServerAddress, ["queryPort"] = m.ServerQueryPort };
            data["launcher"] = launcher;
        }
        File.WriteAllText(file, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        return mods.Count;
    }

    // Mod settings that come with a modpack: a zip on sotf-mods.com checked against its hash, written only into UserData or Mods.
    static void ApplyConfigs(JsonElement c)
    {
        var url = new Uri(Str(c, "url"));
        if (url.Scheme != "https" || url.Host != "sotf-mods.com" && !url.Host.EndsWith(".sotf-mods.com")) return;
        var zip = Http.GetByteArrayAsync(url).GetAwaiter().GetResult();
        if (zip.Length > 16 << 20) return;
        var hash = Convert.ToHexString(SHA256.HashData(zip));
        if (!hash.Equals(Str(c, "sha256"), StringComparison.OrdinalIgnoreCase)) throw new Exception("the modpack settings do not match their hash");
        var root = Path.GetFullPath(Game).TrimEnd('\\') + "\\";
        using var archive = new ZipArchive(new MemoryStream(zip));
        foreach (var x in archive.Entries.Take(500))
        {
            if (x.Name == "") continue;
            var dest = Path.GetFullPath(Path.Combine(root, x.FullName));
            var rel = dest.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? dest.Substring(root.Length) : null;
            if (rel == null || !(rel.StartsWith("UserData\\", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("Mods\\", StringComparison.OrdinalIgnoreCase))) continue;
            if (rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            x.ExtractToFile(dest, true);
        }
    }
}
