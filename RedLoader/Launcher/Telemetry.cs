using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// Anonymous usage and crash reports, on by default and off with OPTIONS › LAUNCHER (or SOTFML_NO_TELEMETRY=1).
/// <para>
/// What is sent: a random install id made on this PC (not tied to Steam, the PC or the person), the launcher and Windows
/// versions, the language, which pages and buttons were used (counts), how long the menu and the game were used, the
/// installed mods (ids, versions, on/off), launcher errors, and after a crash or mod errors a report with a code the
/// player can give for help, carrying the errors and the end of the game's log with names, paths, Steam ids, IPs and
/// e-mail addresses removed. Never sent: Steam names or ids, profile or save names, server passwords or addresses.
/// </para>
/// Events wait in cache/telemetry.jsonl and reports in cache/reports, sent from a background thread when the menu opens
/// and when it closes; what cannot be sent stays (capped) for the next time. Nothing runs per frame.
/// </summary>
internal static class Telemetry
{
    public const string Key = "Launcher.Telemetry";
    /// <summary>A test server instead of sotf-mods.com: SOTFML_TELEMETRY_URL, or the first line of cache/telemetry.test.</summary>
    static string TestUrl
    {
        get
        {
            if (Environment.GetEnvironmentVariable("SOTFML_TELEMETRY_URL") is { Length: > 0 } u) return u.TrimEnd('/');
            try
            {
                var f = Path.Combine(Catalog.CacheDir, "telemetry.test");
                return File.Exists(f) ? File.ReadAllLines(f).FirstOrDefault()?.Trim().TrimEnd('/') ?? "" : "";
            }
            catch { return ""; }
        }
    }
    static string Base => TestTarget ? TestUrl : Catalog.Site + "/api/v2/launcher";
    static bool TestTarget => TestUrl.StartsWith("http://127.0.0.1:");

    /// <summary>Allowed by the player (and never from the quiet test runs, unless pointed at a test server).</summary>
    public static bool On => GameOptions.LauncherOn(Key, true)
                             && Environment.GetEnvironmentVariable("SOTFML_NO_TELEMETRY") != "1"
                             && (!LauncherWindow.Quiet || TestTarget);

    static string Cache => Catalog.CacheDir;
    static string QueueFile => Path.Combine(Cache, "telemetry.jsonl");
    static string ReportsDir => Path.Combine(Cache, "reports");
    static readonly object gate = new();
    static readonly ConcurrentDictionary<string, int> counts = new();
    static readonly string session = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
    static DateTime menuOpened = DateTime.UtcNow, playStarted;
    static int errorsSent;
    static bool started;

    /// <summary>The code of the last game's report (crash or mod errors), shown on the title; "" if none.</summary>
    public static string LastCode { get; private set; } = "";

    static string installId;
    static string InstallId
    {
        get
        {
            if (installId != null) return installId;
            var f = Path.Combine(Cache, "install-id");
            try { installId = File.Exists(f) ? File.ReadAllText(f).Trim() : ""; } catch { installId = ""; }
            if (!Regex.IsMatch(installId, "^[0-9a-f]{32}$"))
            {
                installId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                try { Directory.CreateDirectory(Cache); File.WriteAllText(f, installId); } catch { }
            }
            return installId;
        }
    }

    // ------------------------------------------------------------------ what the launcher calls

    /// <summary>A page or button was used (a count, nothing else).</summary>
    public static void Count(string what)
    {
        if (what.Length <= 60) counts.AddOrUpdate(what, 1, (_, n) => n + 1);
    }

    /// <summary>The menu opened (once per menu): the start event, the last game's report, then a send.</summary>
    public static void MenuOpened(List<(string id, string version, bool on)> mods, bool firstRun, int profiles)
    {
        menuOpened = DateTime.UtcNow;
        if (!On) { DropAll(); return; }
        if (!started)
        {
            started = true;
            // the launcher's own errors (short and cleaned), as they happen in the menu
            RLog.ErrorCallbackHandler += (_, text) => { if (text != null && text.Contains("[Launcher]")) Failed("launcher", text); };
            Add(new JsonObject
            {
                ["t"] = "start",
                ["firstRun"] = firstRun,
                ["profiles"] = profiles,
                ["profileKind"] = ProfileKind(),
                ["modsOn"] = mods.Count(m => m.on),
                ["modsOff"] = mods.Count(m => !m.on),
                ["mods"] = ModsJson(mods),
                ["preload"] = GameOptions.Preload,
                ["customLogo"] = CustomArt.Get(CustomArt.Logo) != null,
                ["customBackground"] = CustomArt.Get(CustomArt.Background) != null,
                ["readyMs"] = (long)(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds,
            });
            if (Session.Crashed || Session.Errors > 0) MakeReport(mods);
        }
        SendSoon();
    }

    /// <summary>The menu closed with a choice: what was used in it, then a send.</summary>
    public static void MenuClosed(string choice)
    {
        if (!On) return;
        var used = new JsonObject();
        foreach (var k in counts.Keys.ToList()) if (counts.TryRemove(k, out var n)) used[k] = n;
        Add(new JsonObject
        {
            ["t"] = "menu",
            ["seconds"] = (int)(DateTime.UtcNow - menuOpened).TotalSeconds,
            ["choice"] = choice,
            ["profileKind"] = ProfileKind(),
            ["used"] = used,
        });
        if (choice != "quit") playStarted = DateTime.UtcNow;
        SendSoon();
    }

    /// <summary>The game quits after being played: how long (written now, sent at the next start).</summary>
    public static void GameEnded()
    {
        if (!On || playStarted == default) return;
        Add(new JsonObject { ["t"] = "play", ["minutes"] = Math.Round((DateTime.UtcNow - playStarted).TotalMinutes, 1), ["profileKind"] = ProfileKind() });
        playStarted = default;
    }

    /// <summary>Something failed (a join, an install, the launcher itself): where, and a short, cleaned reason.</summary>
    public static void Failed(string where, string reason)
    {
        if (!On || errorsSent >= 15) return;
        errorsSent++;
        reason = Scrub(reason ?? "");
        Add(new JsonObject { ["t"] = "error", ["where"] = where, ["reason"] = reason.Length > 300 ? reason[..300] : reason });
    }

    // ------------------------------------------------------------------ crash / errors report

    static void MakeReport(List<(string id, string version, bool on)> mods)
    {
        try
        {
            var code = NewCode();
            var errors = Tail(Session.ErrorsFile, 200_000);
            var report = new JsonObject
            {
                ["install"] = InstallId,
                ["code"] = code,
                ["kind"] = Session.Crashed ? "crash" : "errors",
                ["at"] = DateTime.UtcNow.ToString("O"),
                ["launcher"] = SelfUpdate.Version,
                ["os"] = Environment.OSVersion.Version.ToString(),
                ["profileKind"] = Session.LastProfileKind ?? ProfileKind(),
                ["errorCount"] = Session.Errors,
                ["firstError"] = Scrub(Session.FirstError),
                ["suspects"] = new JsonArray(Suspects(errors, mods.Where(m => m.on).Select(m => m.id).ToList()).Select(x => (JsonNode)x).ToArray()),
                ["mods"] = ModsJson(mods),
                ["logs"] = new JsonObject
                {
                    ["errors"] = Scrub(errors),
                    ["game"] = Scrub(Tail(Session.GameLog, 300_000)),
                    ["unityCrash"] = Scrub(UnityCrash()),
                },
            };
            // the site takes up to 768 KB: the game log's tail is cut until it fits
            var json = report.ToJsonString();
            for (var keep = 300_000; Encoding.UTF8.GetByteCount(json) > MaxReport && keep > 1000; keep /= 2)
            {
                var logs = report["logs"]!.AsObject();
                var game = logs["game"]!.GetValue<string>();
                logs["game"] = game.Length > keep / 2 ? game[^(keep / 2)..] : game;
                if (keep <= 40_000) { var err = logs["errors"]!.GetValue<string>(); logs["errors"] = err.Length > keep ? err[^keep..] : err; logs["unityCrash"] = ""; }
                json = report.ToJsonString();
            }
            Directory.CreateDirectory(ReportsDir);
            File.WriteAllText(Path.Combine(ReportsDir, code + ".json"), json);
            LastCode = code;
            Add(new JsonObject { ["t"] = "report", ["code"] = code, ["kind"] = report["kind"]!.GetValue<string>() });
            RLog.Msg($"[Launcher] report {code} made ({report["kind"]})");
        }
        catch (Exception e) { RLog.Warning("[Launcher] report: " + e.Message); }
    }

    // easy to read out and type: no 0/O, 1/I/L
    const string CodeChars = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";
    static string NewCode()
    {
        var b = RandomNumberGenerator.GetBytes(8);
        var sb = new StringBuilder("SML-");
        for (int i = 0; i < 8; i++) { if (i == 4) sb.Append('-'); sb.Append(CodeChars[b[i] % CodeChars.Length]); }
        return sb.ToString();
    }

    /// <summary>The mods named in the error headers ("### 12:00:01 ModName"), most errors first.</summary>
    static readonly Regex FrameRx = new(@"^\s+at ([A-Za-z0-9_]+)[.`]", RegexOptions.Multiline);
    static readonly string[] NotMods = { "System", "HarmonyLib", "Il2CppInterop", "Il2CppSystem", "Il2Cpp", "SonsSdk", "RedLoader", "UnityEngine", "Sons", "Endnight", "TheForest", "MonoMod", "Bolt", "FMOD" };

    /// <summary>The mods the errors point at, most often named first: the section a mod logged under, the first frame of
    /// a stack trace that is a mod's code, and mods the loader refused (no manifest).</summary>
    static IEnumerable<string> Suspects(string errors, List<string> modsOn)
    {
        string Norm(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        // a namespace is rarely the mod's id to the letter (CustomStacksMain, KelvinGPT for Kelvin_GPT)
        string Mod(string ns)
        {
            var n = Norm(ns);
            return modsOn.FirstOrDefault(id => Norm(id) == n)
                   ?? modsOn.Where(id => Norm(id).Length >= 4 && (n.StartsWith(Norm(id)) || Norm(id).StartsWith(n) && n.Length >= 4)).OrderByDescending(id => id.Length).FirstOrDefault()
                   ?? ns;
        }
        var found = new List<string>();
        foreach (var entry in Regex.Split(errors, @"(?m)^### ").Skip(1))
        {
            var head = Regex.Match(entry, @"^\d\d:\d\d:\d\d ?(.*)").Groups[1].Value.Trim();
            if (head.Length is > 0 and < 60) { found.Add(head); continue; }
            var refused = Regex.Match(entry, @"^(?:.*
)?(.{1,60}?) does not have a manifest\.json");
            if (refused.Success) { found.Add(refused.Groups[1].Value.Trim()); continue; }
            var frame = FrameRx.Matches(entry).Select(m => m.Groups[1].Value).FirstOrDefault(ns => !NotMods.Contains(ns));
            if (frame != null) found.Add(Mod(frame));
        }
        return found.GroupBy(x => x, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(5).Select(g => g.Key);
    }

    /// <summary>Unity's own crash report of the last game (error.log of the newest crash folder, if it is recent).</summary>
    static string UnityCrash()
    {
        try
        {
            var root = Path.Combine(Path.GetTempPath(), "Endnight", "SonsOfTheForest", "Crashes");
            if (!Directory.Exists(root)) return "";
            var newest = new DirectoryInfo(root).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc).FirstOrDefault();
            if (newest == null || DateTime.UtcNow - newest.LastWriteTimeUtc > TimeSpan.FromDays(2)) return "";
            var log = Path.Combine(newest.FullName, "error.log");
            return File.Exists(log) ? Tail(log, 100_000) : "";
        }
        catch { return ""; }
    }

    static string Tail(string file, int max)
    {
        try
        {
            if (!File.Exists(file)) return "";
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > max) fs.Seek(-max, SeekOrigin.End);
            using var r = new StreamReader(fs);
            return r.ReadToEnd();
        }
        catch { return ""; }
    }

    // ------------------------------------------------------------------ privacy

    static List<(Regex rx, string with)> scrubbers;

    /// <summary>Removes what could point at a person: their names, paths, Steam ids, addresses and e-mails.</summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        scrubbers ??= MakeScrubbers();
        foreach (var (rx, with) in scrubbers) text = rx.Replace(text, with);
        return text;
    }

    static List<(Regex, string)> MakeScrubbers()
    {
        var list = new List<(Regex, string)>();
        var names = new List<string> { Environment.UserName, Environment.MachineName };
        try
        {
            // the Steam account and persona names known on this PC
            var steam = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            var users = steam != null ? Path.Combine(steam, "config", "loginusers.vdf") : null;
            if (users != null && File.Exists(users))
                foreach (Match m in Regex.Matches(File.ReadAllText(users), "\"(?:AccountName|PersonaName)\"\\s+\"([^\"]+)\""))
                    names.Add(m.Groups[1].Value);
        }
        catch { }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 3) list.Add((new Regex(Regex.Escape(profile), RegexOptions.IgnoreCase), "%USERPROFILE%"));
        list.Add((new Regex(@"(?<=\\Users\\)[^\\/\r\n]+", RegexOptions.IgnoreCase), "<user>"));
        list.Add((new Regex(@"\b7656119\d{10}\b"), "<steamid>"));
        list.Add((new Regex(@"[\w.+-]+@[\w-]+\.[\w.-]+"), "<email>"));
        list.Add((new Regex(@"(?<!Version=)\b(?!127\.0\.0\.1\b)(?!0\.0\.0\.0\b)(?:\d{1,3}\.){3}\d{1,3}\b"), "<ip>"));
        foreach (var n in names.Where(n => n != null && n.Trim().Length >= 3).Select(n => n.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
            list.Add((new Regex(@"(?<![\w])" + Regex.Escape(n) + @"(?![\w])", RegexOptions.IgnoreCase), "<name>"));
        return list;
    }

    internal static string ProfileKind()
    {
        try
        {
            var p = Profiles.Active;
            if (Profiles.IsVanilla(p)) return "vanilla";
            if (p.Name == Profiles.Default) return "default";
            if (p.Menu.HasServer && p.Name.StartsWith("Server", StringComparison.OrdinalIgnoreCase)) return "server";
            if (p.Brought.Count > 0) return "modpack";
            return "custom";
        }
        catch { return "?"; }
    }

    static JsonArray ModsJson(List<(string id, string version, bool on)> mods) =>
        new(mods.Take(300).Select(m => (JsonNode)new JsonObject { ["id"] = m.id, ["v"] = m.version, ["on"] = m.on }).ToArray());

    // ------------------------------------------------------------------ queue and sending

    static void Add(JsonObject e)
    {
        e["at"] ??= DateTime.UtcNow.ToString("O");
        e["session"] = session;
        lock (gate)
        {
            try
            {
                Directory.CreateDirectory(Cache);
                File.AppendAllText(QueueFile, e.ToJsonString() + "\n");
            }
            catch { }
        }
    }

    const int MaxReport = 740_000, MaxBatch = 120_000, MaxEvents = 900; // the site: 768 KB, 128 KB, 1000 events
    enum Sent { Ok, Later, Drop }

    static int sending;

    static void SendSoon()
    {
        if (Interlocked.Exchange(ref sending, 1) == 1) return;
        new Thread(() =>
        {
            try { Send(); }
            catch (Exception e) { RLog.Msg("[Launcher] telemetry not sent: " + e.Message); }
            finally { sending = 0; }
        }) { IsBackground = true, Name = "telemetry", Priority = ThreadPriority.BelowNormal }.Start();
    }

    static void Send()
    {
        // reports first: they carry the codes players give for help
        if (Directory.Exists(ReportsDir))
        {
            var files = new DirectoryInfo(ReportsDir).GetFiles("SML-*.json").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            // at most 5 waiting, none older than 14 days
            foreach (var old in files.Skip(5).Concat(files.Take(5).Where(f => DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromDays(14)))) try { old.Delete(); } catch { }
            foreach (var f in files.Take(5).Where(f => f.Exists))
            {
                var sent = Post("/crash", File.ReadAllText(f.FullName));
                if (sent == Sent.Later) return;
                f.Delete();
                RLog.Msg("[Launcher] report " + Path.GetFileNameWithoutExtension(f.Name) + (sent == Sent.Ok ? " sent" : " refused by the site, dropped"));
            }
        }

        string[] lines;
        lock (gate)
        {
            if (!File.Exists(QueueFile)) return;
            lines = File.ReadAllLines(QueueFile).Where(l => l.StartsWith("{")).ToArray();
            // kept for later: the newest 300
            if (lines.Length > 300) { lines = lines[^300..]; File.WriteAllLines(QueueFile, lines); }
        }
        var head = "{\"install\":\"" + InstallId + "\",\"launcher\":\"" + SelfUpdate.Version + "\",\"os\":\"" + Environment.OSVersion.Version
                   + "\",\"lang\":\"" + CultureInfo.CurrentUICulture.TwoLetterISOLanguageName + "\",\"events\":[";
        // in batches under the site's size and count limits, oldest first
        var done = 0;
        while (done < lines.Length)
        {
            int n = 0, size = head.Length + 2;
            while (done + n < lines.Length && n < MaxEvents && (n == 0 || size + Encoding.UTF8.GetByteCount(lines[done + n]) + 1 <= MaxBatch))
                size += Encoding.UTF8.GetByteCount(lines[done + n++]) + 1;
            var sent = Post("/telemetry", head + string.Join(",", lines.Skip(done).Take(n)) + "]}");
            if (sent == Sent.Later) break;
            done += n; // sent, or refused as malformed (sending it again would not help)
        }
        if (done == 0) return;
        lock (gate)
        {
            // events added while it was sent stay
            var now = File.Exists(QueueFile) ? File.ReadAllLines(QueueFile) : Array.Empty<string>();
            var rest = now.Skip(done).ToArray();
            if (rest.Length == 0) File.Delete(QueueFile); else File.WriteAllLines(QueueFile, rest);
        }
    }

    /// <summary>Ok; Drop when the site refuses it as malformed or too big (400, 413, 422); Later otherwise (offline, 429, 5xx).</summary>
    static Sent Post(string path, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var r = Catalog.Http.PostAsync(Base + path, content, cts.Token).GetAwaiter().GetResult();
        var code = (int)r.StatusCode;
        if (r.IsSuccessStatusCode) return Sent.Ok;
        var drop = code is 400 or 413 or 422;
        RLog.Msg($"[Launcher] telemetry {path}: {code} ({(drop ? "refused, dropped" : "kept for later")})");
        return drop ? Sent.Drop : Sent.Later;
    }

    /// <summary>Turned off: what was waiting is deleted, nothing more is written.</summary>
    public static void DropAll()
    {
        lock (gate)
        {
            try { if (File.Exists(QueueFile)) File.Delete(QueueFile); } catch { }
            try { if (Directory.Exists(ReportsDir)) Directory.Delete(ReportsDir, true); } catch { }
        }
        counts.Clear();
        LastCode = "";
    }
}
