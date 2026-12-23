using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime;

namespace RedLoader.Launcher;

/// <summary>
/// Servers with their mods. A host running the launcher puts its mods and their versions in its Steam lobby's data
/// ("sotfml.mods" = "id@version;id@version"); the SERVERS page lists the public lobbies and the friends' ones with
/// that list, and JOIN first gets the mods the server needs (the versions it uses, into a profile of its own).
/// Steam is reached through the game's Steamworks.NET (reflection: the loader builds without game assemblies), on
/// the game's main thread.
/// </summary>
internal static class ServerMods
{
    public const string Key = "sotfml.mods", VersionKey = "sotfml";
    const uint AppId = 1326470;

    public class Server
    {
        public ulong Lobby;
        public string Name = "", Mode = "", Owner = "";
        public bool Offline; // a favourite not listed now
        public HashSet<string> NoVersion; // featured: mods whose exact version sotf-mods.com cannot give
        public int Members, Limit;
        public bool Friend;
        // a dedicated server (Lobby 0): where it is and what the game needs to connect
        public bool Dedicated, Locked, VersionOk = true, HasSave;
        public string Ip = "", Guid = "";
        public int Port, Hash = -1, Ping;
        public ulong ServerId;
        /// <summary>Its id in the menu: the lobby, or the address of a dedicated server.</summary>
        public string Key => Dedicated ? Ip + ":" + Port : Lobby.ToString();
        /// <summary>The host's mods (id → version), or null when the host does not run the launcher.</summary>
        public Dictionary<string, string> Mods;
        /// <summary>Mods the host marked optional (not needed to join; part of its modpack).</summary>
        public HashSet<string> OptionalMods;
        // a FEATURED server: it runs the SotF Mods Launcher Server mod and is listed on sotf-mods.com
        public bool Featured, Promoted, Verified, LangGuessed;
        public string ApiId = "", Title = "", Motd = "", Description = "", Image = "", Thumb = "", Icon = "", Discord = "", Website = "";
        public List<string> Languages = new(), Tags = new(), PlayerNames = new();
        public int QueryPort;
        public uint IpNum;
    }

    /// <summary>The last lists (any thread): Steam lobbies (players hosting) and dedicated servers.</summary>
    public static volatile List<Server> List = new();
    public static volatile List<Server> DedicatedList = new();
    public static volatile string DedicatedState = "idle";
    /// <summary>idle | waiting (the game has not reached Steam yet) | refreshing | ready | failed</summary>
    public static volatile string State = "idle";
    public static DateTime RefreshedAt;
    public static Action Changed = () => { };

    // ---------------------------------------------------------------- the host

    static bool patched;

    /// <summary>Hooks the game's lobby handling (once the game assemblies are in).</summary>
    public static void Attach()
    {
        if (patched) return;
        patched = true;
        try
        {
            var mgr = GameBridge.Find("Sons.Multiplayer.CoopLobbyManager");
            if (mgr == null) { RLog.Warning("[Launcher] servers: the game's lobby manager was not found"); return; }
            var h = new HarmonyLib.Harmony("sotfml.servers");
            void Post(string method, string handler)
            {
                var m = AccessTools.Method(mgr, method);
                if (m == null) { RLog.Warning("[Launcher] servers: no " + method); return; }
                h.Patch(m, postfix: new HarmonyMethod(typeof(ServerMods).GetMethod(handler, BindingFlags.Static | BindingFlags.NonPublic)));
            }
            // the host's lobby: when it is made and when its game starts (Steam ignores lobby data from anyone but the owner)
            Post("SetActiveServerInstance", nameof(Hosting));
            Post("LobbyGameCreated", nameof(Hosting));
            Post("LobbyMatchList", nameof(Listed));
            Post("LobbyDataUpdate", nameof(DataArrived));
            Post("LobbyEnter", nameof(Entered));
            // the game's server list could not join a lobby (full, gone, another version): the reason, for the menu
            var fail = GameBridge.Find("Sons.Gui.Multiplayer.CoopLobbyBrowser")?.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
                .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                .Where(m => m.Name.StartsWith("_JoinLobby_b__") && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(string)).ToList();
            foreach (var m in fail ?? new())
                h.Patch(m, postfix: new HarmonyMethod(typeof(ServerMods).GetMethod(nameof(JoinRefused), BindingFlags.Static | BindingFlags.NonPublic)));
            if (fail == null || fail.Count == 0) RLog.Warning("[Launcher] servers: the join failure of the game's list was not found");
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] servers: " + (e.InnerException ?? e).Message);
        }
    }

    /// <summary>"id@version;..." of the mods on in this game (libraries come along with what needs them).</summary>
    public static string Payload() => string.Join(";", Catalog.Installed.Values
        .Where(l => l.On && !l.Lib && !string.IsNullOrEmpty(l.Id))
        .OrderBy(l => l.Id, StringComparer.OrdinalIgnoreCase)
        .Select(l => l.Id.Replace(";", "").Replace("@", "") + "@" + (l.Version ?? "").Replace(";", "")));

    public static Dictionary<string, string> Parse(string s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in s.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var at = part.LastIndexOf('@');
            if (at > 0) d[part.Substring(0, at)] = part.Substring(at + 1);
            else d[part] = "";
        }
        return d;
    }

    // postfix: this game became a lobby's host
    static void Hosting()
    {
        try
        {
            var mgr = GameBridge.Find("Sons.Multiplayer.CoopLobbyManager");
            var id = mgr.GetMethod("ActiveLobbyId", Type.EmptyTypes)!.Invoke(null, null);
            if (SteamIdOf(id) == 0) return;
            var owner = SteamIdOf(mgr.GetMethod("ActiveOwnerSteamId", Type.EmptyTypes)?.Invoke(null, null));
            var me = SteamIdOf(Steam("SteamUser").GetMethod("GetSteamID")!.Invoke(null, null));
            if (owner != 0 && owner != me) return; // a guest in someone else's lobby
            var payload = Payload();
            var ok = Mm("SetLobbyData", id, Key, payload) is true;
            Mm("SetLobbyData", id, VersionKey, SelfUpdate.Version);
            RLog.Msg($"[Launcher] hosting: {payload.Split(';', StringSplitOptions.RemoveEmptyEntries).Length} mods {(ok ? "in" : "could not be put in")} the lobby's data");
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] servers: could not publish the mods: " + (e.InnerException ?? e).Message);
        }
    }

    // names come with the game's rich text (<color=red>...): shown as plain text
    static string Clean(string name) => System.Text.RegularExpressions.Regex.Replace(name ?? "", "<[^<>]{1,40}>", "").Trim();

    static void Entered() => GameBridge.JoinEntered();

    static void JoinRefused(string __0) => GameBridge.JoinFailed(string.IsNullOrWhiteSpace(__0) ? "The game could not join it" : __0);

    // ---------------------------------------------------------------- the list

    static volatile bool refreshing;
    static readonly ConcurrentDictionary<ulong, bool> friendLobbies = new();
    static readonly ConcurrentDictionary<ulong, List<string>> friendNames = new();

    /// <summary>Asks Steam for the lobbies (any thread).</summary>
    /// <summary>The game runs without Steam (offline, or Steam not running): Steam's lists cannot be asked.</summary>
    static bool NoSteam(Exception e) => (e.InnerException ?? e).ToString().Contains("Steamworks is not initialized");

    public static void Refresh()
    {
        if (!GameBridge.ReachedTitle) { State = "waiting"; Changed(); return; }
        State = "refreshing";
        Changed();
        GameBridge.OnMain(() =>
        {
            try
            {
                var mm = Steam("SteamMatchmaking");
                var dist = GameBridge.Find("Steamworks.ELobbyDistanceFilter");
                mm.GetMethod("AddRequestLobbyListDistanceFilter")!.Invoke(null, new[] { Enum.ToObject(dist, 3) }); // worldwide
                mm.GetMethod("AddRequestLobbyListResultCountFilter")!.Invoke(null, new object[] { 200 });
                refreshing = true;
                var call = mm.GetMethod("RequestLobbyList")!.Invoke(null, null);
                PollList(call, Environment.TickCount64 + 8000);
                FriendsLobbies();
                Read(false);
            }
            catch (Exception e)
            {
                refreshing = false;
                State = "failed";
                if (NoSteam(e)) RLog.Msg("[Launcher] servers: Steam is not connected to the game");
                else RLog.Error("[Launcher] servers: " + (e.InnerException ?? e));
                Changed();
            }
        });
        // Steam answers within a second or two; a list that never comes is not waited for
        // the list is read from Steam then whether or not the game's callback fired
        System.Threading.Tasks.Task.Delay(8000).ContinueWith(_ => GameBridge.OnMain(() =>
        {
            if (!refreshing) return;
            refreshing = false;
            RLog.Msg("[Launcher] servers: Steam's lobby list callback did not come, reading the list anyway");
            try { Read(true); }
            catch (Exception e) { RLog.Warning("[Launcher] servers: " + (e.InnerException ?? e).Message); State = "ready"; Changed(); }
        }));
    }

    // postfix: Steam's answer to a lobby list request (the game's or this one)
    // the game's own callback only fires while its server list is open: the call is watched here instead
    static void PollList(object call, long until)
    {
        System.Threading.Tasks.Task.Delay(250).ContinueWith(_ => GameBridge.OnMain(() =>
        {
            if (!refreshing) return;
            bool done;
            try
            {
                var m = Steam("SteamUtils").GetMethod("IsAPICallCompleted")!;
                var args = new[] { call, (object)false };
                done = m.Invoke(null, args) is true;
            }
            catch { return; } // the 8 s read is still there
            if (done) Listed();
            else if (Environment.TickCount64 < until) PollList(call, until);
        }));
    }

    static void Listed()
    {
        if (!refreshing) return;
        refreshing = false;
        try { Read(true); }
        catch (Exception e) { RLog.Error("[Launcher] servers: " + (e.InnerException ?? e).Message); }
    }

    // postfix: a lobby's data came (a friend's lobby asked for below)
    static void DataArrived()
    {
        if (friendLobbies.IsEmpty || State is not ("ready" or "refreshing") || !LauncherWindow.Active) return;
        try { Read(State == "ready"); }
        catch { }
    }

    // the friends' lobbies (friends-only lobbies are not in the public list)
    static void FriendsLobbies()
    {
        friendLobbies.Clear();
        friendNames.Clear();
        var sf = Steam("SteamFriends");
        var flags = Enum.ToObject(GameBridge.Find("Steamworks.EFriendFlags"), 4); // immediate
        var count = (int)sf.GetMethod("GetFriendCount")!.Invoke(null, new[] { flags });
        var byIndex = sf.GetMethod("GetFriendByIndex");
        var played = sf.GetMethod("GetFriendGamePlayed");
        var request = Steam("SteamMatchmaking").GetMethod("RequestLobbyData");
        for (int i = 0; i < Math.Min(count, 500); i++)
        {
            var friend = byIndex!.Invoke(null, new[] { i, flags });
            var args = new[] { friend, null };
            if (!(bool)played!.Invoke(null, args) || args[1] == null) continue;
            var info = args[1];
            var game = info.GetType().GetField("m_gameID")!.GetValue(info);
            var gameId = (ulong)game!.GetType().GetField("m_GameID")!.GetValue(game)!;
            if ((gameId & 0xFFFFFF) != AppId) continue;
            var lobby = info.GetType().GetField("m_steamIDLobby")!.GetValue(info);
            var lid = SteamIdOf(lobby);
            if (lid == 0) continue;
            friendLobbies[lid] = true;
            try { var nm = sf.GetMethod("GetFriendPersonaName")!.Invoke(null, new[] { friend }) as string; if (!string.IsNullOrEmpty(nm)) friendNames.AddOrUpdate(lid, new List<string> { nm }, (_, l) => { lock (l) if (!l.Contains(nm)) l.Add(nm); return l; }); } catch { }
            request!.Invoke(null, new[] { lobby });
        }
    }

    // main thread: the lobbies Steam has now, with their data
    static void Read(bool done)
    {
        var mm = Steam("SteamMatchmaking");
        var lobbyT = GameBridge.Find("Sons.Multiplayer.CoopLobby");
        string K(string prop) => lobbyT?.GetProperty(prop, BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as string;
        string nameKey = K("LobbyPchKeyName") ?? "name", modeKey = K("LobbyPchKeyGameMode") ?? "", goneKey = K("LobbyPchKeyDestroyed") ?? "";
        var get = mm.GetMethod("GetLobbyData");
        var byIndex = mm.GetMethod("GetLobbyByIndex");
        var members = mm.GetMethod("GetNumLobbyMembers");
        var limit = mm.GetMethod("GetLobbyMemberLimit");
        string Data(object id, string k) => k == "" ? "" : get!.Invoke(null, new[] { id, k }) as string ?? "";

        var ids = new List<(object id, bool friend)>();
        var seen = new HashSet<ulong>();
        foreach (var f in friendLobbies.Keys) { ids.Add((SteamId(f), true)); seen.Add(f); }
        if (done)
            for (int i = 0; i < 200; i++)
            {
                var id = byIndex!.Invoke(null, new object[] { i });
                var n = SteamIdOf(id);
                if (n == 0) break;
                if (seen.Add(n)) ids.Add((id, false));
            }
        else if (List.Count > 0)
            foreach (var s in List.Where(s => !s.Friend && seen.Add(s.Lobby))) ids.Add((SteamId(s.Lobby), false));

        var list = new List<Server>();
        foreach (var (id, friend) in ids)
        {
            var name = Data(id, nameKey);
            if (name == "" && !friend) continue;
            var gone = Data(id, goneKey);
            if (gone is "1" or "true" or "True") continue;
            list.Add(new Server
            {
                Lobby = SteamIdOf(id), Name = Clean(name), Mode = Data(id, modeKey), Friend = friend,
                Members = (int)members!.Invoke(null, new[] { id }), Limit = (int)limit!.Invoke(null, new[] { id }),
                Mods = Parse(Data(id, Key)),
                PlayerNames = friendNames.TryGetValue(SteamIdOf(id), out var fn) ? fn : new List<string>(),
            });
        }
        // tests only: a lobby that does not exist, to see a failed join come back to the launcher
        if (LauncherWindow.Quiet && System.IO.File.Exists(System.IO.Path.Combine(Catalog.CacheDir, "fake-lobby"))) list.Add(new Server { Lobby = 109775240000000001, Name = "(test) no such lobby", Mode = "Normal", Members = 1, Limit = 8, Friend = true });
        List = list.OrderByDescending(s => s.Friend).ThenByDescending(s => s.Mods != null).ThenByDescending(s => s.Members).ThenBy(s => s.Name).ToList();
        if (done) { State = "ready"; RefreshedAt = DateTime.Now; RLog.Msg($"[Launcher] servers: {ids.Count} lobbies from Steam, {list.Count} shown ({friendLobbies.Count} friends')"); }
        Changed();
    }

    // ---------------------------------------------------------------- dedicated servers

    static object listResponse;          // kept alive: Steam calls into it
    static object listRequest;            // HServerListRequest of the running query
    static readonly List<Server> found = new();
    static long lastShown;

    /// <summary>Asks Steam's server browser for the game's dedicated servers (any thread).</summary>
    public static void RefreshDedicated()
    {
        if (!GameBridge.ReachedTitle) { DedicatedState = "waiting"; Changed(); return; }
        DedicatedState = "refreshing";
        Changed();
        GameBridge.OnMain(() =>
        {
            try
            {
                var sms = Steam("SteamMatchmakingServers");
                if (listRequest != null) { try { sms.GetMethod("ReleaseRequest")!.Invoke(null, new[] { listRequest }); } catch { } listRequest = null; }
                lock (found) found.Clear();
                if (listResponse == null)
                {
                    var rt = Steam("ISteamMatchmakingServerListResponse");
                    var ctor = rt.GetConstructors().First(c => c.GetParameters().Length == 3);
                    var ps = ctor.GetParameters();
                    listResponse = ctor.Invoke(new[]
                    {
                        Il2CppDelegate(ps[0].ParameterType, a => Responded(a[0], (int)a[1])),
                        Il2CppDelegate(ps[1].ParameterType, _ => { }),
                        Il2CppDelegate(ps[2].ParameterType, _ => Completed()),
                    });
                }
                var req = sms.GetMethods().First(m => m.Name == "RequestInternetServerList");
                var rp = req.GetParameters();
                var app = Activator.CreateInstance(rp[0].ParameterType, AppId);
                var none = Activator.CreateInstance(rp[1].ParameterType, 0L);
                listRequest = req.Invoke(null, new[] { app, none, (object)0u, listResponse });
            }
            catch (Exception e)
            {
                DedicatedState = "failed";
                if (NoSteam(e)) RLog.Msg("[Launcher] dedicated servers: Steam is not connected to the game");
                else RLog.Error("[Launcher] dedicated servers: " + (e.InnerException ?? e));
                Changed();
            }
        });
        System.Threading.Tasks.Task.Delay(20000).ContinueWith(_ => { if (DedicatedState == "refreshing") Completed(); });
    }

    static void Responded(object request, int i)
    {
        try
        {
            var item = Steam("SteamMatchmakingServers").GetMethod("GetServerDetails")!.Invoke(null, new[] { request, i });
            var sv = FromItem(item, i);
            if (sv == null) return;
            lock (found) found.Add(sv);
            if (Environment.TickCount64 - lastShown > 400) Publish();
        }
        catch (Exception e) { RLog.Warning("[Launcher] dedicated server " + i + ": " + (e.InnerException ?? e).Message); }
    }

    static void Completed()
    {
        Publish();
        DedicatedState = "ready";
        Changed();
    }

    static void Publish()
    {
        lastShown = Environment.TickCount64;
        lock (found)
            DedicatedList = found.GroupBy(x => x.Ip + ":" + x.Port).Select(g => g.First())
                .OrderByDescending(x => x.VersionOk).ThenByDescending(x => x.HasSave).ThenByDescending(x => x.Members).ThenBy(x => x.Ping).ToList();
        Changed();
    }

    // a gameserveritem_t read the way the game's own list reads it (DedicatedServerInfo: name, mode, version, password)
    static Server FromItem(object item, int index)
    {
        var infoT = GameBridge.Find("Sons.Multiplayer.Dedicated.DedicatedServerInfo");
        if (item == null || infoT == null) return null;
        var info = Activator.CreateInstance(infoT, item, index);
        object P(string n) => infoT.GetProperty(n)?.GetValue(info);
        if (P("IsValid") is false) return null;
        return new Server
        {
            Dedicated = true,
            Name = Clean(P("CleanName") as string ?? P("Name") as string ?? ""),
            Mode = P("GameMode") as string ?? "",
            Members = P("CurrentMembers") is int m ? m : 0,
            Limit = P("MemberLimit") is int l ? l : 0,
            Ip = P("Ip") as string ?? "",
            Port = P("Port") is ushort port ? port : 0,
            ServerId = SteamIdOf(P("ServerId")),
            Guid = P("Guid") as string ?? "",
            VersionOk = P("VersionMatch") is not false,
            Locked = P("IsPasswordProtected") is true,
            Hash = P("WeakPasswordHash") is int h ? h : -1,
            Ping = P("Ping") is int ping ? ping : 0,
            HasSave = P("HasSave") is true,
            QueryPort = Net(P("NetAddr"), "GetQueryPort") is ushort q ? q : 0,
            IpNum = Net(P("NetAddr"), "GetIP") is uint ip ? ip : 0,
        };
        static object Net(object adr, string m) { try { return adr?.GetType().GetMethod(m, Type.EmptyTypes)?.Invoke(adr, null); } catch { return null; } }
    }

    /// <summary>DIRECT: one server by its address ("ip:port"); then() gets it, or null, on the game's thread.</summary>
    public static void Direct(string address, Action<Server> then)
    {
        GameBridge.OnMain(() =>
        {
            bool done = false;
            void Once(Server sv) { if (done) return; done = true; then(sv); }
            try
            {
                var rt = GameBridge.Find("DedicatedServerByIpPortRequest") ?? GameBridge.Find("Sons.Multiplayer.DedicatedServerByIpPortRequest");
                var run = rt?.GetMethods(BindingFlags.Public | BindingFlags.Static).FirstOrDefault(m => m.Name == "RunAsync" && m.GetParameters().Length == 3);
                if (run == null) { RLog.Warning("[Launcher] direct: the game's request was not found"); Once(null); return; }
                var ps = run.GetParameters();
                run.Invoke(null, new[]
                {
                    address.Trim(),
                    Il2CppDelegate(ps[1].ParameterType, a => { Server sv = null; try { sv = FromItem(a[0], -1); } catch { } Once(sv); }),
                    Il2CppDelegate(ps[2].ParameterType, _ => Once(null)),
                });
                System.Threading.Tasks.Task.Delay(12000).ContinueWith(_ => GameBridge.OnMain(() => Once(null)));
            }
            catch (Exception e)
            {
                RLog.Warning("[Launcher] direct: " + (e.InnerException ?? e).Message);
                Once(null);
            }
        });
    }

    // an Il2Cpp delegate of the given type that calls back with its arguments
    internal static object Il2CppDelegatePublic(Type t, Action<object[]> body) => Il2CppDelegate(t, body);

    static object Il2CppDelegate(Type il2cppType, Action<object[]> body)
    {
        var invoke = il2cppType.GetMethod("Invoke")!;
        var ps = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
        var args = Expression.NewArrayInit(typeof(object), ps.Select(p => (Expression)Expression.Convert(p, typeof(object))));
        var managed = Expression.Lambda(Expression.GetActionType(ps.Select(p => p.Type).ToArray()), Expression.Invoke(Expression.Constant(body), args), ps).Compile();
        keep.Add(managed);
        var convert = typeof(DelegateSupport).GetMethods().First(m => m.Name == "ConvertDelegate" && m.IsGenericMethodDefinition).MakeGenericMethod(il2cppType);
        return convert.Invoke(null, new object[] { managed });
    }

    static readonly List<Delegate> keep = new();

    // ---------------------------------------------------------------- what joining needs

    public class Plan
    {
        /// <summary>To install: the entry and the version the server has ("" = latest).</summary>
        public List<(Catalog.Entry e, string version)> Get = new();
        /// <summary>The server's mods that every player needs and that this PC has in the right version.</summary>
        public List<string> Ready = new();
        /// <summary>The server's version of these cannot be downloaded: the latest is got instead ("Name version").</summary>
        public List<string> NoVersion = new();
        /// <summary>Mods every player needs that this PC has on and the server does not: off for this server.</summary>
        public List<string> Off = new();
        /// <summary>The server's mods that are not on sotf-mods.com (cannot be got).</summary>
        public List<string> Unknown = new();
        /// <summary>The server's mods that only matter on its side or on each player's own (not needed to join).</summary>
        public List<string> Optional = new();
        /// <summary>The mods on in the server's profile (ids).</summary>
        public List<string> On = new();
        public bool NoChange => Get.Count == 0 && Off.Count == 0;
    }

    static bool SameVersion(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return true;
        string N(string v) => v.Trim().TrimStart('v', 'V');
        if (Version.TryParse(N(a), out var x) && Version.TryParse(N(b), out var y)) return x.Equals(y);
        return N(a).Equals(N(b), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What joining this server takes, given the mods installed and on now. Null when the server has no list.</summary>
    public static Plan PlanFor(Server s, bool all = false)
    {
        if (s.Mods == null) return null;
        var p = new Plan();
        var installed = Catalog.Installed;
        var onNow = installed.Values.Where(l => l.On).Select(l => l.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var on = new HashSet<string>(onNow, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, listed) in s.Mods)
        {
            var version = listed;
            var e = Catalog.ById(id);
            if (e == null)
            {
                // not on sotf-mods.com: fine if this PC has it
                if (installed.TryGetValue(id, out var have) && SameVersion(have.Version, version)) { p.Ready.Add(id); on.Add(id); }
                else p.Unknown.Add(id);
                continue;
            }
            // only the host runs it (an anti-cheat, the server listing): never got by a player, not even with the modpack
            if (e.HostOnly) { p.Optional.Add(e.Name); continue; }
            // not needed to join (only this player's side, or the host made it optional); a modpack install gets them all
            if (!all && (!e.AllPlayers || s.OptionalMods?.Contains(id) == true)) { p.Optional.Add(e.Name); continue; }
            var version0 = version;
            if (s.NoVersion?.Contains(id) == true)
            {
                if (!(installed.TryGetValue(id, out var h) && SameVersion(h.Version, version))) p.NoVersion.Add(e.Name + " " + version);
                version = "";
            }
            var want = new List<Catalog.Entry>(Catalog.DepsOf(e)) { e };
            foreach (var x in want)
            {
                var v = x == e ? version : "";
                installed.TryGetValue(x.Id, out var l);
                var right = l != null && (x != e || v == "" ? x != e || SameVersion(l.Version, version0) || SameVersion(l.Version, x.Latest) : SameVersion(l.Version, v));
                if (!right && !p.Get.Any(g => g.e.Id.Equals(x.Id, StringComparison.OrdinalIgnoreCase)))
                    p.Get.Add((x, x == e && !SameVersion(v, x.Latest) ? v : ""));
                else if (right && x == e) p.Ready.Add(e.Name);
                on.Add(x.Id);
            }
        }
        // this PC's own mods that every player needs, which the server does not have, stay off for it
        foreach (var id in onNow)
        {
            var e = Catalog.ById(id);
            if (e == null || !e.AllPlayers || s.Mods.ContainsKey(id)) continue;
            if (Catalog.Installed.Values.Any(l => l.On && s.Mods.ContainsKey(l.Id) && (Catalog.ById(l.Id)?.Deps.Contains(id, StringComparer.OrdinalIgnoreCase) ?? false))) continue;
            on.Remove(id);
            p.Off.Add(e.Name);
        }
        p.On = on.ToList();
        return p;
    }

    // ---------------------------------------------------------------- Steamworks through reflection

    static Type Steam(string name) => GameBridge.Find("Steamworks." + name) ?? throw new Exception("Steamworks." + name + " not found");

    internal static object Mm(string method, params object[] args) => Steam("SteamMatchmaking").GetMethod(method)!.Invoke(null, args);

    internal static object SteamId(ulong id) => Activator.CreateInstance(GameBridge.Find("Steamworks.CSteamID")!, id);

    static ulong SteamIdOf(object id) => id == null ? 0 : (ulong)id.GetType().GetField("m_SteamID")!.GetValue(id)!;
}
