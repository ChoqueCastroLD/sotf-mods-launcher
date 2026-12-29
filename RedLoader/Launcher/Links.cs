using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace RedLoader.Launcher;

/// <summary>
/// sotfmm:// links, the "Install with launcher" buttons of sotf-mods.com: sotfmm://mod/{user}/{slug},
/// sotfmm://build/{user}/{slug} and sotfmm://modpack/{user}/{slug}. Windows runs the link helper, which leaves the link
/// in _Redloader/cache/open-link.txt (and starts the game if it is not running). The menu opens that mod, build or
/// modpack on the MODS page with its INSTALL button: nothing is installed without the player pressing it.
/// </summary>
public static partial class LauncherWindow
{
    static string LinkFile => Path.Combine(Catalog.CacheDir, "open-link.txt");
    static FileSystemWatcher linkWatcher;
    static string pendingLink;
    static string infoStatus; // a status line that is news, not an error (drawn grey)

    /// <summary>Once per start, off the window thread: the helper is compiled if needed and sotfmm:// points at it.</summary>
    static void SetUpLinks()
    {
        if (linkWatcher == null)
        {
            try
            {
                Directory.CreateDirectory(Catalog.CacheDir);
                linkWatcher = new FileSystemWatcher(Catalog.CacheDir, "open-link.txt") { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
                FileSystemEventHandler seen = (_, _) => Post(CheckLink);
                linkWatcher.Created += seen;
                linkWatcher.Changed += seen;
                linkWatcher.Renamed += (_, _) => Post(CheckLink);
                linkWatcher.EnableRaisingEvents = true;
            }
            catch (Exception e) { RLog.Warning("[Launcher] links: " + e.Message); }
            // (a test copy of the game, started quiet or with SOTFML_NO_LINKS=1, leaves sotfmm:// to the player's own game:
            // it took the links over until that game's next start)
            if (!Quiet && Environment.GetEnvironmentVariable("SOTFML_NO_LINKS") != "1")
                new Thread(RegisterLinks) { IsBackground = true, Name = "sotfmm links" }.Start();
        }
        CheckLink();
    }

    static void RegisterLinks()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return;
            var exe = Speculative.LinkHelperExe();
            if (exe == null) return;
            var command = $"\"{exe}\" \"%1\"";
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\sotfmm");
            using var open = key.CreateSubKey(@"shell\open\command");
            if (open.GetValue("") as string == command) return;
            key.SetValue("", "URL:SotF Mods Launcher");
            key.SetValue("URL Protocol", "");
            open.SetValue("", command);
            RLog.Msg("[Launcher] sotfmm:// links open in the launcher now");
        }
        catch (Exception e) { RLog.Warning("[Launcher] sotfmm:// links: " + e.Message); }
    }

    /// <summary>Runs on the window thread without waiting for it (nothing happens while the menu is not up).</summary>
    static void Post(Action a)
    {
        if (hwnd == IntPtr.Zero) return;
        uiQueue.Enqueue(a);
        PostMessage(hwnd, WM_APP, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>A link left by the helper: taken (only while the menu is up; while playing it waits for the menu).</summary>
    static void CheckLink()
    {
        try
        {
            if (hwnd == IntPtr.Zero || !File.Exists(LinkFile)) return;
            var url = File.ReadAllText(LinkFile).Trim();
            File.Delete(LinkFile);
            if (url == "") return;
            RLog.Msg("[Launcher] link: " + url);
            pendingLink = url;
            Telemetry.Count("link_opened");
            TryLink();
        }
        catch (IOException) { /* the helper is still writing it: the watcher fires again */ }
        catch (Exception e) { RLog.Warning("[Launcher] link: " + e.Message); }
    }

    static readonly Regex ServerRx = new(@"^sotfmm://servers?/([0-9A-Za-z-]{8,64})/?(?:[?#].*)?$", RegexOptions.IgnoreCase);
    static readonly Regex LinkRx = new(@"^sotfmm://(mod|build|modpack)s?/([^/?#]+)/([^/?#]+)", RegexOptions.IgnoreCase);

    /// <summary>Opens the pending link once the catalog is there (called again when it arrives).</summary>
    static void TryLink()
    {
        if (pendingLink == null || hwnd == IntPtr.Zero || screen == Screen.Loading) return;
        string url;
        try { url = Uri.UnescapeDataString(pendingLink); } catch { url = pendingLink; }
        if (ServerRx.Match(url) is { Success: true } sm) { pendingLink = null; OpenServer(sm.Groups[1].Value); return; }
        var m = LinkRx.Match(url);
        if (!m.Success) { pendingLink = null; Catalog.Tell("That link is not one the launcher knows.", true); return; }
        string kind = m.Groups[1].Value.ToLowerInvariant(), user = m.Groups[2].Value, slug = m.Groups[3].Value;
        bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        if (kind == "modpack")
        {
            if (Catalog.Packs.Count == 0) return; // Catalog.Changed tries again
            pendingLink = null;
            var p = Catalog.Packs.FirstOrDefault(x => Same(x.User, user) && Same(x.Slug, slug));
            if (p == null) { Catalog.Tell($"The modpack {slug} is not on sotf-mods.com.", true); return; }
            Go(Screen.Mods);
            SetModsTab(4);
            selKey = "p:" + p.User + "/" + p.Slug;
            Catalog.Tell($"{p.Name}: press INSTALL MODPACK to get it as a new profile.", false);
        }
        else
        {
            if (Catalog.Mods.Count == 0) return;
            pendingLink = null;
            var e = Catalog.Mods.FirstOrDefault(x => Same(x.User, user) && Same(x.Slug, slug) && x.IsBuild == (kind == "build"))
                    ?? Catalog.Mods.FirstOrDefault(x => Same(x.User, user) && Same(x.Slug, slug));
            if (e == null) { Catalog.Tell($"The {kind} {slug} is not on sotf-mods.com.", true); return; }
            Go(Screen.Mods);
            SetModsTab(e.IsBuild ? 3 : 1);
            if (e.Nsfw) showNsfw = true;
            search = e.Name.Length > 40 ? e.Name[..40] : e.Name;
            selKey = "c:" + Catalog.Key(e);
            Catalog.Tell($"{e.Name}: press INSTALL to get it.", false);
        }
        if (!Quiet) SetForegroundWindow(hwnd);
        Redraw();
    }

    /// <summary>sotfmm://server/{id}: the server of sotf-mods.com's directory, selected on the servers page with its JOIN
    /// button (joining stays the player's choice: it may get mods and restart the game).</summary>
    static void OpenServer(string id)
    {
        Go(Screen.Servers);
        status = infoStatus = "Looking for the server...";
        Redraw();
        System.Threading.Tasks.Task.Run(() =>
        {
            ServerMods.Server sv = null; string error = null;
            try { sv = Featured.One(id); } catch (Exception e) { error = e.Message; }
            Post(() =>
            {
                if (sv == null)
                {
                    status = error == null ? "That server is not online right now." : "Could not reach sotf-mods.com: " + error;
                    if (error != null) Telemetry.Failed("link", error);
                    Redraw();
                    return;
                }
                Featured.Linked = sv;
                if (!Featured.List.Any(x => string.Equals(x.ApiId, sv.ApiId, StringComparison.OrdinalIgnoreCase)))
                    Featured.List = new System.Collections.Generic.List<ServerMods.Server>(Featured.List.Prepend(sv));
                if (screen != Screen.Servers) Go(Screen.Servers);
                srvSource = 1; srvQuery = ""; srvLang = ""; srvMode = 0; srvBy = 0; srvFriends = srvNotFull = false; scroll = 0;
                srvSel = sv.Key;
                status = infoStatus = Trim(sv.Name, 40) + ": press JOIN to play on it" + (sv.Mods.Count > 0 ? " (it gets the mods it needs first)." : ".");
                if (!Quiet) SetForegroundWindow(hwnd);
                Redraw();
            });
        });
    }
}
