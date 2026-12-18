using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// What happened in the last modded game, for the launcher's title: whether it closed on its own (a marker file is
/// written at PLAY and removed when the game quits normally) and the errors mods logged (kept in last-errors.log,
/// because Latest.log is overwritten before the launcher opens).
/// </summary>
internal static class Session
{
    static string Dir => LoaderEnvironment.LoaderDirectory;
    static string Marker => Path.Combine(Dir, "session.running");
    static string KindFile => Path.Combine(Dir, "session.kind");
    public static string LastProfileKind;
    public static bool Blocked;
    /// <summary>Files Windows refused to load in the last game (Smart App Control / an app control policy), by name.</summary>
    public static List<string> BlockedFiles = new();
    public static string ErrorsFile => Path.Combine(Dir, "last-errors.log");
    public static string GameLog => Path.Combine(Saves.GameData, "Player-prev.log");

    /// <summary>The last game ended without quitting (a crash, or the process was killed).</summary>
    public static bool Crashed { get; private set; }
    public static int Errors { get; private set; }
    public static string FirstError { get; private set; } = "";
    public static bool Dismissed;

    public static bool HasNews => !Dismissed && (Crashed || Errors > 0);

    /// <summary>Reads what the last game left behind (before the launcher shows).</summary>
    public static void ReadLast()
    {
        try
        {
            Crashed = File.Exists(Marker);
            // the profile that game ran with (the menu may open on another one)
            if (Crashed) { var parts = File.ReadAllText(Marker).Split('|'); if (parts.Length > 1) LastProfileKind = parts[1].Trim(); }
            else if (File.Exists(KindFile)) LastProfileKind = File.ReadAllText(KindFile).Trim();
            if (!File.Exists(ErrorsFile)) return;
            var lines = File.ReadAllLines(ErrorsFile);
            var entries = lines.Where(l => l.StartsWith("### ")).ToList();
            // Windows itself refused to load the loader's files (Smart App Control, or an application control policy)
            Blocked = lines.Any(l => l.Contains("0x800711C7"));
            foreach (var l in lines.Where(l => l.Contains("0x800711C7")))
            {
                var m = System.Text.RegularExpressions.Regex.Match(l, @"assembly '([^']+)'");
                if (!m.Success) continue;
                var name = m.Groups[1].Value;
                name = name.Contains('\\') || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(name) : name.Split(',')[0].Trim();
                if (name.Length > 0 && !BlockedFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) BlockedFiles.Add(name);
            }
            Errors = entries.Count;
            var i = Array.FindIndex(lines, l => l.StartsWith("### "));
            if (i >= 0 && i + 1 < lines.Length) FirstError = lines[i + 1].Trim();
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] last session: " + e.Message);
        }
    }

    static int written;
    static readonly object gate = new();

    /// <summary>A modded game starts: mark it running and collect its errors from now on.</summary>
    public static void Begin()
    {
        try
        {
            var kind = Telemetry.ProfileKind();
            File.WriteAllText(Marker, DateTime.Now.ToString("O") + "|" + kind);
            File.WriteAllText(KindFile, kind);
            File.WriteAllText(ErrorsFile, $"Errors logged by the game started {DateTime.Now:f}\n\n");
            RLog.ErrorCallbackHandler += OnError;
            GlobalEvents.OnApplicationDefiniteQuit.Subscribe(End);
            // (the game can end before the loader's own last object closes: the first sign of quitting counts)
            GlobalEvents.OnApplicationQuit.Subscribe(End);
        }
        catch (Exception e)
        {
            RLog.Msg("[Launcher] session marker: " + e.Message);
        }
    }

    static void OnError(string section, string text)
    {
        lock (gate)
        {
            // enough to tell what went wrong without growing forever on an error every frame
            if (written >= 50) return;
            // a save made with a mod that is off now: what turning a mod off looks like, not an error
            if (text != null && text.TrimStart().StartsWith("Could not find saveable with name")) return;
            written++;
            try
            {
                var body = text.Length > 4000 ? text.Substring(0, 4000) + "…" : text;
                File.AppendAllText(ErrorsFile, $"### {DateTime.Now:HH:mm:ss}{(string.IsNullOrEmpty(section) ? "" : " " + section)}\n{body.Trim()}\n\n");
            }
            catch
            {
                // the log is help, never a reason to fail
            }
        }
    }

    /// <summary>The launcher has shown it: a later QUIT or vanilla game should not report the same crash again.</summary>
    public static void Acknowledge()
    {
        try { File.Delete(Marker); } catch { }
    }

    static int ended;

    public static void End()
    {
        if (System.Threading.Interlocked.Exchange(ref ended, 1) == 1) return;
        Telemetry.GameEnded();
        try { File.Delete(Marker); } catch { }
    }

    /// <summary>The headline for the title screen.</summary>
    public static string Headline()
    {
        var parts = new List<string>();
        if (Blocked) parts.Add(BlockedFiles.Count > 0
            ? $"Windows blocked {string.Join(", ", BlockedFiles.Take(4))}{(BlockedFiles.Count > 4 ? " and more" : "")} (Smart App Control in Windows Security). An antivirus exclusion does not help"
            : "Windows blocked some files (Smart App Control in Windows Security). An antivirus exclusion does not help");
        if (Crashed) parts.Add("The last game closed unexpectedly");
        if (Errors > 0) parts.Add(Errors >= 50 ? "mods logged 50+ errors" : $"mods logged {Errors} error{(Errors == 1 ? "" : "s")}");
        var s = string.Join(" · ", parts);
        return s.Length > 0 ? char.ToUpperInvariant(s[0]) + s.Substring(1) : s;
    }
}
