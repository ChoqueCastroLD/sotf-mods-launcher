using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// The game does not wait for PLAY: as soon as the launcher opens it starts behind the menu with the active profile's
/// mods and gets all the way to its title screen (hidden), so PLAY only has the save itself left to load.
/// What it started with is remembered here. If the menu changes that (mods on/off, installs, updates, another profile,
/// game options), PLAY restarts the game through Steam and the new start carries the choice out on its own.
/// </summary>
internal static class Speculative
{
    const string AppId = "1326470";
    static readonly object gate = new();
    static string startedWith;

    static string PendingFile => Path.Combine(Catalog.CacheDir, "pending-start.json");

    /// <summary>Main thread, right before the mods are read.</summary>
    public static void Started()
    {
        lock (gate) startedWith = Signature();
        GameOptions.ChangedSinceStart = false;
        RLog.Msg("[Launcher] game started behind the menu with profile " + Profiles.Active.Name);
    }

    /// <summary>At PLAY: is the running game still what the menu now says?</summary>
    public static bool NeedsRestart()
    {
        lock (gate)
        {
            // the game has not read the mods yet: it will take them as they are now
            if (startedWith == null) return false;
            if (GameOptions.ChangedSinceStart) return true;
            // the game is already loading the CONTINUE save: another choice needs a fresh start
            // (once it is in the world the game goes back to its title instead: GameBridge.BackToTitle)
            if (!GameBridge.Matches(GameBridge.Request) && !GameBridge.InWorld) return true;
            return Signature() != startedWith;
        }
    }

    // the profile, and every mod the loader reads (dll name, size, time, and its folder's manifest)
    static string Signature()
    {
        var sb = new StringBuilder(Profiles.Active.Name).Append('|');
        var mods = Profiles.IsVanilla(Profiles.Active) ? Profiles.EmptyMods : Catalog.ModsDir;
        if (!Directory.Exists(mods)) return sb.ToString();
        foreach (var dll in Directory.GetFiles(mods, "*.dll").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var f = new FileInfo(dll);
            sb.Append(f.Name).Append(':').Append(f.Length).Append(':').Append(f.LastWriteTimeUtc.Ticks);
            var manifest = Path.Combine(mods, Path.GetFileNameWithoutExtension(dll), "manifest.json");
            if (File.Exists(manifest)) sb.Append(':').Append(File.GetLastWriteTimeUtc(manifest).Ticks);
            sb.Append('|');
        }
        return sb.ToString();
    }

    class Pending
    {
        public int Save { get; set; } = -1;
        public bool Multiplayer { get; set; }
        public bool Join { get; set; }
        public string Mode { get; set; }
    }

    /// <summary>Restarts the game through Steam; the next start carries out <paramref name="start"/> without the menu.</summary>
    public static void Restart(GameBridge.Start start)
    {
        try
        {
            Directory.CreateDirectory(Catalog.CacheDir);
            var p = new Pending { Save = start?.Save?.Id ?? -1, Multiplayer = start?.Multiplayer ?? false, Join = start?.Join ?? false, Mode = start?.Mode };
            File.WriteAllText(PendingFile, JsonSerializer.Serialize(p));
            var steam = SteamExe();
            var pid = Environment.ProcessId;
            // waits for this game to be gone, then starts it again the way Steam does
            var launch = steam != null
                ? $"Start-Process -FilePath '{steam.Replace("'", "''")}' -ArgumentList '-applaunch','{AppId}'"
                : $"Start-Process 'steam://rungameid/{AppId}'";
            // Steam only takes a new launch once it has seen this one end ("Game process removed" in its console log)
            var steamLog = steam != null ? Path.Combine(Path.GetDirectoryName(steam)!, "logs", "console_log.txt").Replace("'", "''") : "";
            var wait = $"Wait-Process -Id {pid} -ErrorAction SilentlyContinue; $t = [DateTime]::Now.AddSeconds(30); " +
                       $"while ([DateTime]::Now -lt $t) {{ if ('{steamLog}' -ne '' -and (Test-Path '{steamLog}') -and " +
                       $"(Get-Content '{steamLog}' -Tail 40 | Select-String -SimpleMatch 'ProcID {pid}' | Select-String -SimpleMatch 'Game process removed')) {{ break }}; Start-Sleep -Milliseconds 250 }}; " +
                       $"Start-Sleep -Milliseconds 300; {launch}";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(wait));
            // Steam runs the game in a job that takes its child processes down with it: the waiting helper is made by
            // WMI instead, outside the job, and this only returns once it exists
            var create = $"Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{CommandLine='powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}'}} | Out-Null";
            using var helper = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(create)),
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            helper?.WaitForExit(15000);
            RLog.Msg("[Launcher] the menu changed the mods: restarting the game");
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] restart: " + e.Message);
        }
        Session.End();
        // ended at once, like a closed process: Steam notices that right away (a normal exit takes it ~14 s)
        Process.GetCurrentProcess().Kill();
        Environment.Exit(0);
    }

    /// <summary>A choice left by a restart (read once), or null.</summary>
    public static GameBridge.Start TakePending()
    {
        try
        {
            if (!File.Exists(PendingFile)) return null;
            var p = JsonSerializer.Deserialize<Pending>(File.ReadAllText(PendingFile));
            File.Delete(PendingFile);
            if (p == null) return null;
            var save = p.Save >= 0 ? Saves.List().FirstOrDefault(s => s.Id == p.Save && s.Multiplayer == p.Multiplayer) : null;
            if (p.Save >= 0 && save == null) return null;
            return new GameBridge.Start { Save = save, Multiplayer = p.Multiplayer, Join = p.Join, Mode = p.Mode, What = save?.Name ?? "" };
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] pending start: " + e.Message);
            try { File.Delete(PendingFile); } catch { }
            return null;
        }
    }

    static string SteamExe()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return null;
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var exe = key?.GetValue("SteamExe") as string;
            return !string.IsNullOrEmpty(exe) && File.Exists(exe) ? exe.Replace('/', '\\') : null;
        }
        catch
        {
            return null;
        }
    }
}
