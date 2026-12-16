using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace RedLoader.Launcher;

/// <summary>
/// FEATURED servers: the ones that run the SotF Mods Launcher Server mod, listed on sotf-mods.com with a picture, a
/// title and MOTD in rich text, a description, languages, players and their modpack (docs/servers-api.md).
/// Also: who is playing on Steam's dedicated servers (for the player search) and a guess of each server's language.
/// </summary>
internal static class Featured
{
    public static volatile List<ServerMods.Server> List = new();
    public static volatile string State = "idle"; // idle | refreshing | ready | none (no directory yet) | failed
    public static Action Changed = () => { };
    /// <summary>A server opened by a sotfmm://server link: kept in the list even when the list's page does not have it.</summary>
    public static volatile ServerMods.Server Linked;

    static string MockFile => Path.Combine(Catalog.CacheDir, "servers-mock.json");

    /// <summary>Reads the directory (any thread).</summary>
    public static void Refresh()
    {
        if (State == "refreshing") return;
        State = "refreshing";
        Changed();
        Task.Run(() =>
        {
            try
            {
                string json;
                // tests only, until the directory is live: a local answer in the API's format
                if (LauncherWindow.Quiet && File.Exists(MockFile)) json = File.ReadAllText(MockFile);
                else
                {
                    var r = Catalog.Http.GetAsync($"{Catalog.Site}/api/v2/servers?limit=200").GetAwaiter().GetResult();
                    if ((int)r.StatusCode == 404) { List = WithLinked(new()); State = "none"; Changed(); return; }
                    r.EnsureSuccessStatusCode();
                    json = r.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                }
                List = WithLinked(Parse(json));
                RLog.Msg($"[Launcher] featured servers: {List.Count}");
                State = "ready";
            }
            catch (Exception e)
            {
                RLog.Warning("[Launcher] featured servers: " + e.Message);
                State = "failed";
            }
            Changed();
        });
    }

    static List<ServerMods.Server> WithLinked(List<ServerMods.Server> list)
    {
        var l = Linked;
        if (l != null && !list.Any(x => string.Equals(x.ApiId, l.ApiId, StringComparison.OrdinalIgnoreCase))) list.Insert(0, l);
        return list;
    }

    /// <summary>One server of the directory by its id (blocking; null when it is not online).</summary>
    public static ServerMods.Server One(string id)
    {
        bool Same(ServerMods.Server x) => string.Equals(x.ApiId, id, StringComparison.OrdinalIgnoreCase);
        if (List.FirstOrDefault(Same) is { } known) return known;
        if (LauncherWindow.Quiet && File.Exists(MockFile)) return Parse(File.ReadAllText(MockFile)).FirstOrDefault(Same);
        var r = Catalog.Http.GetAsync($"{Catalog.Site}/api/v2/servers/{Uri.EscapeDataString(id)}").GetAwaiter().GetResult();
        if ((int)r.StatusCode is 404 or 410 or 400) return null;
        r.EnsureSuccessStatusCode();
        return Parse("{\"data\":[" + r.Content.ReadAsStringAsync().GetAwaiter().GetResult() + "]}").FirstOrDefault();
    }

    static List<ServerMods.Server> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<ServerMods.Server>();
        foreach (var x in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            string S(string n) => x.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            int I(string n) => x.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
            bool B(string n) => x.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            List<string> L(string n) => x.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(e => e.GetString() ?? "").Where(e => e != "").ToList() : new();
            var sv = new ServerMods.Server
            {
                Featured = true,
                ApiId = S("id"),
                Dedicated = S("kind") == "dedicated",
                Name = S("name"),
                Title = S("title"),
                Motd = S("motd"),
                Description = S("description"),
                Languages = L("languages"),
                Tags = L("tags"),
                Mode = S("mode"),
                Members = I("players"),
                Limit = I("maxPlayers"),
                PlayerNames = L("playerNames"),
                Locked = B("password"),
                Ip = S("address"),
                Port = I("gamePort"),
                QueryPort = I("queryPort"),
                Image = S("image"),
                Thumb = S("thumb"),
                Icon = S("icon"),
                Promoted = B("promoted"),
                Verified = B("verified"),
                Discord = S("discord"),
                Website = S("website"),
                Mods = new(StringComparer.OrdinalIgnoreCase),
                OptionalMods = new(StringComparer.OrdinalIgnoreCase),
            };
            if (ulong.TryParse(S("lobbyId"), out var lobby)) sv.Lobby = lobby;
            if (ulong.TryParse(S("steamId"), out var sid)) sv.ServerId = sid;
            if (x.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Array)
                foreach (var m in mods.EnumerateArray())
                {
                    var id = m.TryGetProperty("id", out var v) ? v.GetString() : null;
                    if (string.IsNullOrEmpty(id)) continue;
                    sv.Mods[id] = m.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "";
                    if (m.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.False) sv.OptionalMods.Add(id);
                    if (m.TryGetProperty("versionAvailable", out var va) && va.ValueKind == JsonValueKind.False) (sv.NoVersion ??= new(StringComparer.OrdinalIgnoreCase)).Add(id);
                }
            if (sv.Name == "" && sv.Title == "") continue;
            if (sv.Name == "") sv.Name = LauncherWindowText.Plain(sv.Title);
            list.Add(sv);
        }
        return list.OrderByDescending(s => s.Promoted).ThenByDescending(s => s.Verified).ThenByDescending(s => s.Members).ToList();
    }

    // ---------------------------------------------------------------- who plays on Steam's dedicated servers

    static readonly ConcurrentDictionary<string, (long at, List<string> names)> players = new();
    static readonly ConcurrentDictionary<string, bool> asking = new();
    static object playersResponseType;
    static readonly List<object> keep = new();

    /// <summary>The names Steam last gave for this server (empty while not asked yet).</summary>
    public static List<string> PlayersOf(ServerMods.Server sv) =>
        sv.PlayerNames.Count > 0 ? sv.PlayerNames : players.TryGetValue(sv.Key, out var p) ? p.names : new List<string>();

    public static int Asking => asking.Count;

    /// <summary>Asks Steam who is on these servers (those with players, not asked in the last minute), a few at a time.</summary>
    public static void AskPlayers(IEnumerable<ServerMods.Server> servers)
    {
        var now = Environment.TickCount64;
        var todo = servers.Where(s => s.Dedicated && s.Members > 0 && s.IpNum != 0 && s.QueryPort != 0
                                      && !asking.ContainsKey(s.Key)
                                      && !(players.TryGetValue(s.Key, out var p) && now - p.at < 60000))
                          .Take(24 - asking.Count).ToList();
        foreach (var sv in todo) Ask(sv);
    }

    static void Ask(ServerMods.Server sv)
    {
        asking[sv.Key] = true;
        var key = sv.Key;
        var names = new List<string>();
        GameBridge.OnMain(() =>
        {
            try
            {
                var rt = GameBridge.Find("Steamworks.ISteamMatchmakingPlayersResponse");
                var ctor = rt!.GetConstructors().First(c => c.GetParameters().Length == 3);
                var ps = ctor.GetParameters();
                bool over = false;
                void Done() { if (over) return; over = true; players[key] = (Environment.TickCount64, names); asking.TryRemove(key, out _); Changed(); }
                var response = ctor.Invoke(new[]
                {
                    ServerMods.Il2CppDelegatePublic(ps[0].ParameterType, a => { if (a[0] is string n && n != "") lock (names) names.Add(n); }),
                    ServerMods.Il2CppDelegatePublic(ps[1].ParameterType, _ => Done()),
                    ServerMods.Il2CppDelegatePublic(ps[2].ParameterType, _ => Done()),
                });
                lock (keep) { keep.Add(response); if (keep.Count > 400) keep.RemoveRange(0, 200); }
                var m = GameBridge.Find("Steamworks.SteamMatchmakingServers")!.GetMethod("PlayerDetails")!;
                m.Invoke(null, new[] { (object)sv.IpNum, (ushort)sv.QueryPort, response });
                Task.Delay(6000).ContinueWith(_ => Done());
            }
            catch (Exception e)
            {
                asking.TryRemove(key, out _);
                players[key] = (Environment.TickCount64, names);
                RLog.Warning("[Launcher] players of a server: " + (e.InnerException ?? e).Message);
            }
        });
    }

    // ---------------------------------------------------------------- languages

    public static readonly (string code, string name)[] Languages =
    {
        ("en", "English"), ("es", "Español"), ("pt", "Português"), ("de", "Deutsch"), ("fr", "Français"), ("ru", "Русский"),
        ("pl", "Polski"), ("it", "Italiano"), ("tr", "Türkçe"), ("nl", "Nederlands"), ("uk", "Українська"), ("cs", "Čeština"),
        ("zh", "中文"), ("ja", "日本語"), ("ko", "한국어"), ("th", "ไทย"), ("vi", "Tiếng Việt"), ("ar", "العربية"),
    };

    public static string LanguageName(string code) => Languages.FirstOrDefault(l => l.code == code).name ?? code.ToUpperInvariant();

    static readonly (string code, Regex rx)[] Hints =
    {
        ("de", new Regex(@"\b(deutsch|german|ger|dach|österreich|schweiz)\b|[äöüß]", RegexOptions.IgnoreCase)),
        ("es", new Regex(@"\b(español|espanol|esp|spanish|latam|latino|hispano|méxico|mexico|argentina|chile|colombia|peru|perú)\b|ñ", RegexOptions.IgnoreCase)),
        ("pt", new Regex(@"\b(brasil|brazil|br|ptbr|pt-br|portugu[eê]s|portugal)\b|[ãõ]", RegexOptions.IgnoreCase)),
        ("fr", new Regex(@"\b(fr|français|francais|french|france|québec)\b", RegexOptions.IgnoreCase)),
        ("pl", new Regex(@"\b(pl|polska|polski|polish)\b|[łąęśżź]", RegexOptions.IgnoreCase)),
        ("it", new Regex(@"\b(ita|italia|italiano|italian)\b", RegexOptions.IgnoreCase)),
        ("tr", new Regex(@"\b(tr|türk|turk|türkiye|turkiye)\b|[ğış]", RegexOptions.IgnoreCase)),
        ("nl", new Regex(@"\b(nl|nederland|dutch|vlaams)\b", RegexOptions.IgnoreCase)),
        ("cs", new Regex(@"\b(cz|cze|česk|cesk|czech|sk)\b|[ěřů]", RegexOptions.IgnoreCase)),
        ("vi", new Regex(@"\b(vn|vietnam|việt)\b", RegexOptions.IgnoreCase)),
        ("ru", new Regex(@"\b(ru|rus|russia)\b", RegexOptions.IgnoreCase)),
        ("en", new Regex(@"\b(en|eng|english|us|usa|uk|na|eu|au|aus|oce|welcome|friendly|chill|fun|server)\b", RegexOptions.IgnoreCase)),
    };

    /// <summary>The server's languages: the ones it declares, or a guess from its name (writing system, then words).</summary>
    public static List<string> LanguagesOf(ServerMods.Server sv)
    {
        if (sv.Languages.Count > 0) return sv.Languages;
        sv.LangGuessed = true;
        var n = sv.Name ?? "";
        var found = new List<string>();
        if (Regex.IsMatch(n, @"[Ѐ-ӿ]")) found.Add(Regex.IsMatch(n, "[їієґ]", RegexOptions.IgnoreCase) ? "uk" : "ru");
        if (Regex.IsMatch(n, @"[぀-ヿ]")) found.Add("ja");
        else if (Regex.IsMatch(n, @"[一-鿿]")) found.Add("zh");
        if (Regex.IsMatch(n, @"[가-힯]")) found.Add("ko");
        if (Regex.IsMatch(n, @"[฀-๿]")) found.Add("th");
        if (Regex.IsMatch(n, @"[؀-ۿ]")) found.Add("ar");
        if (found.Count == 0)
            foreach (var (code, rx) in Hints)
                if (rx.IsMatch(n)) { found.Add(code); break; }
        sv.Languages = found;
        return found;
    }
}

/// <summary>Plain text of rich text, for places outside the window class.</summary>
internal static class LauncherWindowText
{
    public static string Plain(string markup) => Regex.Replace(Regex.Replace(markup ?? "", "<[^<>]{1,64}>", ""), "[&§][0-9a-fk-or]", "", RegexOptions.IgnoreCase);
}

/// <summary>The player's favourite servers (cache/favorites.txt: key, name, address per line), kept across sessions.
/// Featured ones by their sotf-mods.com id, dedicated ones by address, players' games by their name (lobby ids change).</summary>
internal static class Favorites
{
    static string File => Path.Combine(Catalog.CacheDir, "favorites.txt");
    static Dictionary<string, (string name, string address)> map;

    public static string KeyOf(ServerMods.Server sv) =>
        sv.Featured && sv.ApiId != "" ? "api:" + sv.ApiId : sv.Dedicated ? "ip:" + sv.Ip + ":" + sv.Port : "p2p:" + sv.Name.Trim().ToLowerInvariant();

    static Dictionary<string, (string name, string address)> Map
    {
        get
        {
            if (map != null) return map;
            map = new();
            try
            {
                if (System.IO.File.Exists(File))
                    foreach (var line in System.IO.File.ReadAllLines(File))
                    {
                        var p = line.Split('\t');
                        if (p.Length >= 1 && p[0] != "") map[p[0]] = (p.Length > 1 ? p[1] : "", p.Length > 2 ? p[2] : "");
                    }
            }
            catch (Exception e) { RLog.Warning("[Launcher] favorites: " + e.Message); }
            return map;
        }
    }

    public static bool Is(ServerMods.Server sv) => Map.ContainsKey(KeyOf(sv));
    public static int Count => Map.Count;

    public static void Toggle(ServerMods.Server sv)
    {
        var k = KeyOf(sv);
        if (!Map.Remove(k)) Map[k] = (sv.Name.Replace('\t', ' '), sv.Dedicated && sv.Ip != "" ? sv.Ip + ":" + sv.Port : "");
        try
        {
            Directory.CreateDirectory(Catalog.CacheDir);
            System.IO.File.WriteAllLines(File, Map.Select(x => x.Key + "\t" + x.Value.name + "\t" + x.Value.address));
        }
        catch (Exception e) { RLog.Warning("[Launcher] favorites: " + e.Message); }
    }

    /// <summary>Favourite dedicated servers not in the lists now: shown as offline, JOIN looks for them by address.</summary>
    public static List<ServerMods.Server> Missing(HashSet<string> online)
    {
        var l = new List<ServerMods.Server>();
        foreach (var (k, v) in Map)
        {
            if (online.Contains(k) || !k.StartsWith("ip:") || v.address == "") continue;
            var i = v.address.LastIndexOf(':');
            if (i <= 0 || !int.TryParse(v.address[(i + 1)..], out var port)) continue;
            l.Add(new ServerMods.Server { Dedicated = true, Name = v.name, Ip = v.address[..i], Port = port, Offline = true });
        }
        return l;
    }
}
