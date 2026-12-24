using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;

namespace RedLoader.Launcher;

internal class SaveInfo
{
    public int Id;
    public bool Multiplayer;
    public string Name = "", Mode = "", Folder = "";
    public string Thumbnail => System.IO.Path.Combine(Folder, "SaveDataThumbnail.png");
    public DateTime Time;
    public int Days;
    /// <summary>The title is made from the day and mode (the game's own name for the save was empty or its stock one).</summary>
    public bool AutoName;
}

/// <summary>The game's saves: LocalLow/Endnight/SonsOfTheForest/Saves/&lt;steam id&gt;/SinglePlayer/&lt;id&gt;/SaveData.zip.</summary>
internal static class Saves
{
    public static string GameData => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "Low", "Endnight", "SonsOfTheForest");

    public static List<SaveInfo> List()
    {
        var list = new List<SaveInfo>();
        var root = Path.Combine(GameData, "Saves");
        if (!Directory.Exists(root)) return list;
        // The game reads only one folder: Saves/<the signed-in Steam account>, or Saves/NoSteamUser when Steam is not
        // connected to it. Saves elsewhere cannot be loaded (choosing one failed), so once the game says which folder it
        // uses, only that one is listed. Before that: the signed-in account's, else all.
        var profiles = Directory.GetDirectories(root).Where(p => !Path.GetFileName(p).Equals("Temp", StringComparison.OrdinalIgnoreCase)).ToList();
        var game = GameBridge.SaveProfileFolder;
        if (!string.IsNullOrEmpty(game))
            profiles = profiles.Where(p => string.Equals(Path.GetFullPath(p), game, StringComparison.OrdinalIgnoreCase)).ToList();
        else if (ActiveSteamId() is { } me && profiles.Any(p => Path.GetFileName(p) == me.ToString()))
            profiles = profiles.Where(p => Path.GetFileName(p) == me.ToString()).ToList();
        foreach (var profile in profiles)
        {
            foreach (var kind in new[] { "SinglePlayer", "Multiplayer" })
            {
                var sp = Path.Combine(profile, kind);
                if (!Directory.Exists(sp)) continue;
                foreach (var dir in Directory.GetDirectories(sp))
                {
                    if (!int.TryParse(Path.GetFileName(dir), out var id)) continue;
                    var save = Read(dir, id);
                    if (save == null) continue;
                    save.Multiplayer = kind == "Multiplayer";
                    list.Add(save);
                }
            }
        }
        return list.OrderByDescending(s => s.Time).ToList();
    }

    /// <summary>The signed-in Steam account (SteamID64), from Steam's own registry key; null when Steam does not say.</summary>
    internal static ulong? ActiveSteamId()
    {
        try
        {
            if (Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "ActiveUser", null) is int account && account != 0)
                return 76561197960265728UL + (uint)account;
        }
        catch { }
        return null;
    }

    static SaveInfo Read(string dir, int id)
    {
        var zip = Path.Combine(dir, "SaveData.zip");
        if (!File.Exists(zip)) return null;
        var save = new SaveInfo { Id = id, Folder = dir, Time = File.GetLastWriteTime(zip), Name = "Save " + id };
        try
        {
            using var archive = ZipFile.OpenRead(zip);
            var entry = archive.GetEntry("GameStateSaveData.json");
            if (entry == null) return save;
            using var stream = entry.Open();
            using var outer = JsonDocument.Parse(stream);
            // {"Data": {"GameState": "<json string>"}}
            var inner = outer.RootElement.GetProperty("Data").GetProperty("GameState").GetString();
            using var doc = JsonDocument.Parse(inner!);
            var r = doc.RootElement;
            if (r.TryGetProperty("GameName", out var n)) save.Name = n.GetString() ?? save.Name;
            if (r.TryGetProperty("GameType", out var t)) save.Mode = t.GetString() ?? "";
            if (r.TryGetProperty("GameDays", out var d) && d.TryGetInt32(out var days)) save.Days = days;
            if (r.TryGetProperty("SaveTime", out var st) && DateTime.TryParse(st.GetString(), out var time)) save.Time = time;
        }
        catch
        {
            // unreadable metadata: still listed by id and file date
        }
        // The game names every save "<Mode> <n> Days hh:mm:ss" when it is made and never again, so all saves of a world
        // read the same: such a name (or none) gives way to "Day 7 · Normal", like the game's own load menu.
        if (save.Days > 0 && (save.Name == "Save " + id || System.Text.RegularExpressions.Regex.IsMatch(save.Name, @"^\w+ \d+ Days? \d{1,2}:\d{2}:\d{2}$")))
        {
            save.Name = $"Day {save.Days}" + (save.Mode != "" ? " · " + System.Text.RegularExpressions.Regex.Replace(save.Mode, "(?<=[a-z])(?=[A-Z])", " ") : "");
            save.AutoName = true;
        }
        return save;
    }
}
