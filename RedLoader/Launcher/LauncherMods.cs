using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RedLoader.Launcher;

/// <summary>
/// The MODS page: what is installed (on / off per profile, updates, remove), and sotf-mods.com as tabs to browse,
/// search and install mods, builds and modpacks, like the mod pages of the Minecraft launchers. Same rows, plates and
/// info pane as the rest of the menu.
/// </summary>
public static partial class LauncherWindow
{
    static readonly string[] ModTabs = { "Installed", "Browse", "Updates", "Builds", "Modpacks" };
    // Latest (the most recent release first) is the default, as on sotf-mods.com
    static readonly string[] Sorts = { "Latest", "Popular", "Trending", "A-Z" };
    const int PageSize = 20;
    static int browsePage;
    static int modsTab, sortBy;
    static string search = "", selKey;
    static bool showNsfw;
    static int gallery;
    static int seenScan = -1;

    static bool Typing => screen == Screen.Mods && modsTab is 1 or 3 && editing == null && !dropOpen;

    // ---------------------------------------------------------------- data for the page (cached until something changes)

    static List<Catalog.Entry> listCache;
    static (int, int, string, bool, object, int) listKey;
    static List<Catalog.Entry> updatesCache;
    static (object, int) updatesKey;

    static List<Catalog.Entry> Updates()
    {
        var key = ((object)Catalog.Mods, Catalog.Scans);
        if (updatesCache == null || updatesKey != key) { updatesCache = Catalog.Updates(); updatesKey = key; }
        return updatesCache;
    }

    static List<Catalog.Entry> Listed()
    {
        var key = (modsTab, sortBy, search, showNsfw, (object)Catalog.Mods, Catalog.Scans);
        if (listCache != null && listKey == key) return listCache;
        IEnumerable<Catalog.Entry> q = Catalog.Mods.Where(m => modsTab == 3 ? m.IsBuild : !m.IsBuild);
        if (!showNsfw) q = q.Where(m => !m.Nsfw);
        var words = search.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0)
            q = q.Where(m => words.All(w => m.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || m.Author.Contains(w, StringComparison.OrdinalIgnoreCase)
                                            || m.Category.Contains(w, StringComparison.OrdinalIgnoreCase) || m.Short.Contains(w, StringComparison.OrdinalIgnoreCase)
                                            || m.Id.Contains(w, StringComparison.OrdinalIgnoreCase)));
        q = sortBy switch
        {
            1 => q.OrderByDescending(m => m.Downloads),
            2 => q.OrderByDescending(m => m.Week).ThenByDescending(m => m.Downloads),
            3 => q.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase),
            _ => q.OrderByDescending(m => m.Released),
        };
        listCache = q.ToList();
        // another sort, search or tab starts on the first page
        if (listKey.Item1 != key.modsTab || listKey.Item2 != key.sortBy || listKey.Item3 != key.search || listKey.Item4 != key.showNsfw) browsePage = 0;
        listKey = key;
        return listCache;
    }

    static void SetModsTab(int t)
    {
        modsTab = t;
        scroll = 0;
        anim["scroll"] = 0;
        selKey = null;
        gallery = 0;
        confirm = null;
    }

    // ---------------------------------------------------------------- page

    static void DrawModsPage(IntPtr g)
    {
        float s = S, left = Left * s, cw = Math.Min(ContentWidth * s, width - left * 2);

        Txt(g, "Mods", left, 38 * s, 44 * s, 0xFFFFFFFF, Face.Bold, 1);
        float tx = left;
        var updates = Updates();
        for (int i = 0; i < ModTabs.Length; i++)
        {
            var index = i;
            var label = ModTabs[i] + (i == 2 && updates.Count > 0 ? " " + updates.Count : "");
            tx += Plate(g, "mt" + i, label, tx, 100 * s, 22, i == modsTab, () => SetModsTab(index)) + 6 * s;
        }
        if (Catalog.State == "loading" && Catalog.Mods.Count == 0)
            Txt(g, "Getting the list from sotf-mods.com" + new string('.', (int)(clock.Elapsed.TotalSeconds * 2.5 % 4)), tx + 14 * s, 110 * s, 15 * s, Argb(0.45f, 1, 1, 1), Face.Roboto, 1);

        // the toolbar under the tabs
        float barY = 160 * s, top = 222 * s, bottom = height - 130 * s;
        switch (modsTab)
        {
            case 0:
                Txt(g, Profiles.IsVanilla(Profiles.Active)
                        ? "Vanilla profile: no mod loads. Pick another profile at the top right to use them."
                        : $"{mods.Count(m => m.On)} of {mods.Count} on  ·  applied when you leave this page  ·  kept per profile",
                    left + 2 * s, barY + 10 * s, 16 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 1);
                Button(g, "openmods", "Open folder", left + cw - PlateWidth("Open folder", 15), barY, 40 * s, 15, 0, () =>
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + Catalog.ModsDir + "\"") { UseShellExecute = true }); }
                    catch (Exception e) { Catalog.Tell("Could not open the Mods folder: " + e.Message, true); }
                });
                break;
            case 1:
            case 3:
                Toolbar(g, left, barY, cw);
                break;
            case 2:
                if (updates.Count > 0)
                {
                    var busy = Catalog.Working;
                    Button(g, "upall", busy ? "Updating" : "Update all", left, barY, 40 * s, 17, busy ? 0 : 2, busy ? null : Catalog.UpdateAll);
                    Txt(g, updates.Count == 1 ? "1 mod has a new version" : $"{updates.Count} mods have a new version", left + PlateWidth("Update all", 17) + 40 * s, barY + 10 * s, 16 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 1);
                }
                else Txt(g, "Everything is up to date.", left + 2 * s, barY + 10 * s, 16 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 1);
                break;
            case 4:
                Txt(g, "A modpack installs as a new profile with its own saved games, settings and mods.", left + 2 * s, barY + 10 * s, 16 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 1);
                break;
        }

        switch (modsTab)
        {
            case 0: InstalledRows(g, top, bottom); break;
            case 1: case 3:
            {
                // pages of 20, the pager under them
                var all = Listed();
                int pages = Math.Max(1, (all.Count + PageSize - 1) / PageSize);
                browsePage = Math.Clamp(browsePage, 0, pages - 1);
                var shown = all.Skip(browsePage * PageSize).Take(PageSize).ToList();
                CatalogRows(g, shown, top, bottom - 52 * s);
                if (pages > 1) Pager(g, left, bottom - 40 * s, cw, pages);
                break;
            }
            case 2: CatalogRows(g, updates, top, bottom); break;
            case 4: PackRows(g, top, bottom); break;
        }
        JobLine(g, left, height - 100 * s);
    }

    static void Pager(IntPtr g, float x, float y, float cw, int pages)
    {
        float s = S;
        void Go(int p) { browsePage = Math.Clamp(p, 0, pages - 1); scroll = 0; anim["scroll"] = 0; selKey = null; gallery = 0; }
        var label = $"PAGE {browsePage + 1} OF {pages}";
        float lw = TextWidth(label, 15 * s, Face.Roboto, 2);
        float px = x + (cw - lw) / 2;
        Txt(g, label, px, y + 11 * s, 15 * s, Argb(0.6f, 1, 1, 1), Face.Roboto, 2);
        if (browsePage > 0)
        {
            Plate(g, "pg:first", "«", px - 30 * s - PlateWidth("‹  PREV", 15) - PlateWidth("«", 15) - 4 * s, y, 15, false, () => Go(0));
            Plate(g, "pg:prev", "‹  PREV", px - 30 * s - PlateWidth("‹  PREV", 15), y, 15, false, () => Go(browsePage - 1));
        }
        if (browsePage < pages - 1)
        {
            Plate(g, "pg:next", "NEXT  ›", px + lw + 30 * s, y, 15, false, () => Go(browsePage + 1));
            Plate(g, "pg:last", "»", px + lw + 30 * s + PlateWidth("NEXT  ›", 15) + 4 * s, y, 15, false, () => Go(pages - 1));
        }
    }

    // search field, sort and the 18+ switch
    static void Toolbar(IntPtr g, float x, float y, float cw)
    {
        float s = S, h = 40 * s, fw = 400 * s;
        var field = AddHit("search", x, y, fw, h, null, nav: false);
        var k = Ease("search", Hot(field) || search != "" ? 1 : 0, 12, 8);
        Rounded(g, Argb(0.06f + 0.04f * k, 1, 1, 1), x, y, fw, h, 3 * s);
        Fill(g, Argb(0.35f + 0.65f * k, 0.9f, 0.14f, 0.1f), x, y + 8 * s, 2 * s, h - 16 * s);
        var what = modsTab == 3 ? "builds" : "mods";
        if (search == "") Txt(g, "Type to search " + what + Caret(), x + 18 * s, y + 11 * s, 16 * s, Argb(0.4f, 1, 1, 1), Face.Roboto, 1);
        else
        {
            Txt(g, FitText(search, 16 * s, Face.Roboto, 1, fw - 70 * s) + Caret(), x + 18 * s, y + 11 * s, 16 * s, 0xFFFFFFFF, Face.Roboto, 1);
            var clear = AddHit("search:x", x + fw - 40 * s, y, 40 * s, h, () => { search = ""; scroll = 0; }, nav: false);
            Txt(g, "×", x + fw - 28 * s, y + 6 * s, 22 * s, Argb(Hot(clear) ? 1 : 0.5f, 1, 1, 1), Face.Roboto, 0);
        }
        // sort plates and 18+ from the right edge of the rows
        float rx = x + cw;
        var nsfwW = PlateWidth("18+", 15);
        rx -= nsfwW;
        Plate(g, "nsfw", "18+", rx, y, 15, showNsfw, () => { showNsfw = !showNsfw; scroll = 0; });
        rx -= 18 * s;
        for (int i = Sorts.Length - 1; i >= 0; i--)
        {
            var index = i;
            rx -= PlateWidth(Sorts[i], 15);
            Plate(g, "sort" + i, Sorts[i], rx, y, 15, sortBy == i, () => { sortBy = index; scroll = 0; });
            rx -= 4 * s;
        }
        var count = Listed().Count;
        var n = count == 1 ? "1 " + what.TrimEnd('s') : $"{count} {what}";
        if (rx - (x + fw) > TextWidth(n, 14 * s, Face.Roboto, 1) + 40 * s)
            Txt(g, n, x + fw + 20 * s, y + 12 * s, 14 * s, Argb(0.4f, 1, 1, 1), Face.Roboto, 1);
    }

    // What the worker is doing, or what it last did; a thin bar under it while downloading.
    static void JobLine(IntPtr g, float x, float y)
    {
        float s = S;
        var doing = Catalog.Doing;
        if (doing != "")
        {
            var p = Catalog.Progress;
            Txt(g, doing + (p >= 0 && p < 1 ? $"  {p * 100:0}%" : "…"), x, y, 15 * s, Argb(0.8f, 1, 1, 1), Face.Roboto, 1);
            float bw = 360 * s, by = y + 28 * s;
            Fill(g, Argb(0.12f, 1, 1, 1), x, by, bw, 2 * s);
            if (p >= 0) Fill(g, Red, x, by, bw * Math.Clamp(p, 0, 1), 2 * s);
            else
            {
                float t = (float)(clock.Elapsed.TotalSeconds % 1.4 / 1.4), seg = bw * 0.25f;
                float sx = Math.Max(x, x - seg + (bw + seg) * t), ex = Math.Min(x + bw, x - seg + (bw + seg) * t + seg);
                if (ex > sx) Fill(g, Red, sx, by, ex - sx, 2 * s);
            }
            animating = true; // keep the bar moving
        }
        else if (Catalog.Message != "")
            Txt(g, Trim(Catalog.Message, 130), x, y, 15 * s, Catalog.MessageFailed ? 0xFFFF7060 : Argb(0.6f, 1, 1, 1), Face.Roboto, 1);
    }

    // ---------------------------------------------------------------- installed

    static void InstalledRows(IntPtr g, float top, float bottom)
    {
        float s = S, left = Left * s, rowH = 64 * s, cw = Math.Min(ContentWidth * s, width - left * 2);
        // the selection comes from the whole list (it may be scrolled out of view); gone → the first row
        Mod current = mods.FirstOrDefault(m => selKey == "m:" + m.Id) ?? mods.FirstOrDefault();
        if (current != null) selKey = "m:" + current.Id;
        var vanilla = Profiles.IsVanilla(Profiles.Active);
        ListView(g, mods, left, top, cw, bottom, rowH, (mod, y, _) =>
        {
            var key = "m:" + mod.Id;
            var hit = AddHit(key, left, y, cw, rowH, () => { selKey = key; confirm = null; gallery = 0; });
            var hot = Hot(hit);
            RowBack(g, key, left, y, cw, rowH, hot || selKey == key);
            float k = anim.GetValueOrDefault(key);
            var e = Catalog.ById(mod.Id);
            float tw = 80 * s, th = 45 * s, tx = left + (14 + 6 * k) * s, ty = y + (rowH - th) / 2;
            Picture(g, "mi:" + mod.Id, e?.Image, tx, ty, tw, th, mod.On ? 1 : 0.5f);
            float nx = tx + tw + 18 * s;
            Txt(g, FitText(mod.Name, 21 * s, Face.Mont, 0.5f, cw - (nx - left) - 260 * s), nx, y + 10 * s, 21 * s, Argb((mod.On ? 0.85f : 0.5f) + 0.15f * k, 1, 1, 1), Face.Mont, 0.5f);
            var author = e?.Author ?? mod.Author;
            var sub = (author != "" ? "by " + author : "") + (mod.Version != "" ? (author != "" ? "  ·  " : "") + mod.Version : "") + (e != null && e.Category != "" ? "  ·  " + e.Category : "");
            Txt(g, sub, nx, y + 38 * s, 13 * s, Argb(0.4f + 0.2f * k, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
            if (e != null && Catalog.HasUpdate(e))
            {
                var label = "UPDATE " + e.Latest;
                float lw = TextWidth(label, 12 * s, Face.Roboto, 2);
                Rounded(g, Argb(0.9f, 0.9f, 0.14f, 0.1f), left + cw - 110 * s - lw - 16 * s, y + (rowH - 22 * s) / 2, lw + 16 * s, 22 * s, 3 * s);
                Txt(g, label, left + cw - 110 * s - lw - 8 * s, y + (rowH - 22 * s) / 2 + 4 * s, 12 * s, 0xFFFFFFFF, Face.Roboto, 2);
            }
            var sw = AddHit(key + ":sw", left + cw - 96 * s, y, 96 * s, rowH, () => ToggleMod(mod), nav: false);
            Switch(g, key, left + cw - 84 * s, y + rowH / 2, mod.On && !vanilla, Hot(sw) ? 1 : k);
        });
        if (current == null)
        {
            Info(g, "No mods yet", "Find some in Browse: they install straight into the game folder, with whatever they need.");
            return;
        }
        var entry = Catalog.ById(current.Id);
        var lines = new List<string>();
        if ((entry?.Author ?? current.Author) is { Length: > 0 } by) lines.Add("by " + by);
        lines.Add(current.Version != "" ? "Version " + current.Version + (entry != null && Catalog.HasUpdate(entry) ? $"  ·  {entry.Latest} is out" : "") : "No version in its manifest");
        lines.Add(vanilla ? "The Vanilla profile loads no mod." : current.On ? "On: it loads with the game." : "Off in this profile: the game never sees it.");
        var users = Catalog.UsedBy(current.Id);
        if (users.Count > 0) lines.Add("Needed by " + string.Join(", ", users) + ".");
        var desc = current.Description != "" ? current.Description : entry?.Short ?? "";
        var buttons = new List<(string key, string label, int style, Action run)>();
        if (entry != null && Catalog.HasUpdate(entry)) buttons.Add(("i:upd", "Update to " + entry.Latest, 2, () => Install(entry)));
        // its settings, as the game's pause menu shows them (only a mod the game has loaded has them)
        if (current.On && !vanilla && ModSettings.Rows(current.Id) is { } rows)
            buttons.Add(("i:set", "Settings", 2, () => OpenModSettings(current.Name, rows)));
        if (!vanilla) buttons.Add(("i:tog", current.On ? "Turn off" : "Turn on", 1, () => ToggleMod(current)));
        var rmKey = "rm:" + current.Id;
        buttons.Add(("i:rm", confirm == rmKey ? "Sure? Remove" : "Remove", confirm == rmKey ? 2 : 1, () =>
        {
            if (confirm == rmKey) { Catalog.Remove(entry, current.Id); confirm = null; }
            else confirm = rmKey;
        }));
        DetailPane(g, current.Name, entry?.Images, string.Join("\n", lines), buttons, desc, "mi:" + current.Id);
    }

    static void ToggleMod(Mod mod)
    {
        if (Profiles.IsVanilla(Profiles.Active)) { Catalog.Message = "The Vanilla profile loads no mod: pick another profile at the top right."; Catalog.MessageFailed = true; return; }
        Toggle(mod);
        // Turned on: what it needs comes on with it (a mod whose library is off fails when the game starts).
        if (mod.On && Catalog.ById(mod.Id) is { } entry)
        {
            var woken = new List<string>();
            foreach (var dep in Catalog.DepsOf(entry))
                if (mods.FirstOrDefault(x => x.Id.Equals(dep.Id, StringComparison.OrdinalIgnoreCase)) is { On: false } needed)
                {
                    Toggle(needed);
                    if (needed.On) woken.Add(needed.Name);
                }
            if (woken.Count > 0) { Catalog.Message = $"{string.Join(", ", woken)} turned on too: {mod.Name} needs {(woken.Count == 1 ? "it" : "them")}."; Catalog.MessageFailed = false; }
        }
        Catalog.Rescan();
        var users = Catalog.UsedBy(mod.Id);
        if (!mod.On && users.Count > 0) { Catalog.Message = $"{mod.Name} is off, but {string.Join(", ", users)} need{(users.Count == 1 ? "s" : "")} it."; Catalog.MessageFailed = true; }
    }

    // ---------------------------------------------------------------- browse, builds, updates

    static void CatalogRows(IntPtr g, List<Catalog.Entry> list, float top, float bottom)
    {
        float s = S, left = Left * s, rowH = 92 * s, cw = Math.Min(ContentWidth * s, width - left * 2);
        Catalog.Entry current = list.FirstOrDefault(e => selKey == "c:" + Catalog.Key(e)) ?? list.FirstOrDefault();
        if (current != null) selKey = "c:" + Catalog.Key(current);
        ListView(g, list, left, top, cw, bottom, rowH, (e, y, _) =>
        {
            var key = "c:" + Catalog.Key(e);
            var hit = AddHit(key, left, y, cw, rowH, () => { selKey = key; gallery = 0; confirm = null; });
            var hot = Hot(hit);
            RowBack(g, key, left, y, cw, rowH, hot || selKey == key);
            float k = anim.GetValueOrDefault(key);
            float tw = 128 * s, th = 72 * s, tx = left + (14 + 6 * k) * s, ty = y + (rowH - th) / 2;
            Picture(g, "ci:" + Catalog.Key(e), e.Image, tx, ty, tw, th, 1);
            float nx = tx + tw + 20 * s, room = cw - (nx - left) - 170 * s;
            Txt(g, FitText(e.Name, 21 * s, Face.Mont, 0.5f, room), nx, y + 12 * s, 21 * s, Argb(0.85f + 0.15f * k, 1, 1, 1), Face.Mont, 0.5f);
            var sub = "by " + e.Author + (e.IsBuild ? (e.Pieces > 0 ? $"  ·  {e.Pieces} pieces" : "") : e.Type == "Library" ? "  ·  Library" : e.Category != "" ? "  ·  " + e.Category : "")
                      + $"  ·  {Count(e.Downloads)} downloads" + (modsTab == 2 && Catalog.LocalOf(e) is { } l ? $"  ·  {l.Version} → {e.Latest}" : "");
            Txt(g, FitText(sub, 14 * s, Face.Roboto, 1, room), nx, y + 42 * s, 14 * s, Argb(0.5f + 0.2f * k, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
            Txt(g, FitText(e.Short, 13 * s, Face.Roboto, 0, room), nx, y + 64 * s, 13 * s, Argb(0.35f + 0.15f * k, 1, 1, 1), Face.Roboto, 0);
            ActionButton(g, key + ":a", e, left + cw - 18 * s, y + (rowH - 36 * s) / 2, 36 * s);
        });
        if (current == null)
        {
            if (Catalog.Mods.Count == 0) Info(g, Catalog.State == "offline" ? "Offline" : "Loading", Catalog.State == "offline" ? "sotf-mods.com is not reachable. Installed mods still work." : "Getting the list from sotf-mods.com.");
            else Info(g, modsTab == 2 ? "Up to date" : "Nothing found", modsTab == 2 ? "Every installed mod is on its latest version." : "Try other words, or another sort.");
            return;
        }
        var lines = new List<string> { "by " + current.Author + (current.Trusted ? "  ·  trusted author" : "") };
        if (current.IsBuild) lines.Add((current.Pieces > 0 ? $"{current.Pieces} pieces  ·  " : "") + "needs BuildShare (installed with it)");
        else
        {
            var l = Catalog.LocalOf(current);
            lines.Add("Version " + current.Latest + (l != null ? (Catalog.HasUpdate(current) ? $"  ·  you have {l.Version}" : "  ·  installed") : "") + $"  ·  {Count(current.Downloads)} downloads");
            lines.Add(current.Side switch
            {
                "client" => "Client side: only you need it.",
                "server" => "Server side: only the host needs it.",
                _ when current.HostOnly => "Host only: only the host or the server runs it. Players joining never get it.",
                _ => current.Mp ? current.AllPlayers ? "Multiplayer: every player needs it." : "Multiplayer: works, not everyone needs it." : "Single player only.",
            });
            var deps = current.Deps.Select(d => Catalog.ById(d)?.Name ?? d).ToList();
            if (deps.Count > 0) lines.Add("Needs " + string.Join(", ", deps) + " (installed with it).");
            var clash = Catalog.ClashesWith(current);
            if (clash.Count > 0) lines.Add("Does not work with " + string.Join(", ", clash) + ", which you have.");
        }
        var buttons = new List<(string, string, int, Action)>();
        var e0 = current;
        if (Catalog.Pending.ContainsKey(Catalog.Key(e0))) buttons.Add(("i:busy", "Working", 0, null));
        else if (!Catalog.IsInstalled(e0)) buttons.Add(("i:inst", "Install", 2, () => Install(e0)));
        else
        {
            if (Catalog.HasUpdate(e0)) buttons.Add(("i:upd", "Update to " + e0.Latest, 2, () => Install(e0)));
            var local = Catalog.LocalOf(e0);
            if (local != null && !local.On && !Profiles.IsVanilla(Profiles.Active)) buttons.Add(("i:on", "Turn on", 2, () => { var m = mods.FirstOrDefault(x => x.Id.Equals(e0.Id, StringComparison.OrdinalIgnoreCase)); if (m != null) ToggleMod(m); }));
            var rmKey = "rm:" + Catalog.Key(e0);
            buttons.Add(("i:rm", confirm == rmKey ? "Sure? Remove" : "Remove", confirm == rmKey ? 2 : 1, () =>
            {
                if (confirm == rmKey) { Catalog.Remove(e0); confirm = null; }
                else confirm = rmKey;
            }));
        }
        DetailPane(g, current.Name, current.Images, string.Join("\n", lines), buttons, Plain(current.Description != "" ? current.Description : current.Short), "ci:" + Catalog.Key(current));
    }

    static void Install(Catalog.Entry e)
    {
        Telemetry.Count(e.IsBuild ? "build.install" : "mod.install");
        if (Profiles.IsVanilla(Profiles.Active))
        {
            Catalog.Message = "The Vanilla profile plays without mods: pick or make another profile at the top right first.";
            Catalog.MessageFailed = true;
            return;
        }
        Catalog.Message = "";
        Catalog.Install(e);
    }

    // The button at the end of a catalog row: what can be done with it right now.
    static void ActionButton(IntPtr g, string key, Catalog.Entry e, float right, float y, float h)
    {
        string label;
        int style;
        Action run = null;
        if (Catalog.Pending.ContainsKey(Catalog.Key(e)))
        {
            var doing = Catalog.Doing;
            var mine = doing.EndsWith(" " + e.Name) || doing.Contains(" " + e.Name + " (");
            label = mine && Catalog.Progress is >= 0 and < 1 ? $"{Catalog.Progress * 100:0}%" : mine ? "Installing" : "Queued";
            style = 0;
        }
        else if (!Catalog.IsInstalled(e)) { label = "Install"; style = 2; run = () => Install(e); }
        else if (Catalog.HasUpdate(e)) { label = "Update"; style = 2; run = () => Install(e); }
        else if (Catalog.LocalOf(e) is { On: false }) { label = "Off"; style = 0; }
        else { label = "Installed"; style = 0; }
        float w = Math.Max(PlateWidth(label, 15), 120 * S);
        Button(g, key, label, right - w, y, h, 15, style, run, w);
    }

    // ---------------------------------------------------------------- modpacks

    static void PackRows(IntPtr g, float top, float bottom)
    {
        float s = S, left = Left * s, rowH = 92 * s, cw = Math.Min(ContentWidth * s, width - left * 2);
        var packs = Catalog.Packs.OrderByDescending(p => p.Downloads).ToList();
        Catalog.Pack current = packs.FirstOrDefault(p => selKey == "p:" + p.User + "/" + p.Slug) ?? packs.FirstOrDefault();
        if (current != null) selKey = "p:" + current.User + "/" + current.Slug;
        ListView(g, packs, left, top, cw, bottom, rowH, (p, y, _) =>
        {
            var key = "p:" + p.User + "/" + p.Slug;
            var hit = AddHit(key, left, y, cw, rowH, () => { selKey = key; confirm = null; });
            RowBack(g, key, left, y, cw, rowH, Hot(hit) || selKey == key);
            float k = anim.GetValueOrDefault(key);
            float tw = 128 * s, th = 72 * s, tx = left + (14 + 6 * k) * s, ty = y + (rowH - th) / 2;
            Picture(g, "pi:" + p.Slug, p.Image, tx, ty, tw, th, 1);
            float nx = tx + tw + 20 * s, room = cw - (nx - left) - 230 * s;
            Txt(g, FitText(p.Name, 21 * s, Face.Mont, 0.5f, room), nx, y + 16 * s, 21 * s, Argb(0.85f + 0.15f * k, 1, 1, 1), Face.Mont, 0.5f);
            Txt(g, $"by {p.Author}  ·  {p.Mods} mod{(p.Mods == 1 ? "" : "s")}  ·  {Count(p.Downloads)} downloads", nx, y + 48 * s, 14 * s, Argb(0.5f + 0.2f * k, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
            var pending = Catalog.Pending.ContainsKey("pack:" + p.Slug);
            var label = pending ? "Installing" : "Install as profile";
            float w = PlateWidth(label, 15);
            var pk = p;
            Button(g, key + ":a", label, left + cw - 18 * s - w, y + (rowH - 36 * s) / 2, 36 * s, 15, pending ? 0 : 2, pending ? null : () => InstallPack(pk), w);
        });
        if (current == null)
        {
            Info(g, Catalog.Mods.Count == 0 ? "Loading" : "No modpacks", "Modpacks from sotf-mods.com show here.");
            return;
        }
        var list = Catalog.ModsOf(current);
        var text = list == null ? "Getting its mod list…"
            : string.Join("\n", list.Select(m => (Catalog.Installed.ContainsKey(m.Id) ? "✓ " : "•  ") + m.Name + (m.Available ? "" : " (not available)") + (string.IsNullOrEmpty(m.Note) ? "" : " — " + m.Note)));
        var cp = current;
        var pend = Catalog.Pending.ContainsKey("pack:" + cp.Slug);
        DetailPane(g, current.Name, string.IsNullOrEmpty(current.Image) ? null : new List<string> { current.Image },
            $"by {current.Author}  ·  {current.Mods} mods  ·  {Count(current.Downloads)} downloads\nInstalls as a new profile: these mods on, the rest off, its own saved games.",
            new List<(string, string, int, Action)> { ("i:pack", pend ? "Installing" : "Install as new profile", pend ? 0 : 2, pend ? null : () => InstallPack(cp)) },
            (current.Description != "" ? Plain(current.Description) + "\n\n" : "") + text, "pi:" + current.Slug);
    }

    static void InstallPack(Catalog.Pack p)
    {
        Telemetry.Count("modpack.install");
        Catalog.Message = "";
        Catalog.InstallPack(p);
    }

    // ---------------------------------------------------------------- the info pane with pictures and buttons

    static void DetailPane(IntPtr g, string title, List<string> images, string meta, List<(string key, string label, int style, Action run)> buttons, string body, string picKey)
    {
        float s = S, x = (Left + ContentWidth + Gap) * s, w = PaneWidth(x);
        if (w < 220 * s) return;
        float y = 112 * s;
        if (images != null && images.Count > 0)
        {
            gallery = (gallery % images.Count + images.Count) % images.Count;
            float ih = MathF.Round(w * 9 / 16);
            Picture(g, picKey + ":big:" + gallery, images[gallery], x, y, MathF.Round(w), ih, 1);
            if (images.Count > 1)
            {
                var l = AddHit("gal:l", x, y, w * 0.3f, ih, () => gallery--, nav: false);
                var r = AddHit("gal:r", x + w * 0.7f, y, w * 0.3f, ih, () => gallery++, nav: false);
                var kl = Ease("gal:l", Hot(l) ? 1 : 0, 12, 8);
                var kr = Ease("gal:r", Hot(r) ? 1 : 0, 12, 8);
                Ellipse(g, Argb(0.35f + 0.3f * kl, 0, 0, 0), x + 14 * s, y + ih / 2 - 20 * s, 40 * s, 40 * s);
                Chevron(g, x + 34 * s, y + ih / 2, -1, Argb(0.6f + 0.4f * kl, 1, 1, 1));
                Ellipse(g, Argb(0.35f + 0.3f * kr, 0, 0, 0), x + w - 54 * s, y + ih / 2 - 20 * s, 40 * s, 40 * s);
                Chevron(g, x + w - 34 * s, y + ih / 2, 1, Argb(0.6f + 0.4f * kr, 1, 1, 1));
                float dw = 14 * s, dx = x + (w - dw * images.Count) / 2;
                for (int i = 0; i < images.Count; i++)
                    Ellipse(g, i == gallery ? 0xFFFFFFFF : Argb(0.35f, 1, 1, 1), dx + i * dw + 4 * s, y + ih - 16 * s, 6 * s, 6 * s);
            }
            y += ih + 22 * s;
        }
        else y = 192 * s;
        Txt(g, FitText(title, 32 * s, Face.Bold, 0.5f, w), x, y, 32 * s, 0xFFFFFFFF, Face.Bold, 0.5f);
        Fill(g, Argb(0.25f, 1, 1, 1), x, y + 48 * s, w, Math.Max(1, 2 * s));
        y = Para(g, meta, x, y + 62 * s, w, 16 * s, Argb(0.75f, 1, 1, 1));
        if (buttons.Count > 0)
        {
            y += 8 * s;
            float bx = x;
            foreach (var b in buttons) bx += Button(g, b.key, b.label, bx, y, 40 * s, 16, b.style, b.run) + 8 * s;
            y += 58 * s;
        }
        if (!string.IsNullOrWhiteSpace(body)) Para(g, body, x, y, w, 15 * s, Argb(0.55f, 1, 1, 1), height - 120 * s);
    }

    // style 0 = quiet (no action), 1 = plate, 2 = red (the main action)
    static float Button(IntPtr g, string key, string label, float x, float y, float h, float size, int style, Action run, float w = 0)
    {
        float s = S;
        if (w <= 0) w = PlateWidth(label, size);
        var hit = AddHit(key, x, y, w, h, run, nav: false);
        var k = Ease(key, run != null && Hot(hit) ? 1 : 0, 12, 8);
        uint back = style switch
        {
            2 => Lerp(Argb(0.92f, 0.78f, 0.1f, 0.07f), Argb(1, 0.95f, 0.2f, 0.14f), k),
            1 => Argb(0.06f + 0.1f * k, 1, 1, 1),
            _ => Argb(0.04f, 1, 1, 1),
        };
        Rounded(g, back, x, y, w, h, 3 * s);
        var text = label.ToUpperInvariant();
        float tw = TextWidth(text, size * s, Face.Bold, 1);
        Txt(g, text, x + (w - tw) / 2, y + (h - size * s * 1.25f) / 2, size * s, style == 0 ? Argb(0.45f, 1, 1, 1) : Argb(0.85f + 0.15f * k, 1, 1, 1), Face.Bold, 1);
        return w;
    }

    // A picture from the cache at exactly the size it is drawn, faded in when it arrives.
    static void Picture(IntPtr g, string key, string src, float x, float y, float w, float h, float alpha)
    {
        int iw = (int)MathF.Round(w), ih = (int)MathF.Round(h);
        Fill(g, Argb(0.35f, 0, 0, 0), x, y, iw, ih);
        var pic = Pictures.Get(src, iw, ih);
        var k = Ease("pic:" + key, pic?.Hbm != IntPtr.Zero && pic != null ? 1 : 0, 9, 100);
        if (pic == null || pic.Hbm == IntPtr.Zero)
        {
            if (string.IsNullOrEmpty(src) || pic?.Failed == true) Txt(g, "·", x + w / 2 - 3 * S, y + h / 2 - 12 * S, 20 * S, Argb(0.3f, 1, 1, 1), Face.Roboto, 0);
            return;
        }
        Blit(g, pic.Hbm, x, y, pic.W, pic.H, k * alpha);
    }

    // A server without a picture: its initials on a tint of its own (the same server keeps the same colour).
    static void Monogram(IntPtr g, string name, float x, float y, float w, float h, float alpha)
    {
        name = System.Text.RegularExpressions.Regex.Replace(name ?? "", @"\[[^\]]*\]|<[^>]*>", " ");
        var words = name.Split(new[] { ' ', '-', '_', '|', '·' }, StringSplitOptions.RemoveEmptyEntries)
                        .Where(wd => char.IsLetterOrDigit(wd[0])).Take(2).ToArray();
        var letters = words.Length == 0 ? "?" : string.Concat(words.Select(wd => char.ToUpperInvariant(wd[0])));
        uint hash = 2166136261;
        foreach (var c in name) hash = (hash ^ c) * 16777619;
        float hue = hash % 360 / 360f;
        static float Ch(float hue, float shift) { var t = (hue + shift) % 1f; return 0.5f + 0.5f * MathF.Cos(t * MathF.PI * 2); }
        float r = 0.10f + 0.16f * Ch(hue, 0), gg = 0.10f + 0.16f * Ch(hue, 1 / 3f), b = 0.10f + 0.16f * Ch(hue, 2 / 3f);
        Fill(g, Argb(alpha, r, gg, b), x, y, MathF.Round(w), MathF.Round(h));
        Fill(g, Argb(0.25f * alpha, 0, 0, 0), x, y + h * 0.55f, MathF.Round(w), MathF.Round(h * 0.45f));
        float size = h * 0.42f;
        float tw = TextWidth(letters, size, Face.Mont, 1);
        Txt(g, letters, x + (w - tw) / 2, y + (h - size) / 2 - size * 0.12f, size, Argb(0.8f * alpha, 1, 1, 1), Face.Mont, 1);
    }

    // ---------------------------------------------------------------- helpers

    static string Count(int n) => n >= 1_000_000 ? $"{n / 1e6:0.#}M" : n >= 10_000 ? $"{n / 1e3:0}k" : n >= 1000 ? $"{n / 1e3:0.#}k" : n.ToString();

    static string FitText(string text, float size, Face face, float spacing, float max)
    {
        if (string.IsNullOrEmpty(text) || TextWidth(text, size, face, spacing) <= max) return text ?? "";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (TextWidth(text.Substring(0, mid) + "…", size, face, spacing) <= max) lo = mid;
            else hi = mid - 1;
        }
        return text.Substring(0, lo).TrimEnd() + "…";
    }

    // Markdown and HTML as plain lines.
    static readonly Dictionary<string, string> plainCache = new();

    static string Plain(string md)
    {
        if (string.IsNullOrEmpty(md)) return "";
        if (plainCache.TryGetValue(md, out var p)) return p;
        var t = md.Replace("\r", "");
        t = Regex.Replace(t, @"!\[[^\]]*\]\([^)]*\)", "");
        t = Regex.Replace(t, @"\[([^\]]*)\]\([^)]*\)", "$1");
        t = Regex.Replace(t, @"<[^>]+>", "");
        t = Regex.Replace(t, @"(?m)^\s{0,3}#{1,6}\s*", "");
        t = Regex.Replace(t, @"(?m)^\s*[-*+]\s+", "•  ");
        t = Regex.Replace(t, @"(\*\*|__|`|~~)", "");
        t = Regex.Replace(t, @"(?<!\w)[*_](?=\S)|(?<=\S)[*_](?!\w)", "");
        t = Regex.Replace(t, @"(?m)^\s*(---+|\*\*\*+|___+)\s*$", "");
        t = System.Net.WebUtility.HtmlDecode(t);
        t = Regex.Replace(t, @"\n{3,}", "\n\n").Trim();
        if (plainCache.Count > 300) plainCache.Clear();
        return plainCache[md] = t;
    }
}
