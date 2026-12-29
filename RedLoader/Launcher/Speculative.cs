using System;
using System.Collections.Generic;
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
    static string startedProfile;
    static Dictionary<string, string> startedMods;

    static string PendingFile => Path.Combine(Catalog.CacheDir, "pending-start.json");

    /// <summary>Times of each restart step, from the old game, the helper and the new game (cache/restart-times.txt).</summary>
    public static void Trace(string step)
    {
        try
        {
            var f = Path.Combine(Catalog.CacheDir, "restart-times.txt");
            if (File.Exists(f) && new FileInfo(f).Length > 64_000) File.Delete(f);
            File.AppendAllText(f, $"{DateTime.Now:HH:mm:ss.fff} game {Environment.ProcessId}: {step}" + "\n");
        }
        catch { }
    }

    /// <summary>Main thread, right before the mods are read.</summary>
    public static void Started()
    {
        lock (gate) (startedProfile, startedMods) = Snapshot();
        GameOptions.StartedFresh();
        // ready before it is needed (a first compile takes about half a second)
        System.Threading.Tasks.Task.Run(HelperExe);
        RLog.Msg("[Launcher] game started behind the menu with profile " + Profiles.Active.Name);
    }

    /// <summary>At PLAY: is the running game still what the menu now says?</summary>
    public static bool NeedsRestart() => Reasons().Count > 0;

    /// <summary>Why the running game is no longer what the menu says, in words ("Captives turned off"); empty: it is.</summary>
    public static List<string> Reasons()
    {
        var why = new List<string>();
        lock (gate)
        {
            // the game has not read the mods yet: it will take them as they are now
            if (startedMods == null) return why;
            var (profile, mods) = Snapshot();
            if (profile != startedProfile) why.Add("switched to profile " + profile);
            else
            {
                Say(why, mods.Keys.Where(k => !startedMods.ContainsKey(k)), "turned on");
                Say(why, startedMods.Keys.Where(k => !mods.ContainsKey(k)), "turned off");
                Say(why, mods.Keys.Where(k => startedMods.TryGetValue(k, out var v) && v != mods[k]), "updated");
            }
        }
        why.AddRange(GameOptions.RestartReasons);
        return why;
    }

    /// <summary>The reasons as one line.</summary>
    public static string Why() => string.Join("  ·  ", Reasons());

    static void Say(List<string> why, IEnumerable<string> names, string what)
    {
        var list = names.ToList();
        if (list.Count == 0) return;
        why.Add(list.Count <= 2 ? string.Join(", ", list) + " " + what : $"{list.Count} mods {what}");
    }

    // the profile, and every mod the loader reads (dll name -> size, time, and its folder's manifest)
    static (string, Dictionary<string, string>) Snapshot()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mods = Profiles.IsVanilla(Profiles.Active) ? Profiles.EmptyMods : Catalog.ModsDir;
        if (Directory.Exists(mods))
            foreach (var dll in Directory.GetFiles(mods, "*.dll"))
            {
                var f = new FileInfo(dll);
                var sig = f.Length + ":" + f.LastWriteTimeUtc.Ticks;
                var manifest = Path.Combine(mods, Path.GetFileNameWithoutExtension(dll), "manifest.json");
                if (File.Exists(manifest)) sig += ":" + File.GetLastWriteTimeUtc(manifest).Ticks;
                map[Path.GetFileNameWithoutExtension(dll)] = sig;
            }
        return (Profiles.Active.Name, map);
    }

    /// <summary>After a restart: what it was made for (shown while the game comes back), or null.</summary>
    public static string AppliedWhy;

    static readonly JsonSerializerOptions Fields = new() { IncludeFields = true };

    class Pending
    {
        public int Save { get; set; } = -1;
        public bool Multiplayer { get; set; }
        public bool Join { get; set; }
        public ulong Lobby { get; set; }
        public string Server { get; set; }
        public string Password { get; set; }
        public string What { get; set; }
        public string Mode { get; set; }
        public bool Play { get; set; } = true;
        public string Screen { get; set; }
        public string Why { get; set; }
    }

    /// <summary>After a restart made to apply menu changes: the menu page to open again (null: the title).</summary>
    public static string ReopenScreen;

    /// <summary>Restarts the game through Steam; the next start carries out <paramref name="start"/> without the menu.</summary>
    public static void Restart(GameBridge.Start start, string reopen = null, (int x, int y, int w, int h)? cover = null, string picture = null, bool framed = false)
    {
        try
        {
            Directory.CreateDirectory(Catalog.CacheDir);
            var why = Why();
            var p = new Pending { Save = start?.Save?.Id ?? -1, Multiplayer = start?.Multiplayer ?? false, Join = start?.Join ?? false, Lobby = start?.Lobby ?? 0, Server = start?.Server == null ? null : JsonSerializer.Serialize(start.Server, Fields), Password = start?.Password, What = start?.Lobby > 0 || start?.Server != null ? start.What : null, Mode = start?.Mode, Play = reopen == null, Screen = reopen, Why = why == "" ? null : why };
            RLog.Msg("[Launcher] restart for: " + (why == "" ? "another choice than the preloaded save" : why));
            Trace("restart for: " + (why == "" ? "another choice" : why));
            File.WriteAllText(PendingFile, JsonSerializer.Serialize(p));
            var steam = SteamExe();
            var pid = Environment.ProcessId;
            // waits for this game to be gone, then starts it again the way Steam does
            var launch = steam != null
                ? $"Start-Process -FilePath '{steam.Replace("'", "''")}' -ArgumentList '-applaunch','{AppId}'{(LauncherWindow.Quiet ? ",'--launcher-quiet'" : "")}"
                : $"Start-Process 'steam://rungameid/{AppId}'";
            // Steam only takes a new launch once it has seen this one end ("Game process removed" in its console log)
            var steamLog = steam != null ? Path.Combine(Path.GetDirectoryName(steam)!, "logs", "console_log.txt").Replace("'", "''") : "";
            var wait = $"Wait-Process -Id {pid} -ErrorAction SilentlyContinue; $t = [DateTime]::Now.AddSeconds(30); " +
                       $"while ([DateTime]::Now -lt $t) {{ if ('{steamLog}' -ne '' -and (Test-Path '{steamLog}') -and " +
                       $"(Get-Content '{steamLog}' -Tail 40 | Select-String -SimpleMatch 'ProcID {pid}' | Select-String -SimpleMatch 'Game process removed')) {{ break }}; Start-Sleep -Milliseconds 250 }}; " +
                       $"Start-Sleep -Milliseconds 300; {launch}";
            var splashTitle = "SotfModsLauncherSplash" + pid;
            var text = reopen != null ? "Applying your changes..." : "Restarting the game with your changes...";
            // the quick way: a small helper of ours that shows the picture at once and relaunches the game itself
            var exe = HelperExe();
            var shown = false;
            // the helper's stand-in says when it is up; it may take the focus from this window (then hands it to the new menu)
            using var up = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, splashTitle);
            AllowSetForegroundWindow(-1);
            if (exe != null)
            {
                // a quiet test start stays quiet: no splash, and the next start is quiet too
                // (quiet tests: the stand-in is made too, off screen and never activated, so its timing is tested)
                (int x, int y, int w, int h) r = cover ?? (0, 0, 0, 0);
                var pic = picture != null && File.Exists(picture) ? picture : "";
                var line = $"\"{exe}\" {pid} \"{steam ?? ""}\" \"{AppId}{(LauncherWindow.Quiet ? " --launcher-quiet" : "")}\" {r.x} {r.y} {r.w} {r.h} \"{pic}\" \"{(pic == "" ? text : "")}\" {(LauncherWindow.Quiet ? 2 : framed ? 1 : 0)} \"{LoaderEnvironment.GameExecutablePath}\"";
                shown = OutsideSteam.Start(line);
                if (!shown) shown = RunWmi(Create(line, raw: true));
                RLog.Msg("[Launcher] restart helper " + (shown ? "started" : "failed"));
                Trace("helper " + (shown ? "started" : "failed"));
            }
            if (!shown)
            {
                // Steam runs the game in a job that takes its child processes down with it: the helpers are made by
                // WMI instead, outside the job (both in one go), and this only returns once they exist
                var create = Create(wait);
                if (cover is { } c && !LauncherWindow.Quiet) create += "; " + Create(SplashScript(c, picture, text, splashTitle));
                RunWmi(create);
            }
            // the menu goes once the splash stands where it was
            if (cover != null && (exe != null || !LauncherWindow.Quiet))
            {
                var until = Environment.TickCount64 + 4000;
                while (Environment.TickCount64 < until)
                {
                    if (up.WaitOne(0)) break;
                    var h = FindWindow(null, splashTitle);
                    if (h != IntPtr.Zero && IsWindowVisible(h)) break;
                    System.Threading.Thread.Sleep(30);
                }
                Trace(up.WaitOne(0) ? "stand-in up" : "stand-in not seen");
                System.Threading.Thread.Sleep(60);
            }
            RLog.Msg("[Launcher] restarting the game");
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] restart: " + e.Message);
        }
        Trace("ending");
        Session.End();
        // ended at once, like a closed process: Steam notices that right away (a normal exit takes it ~14 s)
        Process.GetCurrentProcess().Kill();
        Environment.Exit(0);
    }

    static string Create(string script, bool raw = false) =>
        "Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine='" +
        (raw ? script.Replace("'", "''") : "powershell.exe -NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script))) +
        "'} | Out-Null";

    static bool RunWmi(string create)
    {
        try
        {
            using var helper = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(create)),
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            return helper != null && helper.WaitForExit(15000) && helper.ExitCode == 0;
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] wmi: " + e.Message);
            return false;
        }
    }

    static readonly object helperGate = new();

    /// <summary>The restart helper, compiled once (Windows' own .NET Framework compiler) into the cache. Null if it cannot be.</summary>
    public static string HelperExe() => Compile("RestartHelper", "restart", "-target:winexe -r:System.Windows.Forms.dll -r:System.Drawing.dll");

    /// <summary>The sotfmm:// link helper (see LinkHelper.source).</summary>
    public static string LinkHelperExe() => Compile("LinkHelper", "link", "-target:winexe");

    static string Refs(string csc, string options)
    {
        var fw = Path.GetDirectoryName(csc);
        var names = new List<string> { "System.dll", "System.Core.dll" };
        names.AddRange(System.Text.RegularExpressions.Regex.Matches(options, @"-r:(\S+)").Select(m => m.Groups[1].Value));
        // (Wine/Proton: the compiler there is Mono's and that folder has no assemblies, "Metadata file ... could not be
        // found": by name, Mono finds its own)
        return string.Join(" ", names.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => Path.Combine(fw, n) is var full && File.Exists(full) ? $"-r:\"{full}\"" : $"-r:{n}"));
    }

    static string Compile(string resource, string prefix, string options)
    {
        lock (helperGate)
        {
            try
            {
                if (!OperatingSystem.IsWindows()) return null;
                using var stream = typeof(Speculative).Assembly.GetManifestResourceStream($"RedLoader.Launcher.{resource}.source");
                if (stream == null) return null;
                using var reader = new StreamReader(stream);
                var source = reader.ReadToEnd();
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(source)))[..10];
                var dir = Path.Combine(Catalog.CacheDir, "helper");
                var exe = Path.Combine(dir, $"{prefix}-{hash}.exe");
                if (File.Exists(exe)) return exe;
                var csc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
                if (!File.Exists(csc)) return null;
                Directory.CreateDirectory(dir);
                foreach (var old in Directory.GetFiles(dir, prefix + "-*")) try { File.Delete(old); } catch { }
                var src = Path.Combine(dir, $"{prefix}-{hash}.cs");
                File.WriteAllText(src, source);
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = csc,
                    // (references named from the framework folder: on some PCs csc's default ones were missing, so System's
                    // types were not found, or were looked for in .NET Core facades)
                    Arguments = $"-nologo -noconfig {Refs(csc, options)} {System.Text.RegularExpressions.Regex.Replace(options, @"-r:\S+", "")} -optimize -out:\"{exe}\" \"{src}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    // (Mono's compiler, the one Wine/Proton has there, says what failed on its error stream)
                    RedirectStandardError = true,
                });
                var errors = p?.StandardError.ReadToEndAsync();
                var output = p?.StandardOutput.ReadToEnd();
                p?.WaitForExit(30000);
                if (File.Exists(exe)) return exe;
                try { if (errors != null && errors.Wait(2000)) output = (output + " " + errors.Result).Trim(); } catch { }
                RLog.Error($"[Launcher] {prefix} helper did not compile: " + (output?.Length > 1500 ? output[..1500] : output));
                return null;
            }
            catch (Exception e)
            {
                RLog.Error($"[Launcher] {prefix} helper: " + e.Message);
                return null;
            }
        }
    }

    // Between this game ending and the next one's menu there is no window of ours: a picture of the menu as it was
    // stands in, where the menu was, until the new menu is up (made by WMI too, so it outlives this process).
    static string SplashScript((int x, int y, int w, int h) r, string picture, string text, string title)
    {
        var shot = picture != null && File.Exists(picture);
        var bg = (shot ? picture : Path.Combine(LoaderEnvironment.LoaderDirectory, "bg.png")).Replace("'", "''");
        return
            "Add-Type -AssemblyName System.Windows.Forms,System.Drawing; " +
            "Add-Type -Name W -Namespace U -MemberDefinition '[DllImport(\"user32.dll\", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string c, string n); [DllImport(\"user32.dll\")] public static extern bool IsWindowVisible(IntPtr h);'; " +
            $"$f = New-Object Windows.Forms.Form; $f.Text = '{title}'; $f.FormBorderStyle = 'None'; $f.StartPosition = 'Manual'; $f.ShowInTaskbar = $false; $f.TopMost = $true; $f.BackColor = 'Black'; " +
            $"$f.Bounds = New-Object Drawing.Rectangle({r.x}, {r.y}, {r.w}, {r.h}); " +
            $"if (Test-Path '{bg}') {{ $ms = New-Object IO.MemoryStream(,[IO.File]::ReadAllBytes('{bg}')); $f.BackgroundImage = [Drawing.Image]::FromStream($ms); $f.BackgroundImageLayout = 'Stretch' }}; " +
            // the picture already shows the menu's own message
            (shot ? "" :
                "$l = New-Object Windows.Forms.Label; $l.AutoSize = $true; $l.ForeColor = 'White'; $l.BackColor = 'Transparent'; " +
                $"$l.Font = New-Object Drawing.Font('Segoe UI', {Math.Max(12, r.h / 50)}); $l.Text = '{text}'; $l.Location = New-Object Drawing.Point({r.w / 16}, {r.h * 4 / 5}); $f.Controls.Add($l); ") +
            "$gone = $false; $end = [DateTime]::Now.AddSeconds(90); " +
            "$t = New-Object Windows.Forms.Timer; $t.Interval = 100; $t.Add_Tick({ $h = [U.W]::FindWindow('SotfModsLauncher', [NullString]::Value); " +
            "if ($h -eq [IntPtr]::Zero -or -not [U.W]::IsWindowVisible($h)) { $script:gone = $true } elseif ($script:gone) { $f.Close() }; if ([DateTime]::Now -gt $end) { $f.Close() } }); " +
            "$t.Start(); [void]$f.ShowDialog()";
    }

    [System.Runtime.InteropServices.DllImport("user32", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern IntPtr FindWindow(string c, string n);
    [System.Runtime.InteropServices.DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32")] static extern bool AllowSetForegroundWindow(int pid);

    /// <summary>A choice left by a restart (read once), or null.</summary>
    public static GameBridge.Start TakePending()
    {
        try
        {
            if (!File.Exists(PendingFile)) return null;
            var p = JsonSerializer.Deserialize<Pending>(File.ReadAllText(PendingFile));
            File.Delete(PendingFile);
            if (p == null) return null;
            AppliedWhy = p.Why;
            if (!p.Play) { ReopenScreen = p.Screen; return null; }
            var save = p.Save >= 0 ? Saves.List().FirstOrDefault(s => s.Id == p.Save && s.Multiplayer == p.Multiplayer) : null;
            if (p.Save >= 0 && save == null) return null;
            var server = p.Server == null ? null : JsonSerializer.Deserialize<ServerMods.Server>(p.Server, Fields);
            return new GameBridge.Start { Save = save, Multiplayer = p.Multiplayer, Join = p.Join, Lobby = p.Lobby, Server = server, Password = p.Password, Mode = p.Mode, What = save?.Name ?? p.What ?? "" };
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
