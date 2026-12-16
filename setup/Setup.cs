// SotF Mods Launcher Setup: installs the launcher the way the old Mods Manager installed RedLoader.
// It finds the game (the folder chosen before, Steam's uninstall entry, every Steam library on every drive), installs the
// Visual C++ runtime RedLoader needs when it is missing, downloads the latest launcher from GitHub (sha256 checked) and
// extracts it into the game folder. Optionally it excludes the game folder from Microsoft Defender (faster first start).
// Built with the C# compiler that ships with Windows (.NET Framework 4.8): see build-setup.bat.
// Command line (for scripts and tests): --game <folder>  --zip <launcher zip>  --auto (install at once, exit when done:
// exit code 0 ok, 1 failed)  --defender (tick the Defender box).
using System; using System.Collections.Generic; using System.Diagnostics; using System.Drawing; using System.IO; using System.IO.Compression;
using System.Linq; using System.Net; using System.Security.Cryptography; using System.Text; using System.Text.RegularExpressions;
using System.Threading.Tasks; using System.Web.Script.Serialization; using System.Windows.Forms; using Microsoft.Win32;

static class SetupApp {
    [STAThread] static int Main(string[] args) {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        var f = new SetupForm(args); Application.Run(f); return f.ExitCode;
    }
}

class SetupForm : Form {
    const string Repo = "ChoqueCastroLD/sotf-mods-launcher", AppId = "1326470", GameExe = "SonsOfTheForest.exe", Version = "1.0.1";
    static readonly Color Bg = C(0x141414), Panel = C(0x1E1E1E), Fg = C(0xEDEDED), Muted = C(0x9A9A9A), Red = C(0xC0392B), RedHover = C(0xE04A3A), Ok = C(0x5CB85C);
    static readonly string SavedFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"SotfModsLauncher\game-folder.txt");
    static readonly string ManagerSavedFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"SotfModsManager\game-folder.txt");

    readonly string zipArg; readonly bool auto; public int ExitCode = 1;
    readonly TextBox folder; readonly Label vcLine, launcherLine, status; readonly CheckBox defender; readonly ProgressBar bar; readonly Button go, change, close;
    bool busy, done;

    static Color C(int rgb) { return Color.FromArgb(rgb >> 16 & 255, rgb >> 8 & 255, rgb & 255); }

    public SetupForm(string[] args) {
        string gameArg = Arg(args, "--game"); zipArg = Arg(args, "--zip"); auto = args.Contains("--auto");
        Text = "SotF Mods Launcher Setup"; ClientSize = new Size(640, 400); FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen; BackColor = Bg; ForeColor = Fg; Font = new Font("Segoe UI", 10f);
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        Controls.Add(new Label { Text = "SotF Mods Launcher", Font = new Font("Segoe UI Semibold", 20f), Location = new Point(28, 20), AutoSize = true });
        Controls.Add(new Label { Text = "Mods, modpacks, profiles and servers, right in the game's menu.", ForeColor = Muted, Location = new Point(31, 62), AutoSize = true });

        Controls.Add(new Label { Text = "Game folder", ForeColor = Muted, Location = new Point(31, 104), AutoSize = true });
        folder = new TextBox { Location = new Point(32, 128), Width = 470, ReadOnly = true, BackColor = Panel, ForeColor = Fg, BorderStyle = BorderStyle.FixedSingle };
        change = Btn("Change", 510, 126, 98, Panel); change.Click += (s, e) => Browse();
        Controls.Add(folder);

        vcLine = Line(176); launcherLine = Line(204);
        defender = new CheckBox { Text = "Exclude the game folder from Microsoft Defender (faster first start, asks for admin rights)", ForeColor = Fg,
            Location = new Point(32, 240), AutoSize = true, Checked = args.Contains("--defender") };
        Controls.Add(defender);

        bar = new ProgressBar { Location = new Point(32, 290), Width = 576, Height = 8, Style = ProgressBarStyle.Continuous, Visible = false };
        status = new Label { Location = new Point(31, 304), Width = 580, Height = 40, ForeColor = Muted };
        Controls.Add(bar); Controls.Add(status);

        go = Btn("Install", 404, 348, 120, Red); go.Click += (s, e) => { if (done) Play(); else if (elevate) Elevate(); else Install(); };
        close = Btn("Close", 532, 348, 76, Panel); close.Click += (s, e) => Close();

        var game = HasGame(gameArg) ? Full(gameArg) : FindGame();
        SetGame(game);
        Shown += (s, e) => { if (auto) Install(); };
        FormClosing += (s, e) => { if (busy) e.Cancel = true; };
    }

    static string Arg(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
    Label Line(int y) { var l = new Label { Location = new Point(31, y), AutoSize = true, ForeColor = Fg }; Controls.Add(l); return l; }
    Button Btn(string text, int x, int y, int w, Color back) {
        var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, 34), FlatStyle = FlatStyle.Flat, BackColor = back, ForeColor = Fg, Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = back == Red ? RedHover : C(0x2A2A2A); Controls.Add(b); return b;
    }

    string Game { get { return folder.Text; } }
    bool Valid { get { return HasGame(Game); } }

    void SetGame(string dir) {
        folder.Text = dir ?? "";
        vcLine.Text = VcInstalled() ? "✔  Visual C++ runtime: installed" : "•  Visual C++ runtime: will be installed (Microsoft's official installer)";
        vcLine.ForeColor = VcInstalled() ? Ok : Fg;
        if (!Valid) { launcherLine.Text = "•  Choose the folder Sons of the Forest is installed in (the one with " + GameExe + ")."; launcherLine.ForeColor = RedHover; go.Enabled = false; Say("Sons of the Forest was not found. Press Change to choose its folder."); return; }
        var have = Installed(Game);
        launcherLine.ForeColor = Fg; go.Enabled = true;
        launcherLine.Text = have == "launcher" ? "•  The launcher is installed: it will be updated to the latest version"
            : have == "redloader" ? "•  RedLoader is installed: the launcher replaces it (your mods stay)" : "•  The launcher (RedLoader 0.8.6 with its menu) will be installed";
        Say("Your mods, saved games and settings stay as they are.");
    }

    // What is in the game folder now: "launcher", "redloader" or "".
    static string Installed(string game) {
        try { var dll = Path.Combine(game, @"_Redloader\net6\RedLoader.dll"); if (!File.Exists(dll)) return "";
            var bytes = File.ReadAllBytes(dll); var needle = Encoding.ASCII.GetBytes("LauncherWindow");
            for (int i = 0; i <= bytes.Length - needle.Length; i++) { int j = 0; while (j < needle.Length && bytes[i + j] == needle[j]) j++; if (j == needle.Length) return "launcher"; }
            return "redloader"; } catch { return ""; }
    }

    void Say(string text, bool bad = false) { status.Text = text; status.ForeColor = bad ? RedHover : Muted; }
    void Progress(string text, double part) { BeginInvoke((Action)(() => { Say(text); bar.Visible = true; bar.Value = Math.Max(0, Math.Min(100, (int)(part * 100))); })); }

    async void Install() {
        if (busy || !Valid) { if (auto) { ExitCode = 1; Close(); } return; }
        busy = true; go.Enabled = change.Enabled = close.Enabled = defender.Enabled = false;
        var game = Game;
        try {
            if (Running()) throw new Exception("Close Sons of the Forest first, then press Install again.");
            if (!VcInstalled()) await InstallVc();
            string zip = zipArg, version = null; var temp = zipArg == null;
            if (zip == null) { var got = await DownloadLauncher(); zip = got.Item1; version = got.Item2; }
            try { Progress("Installing the launcher into the game folder", 1); await Task.Run(() => Extract(zip, game)); }
            finally { if (temp) Try(() => File.Delete(zip)); }
            Save(game);
            if (zipArg == null || TestUrl != null) await Ping();
            if (defender.Checked) { Progress("Adding the Defender exclusion (Windows asks for permission)", 1); await Task.Run(() => Defender(game)); }
            done = true; ExitCode = 0;
            Say("The SotF Mods Launcher" + (version == null ? "" : " " + version) + " is installed. Press Play: the first start takes a few minutes (RedLoader prepares the game once), then the launcher's menu opens.");
            status.ForeColor = Ok; go.Text = "Play"; SetLines();
        } catch (UnauthorizedAccessException) {
            Say("Windows did not let Setup write to the game folder. Press Install to try again as administrator.", true);
            go.Text = "Install as admin"; elevate = true;
        } catch (Exception ex) { Say("Install failed: " + ex.Message, true); }
        finally { busy = false; go.Enabled = change.Enabled = close.Enabled = defender.Enabled = true; bar.Visible = false; }
        if (auto) Close();
    }
    bool elevate;
    void Elevate() {
        try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--game \"" + Game + "\"" + (defender.Checked ? " --defender" : "")) { Verb = "runas" }); Close(); }
        catch { Say("Install needs administrator rights for this folder.", true); }
    }
    void SetLines() { vcLine.Text = "✔  Visual C++ runtime: installed"; vcLine.ForeColor = Ok; launcherLine.Text = "✔  SotF Mods Launcher: installed"; launcherLine.ForeColor = Ok; }

    void Play() { if (!Running()) Process.Start("steam://rungameid/" + AppId); Close(); }

    // One anonymous request to sotf-mods.com after an install, so the site can count installer runs by its User-Agent
    // (no id, nothing about the PC). SOTFML_NO_TELEMETRY=1 turns it off. Tests: SOTFML_TELEMETRY_URL=http://127.0.0.1:<port>.
    static string TestUrl { get { var u = Environment.GetEnvironmentVariable("SOTFML_TELEMETRY_URL"); return u != null && u.StartsWith("http://127.0.0.1:") ? u.TrimEnd('/') : null; } }

    static async Task Ping() {
        if (Environment.GetEnvironmentVariable("SOTFML_NO_TELEMETRY") == "1") return;
        try { var req = (HttpWebRequest)WebRequest.Create(TestUrl != null ? TestUrl + "/setup" : "https://sotf-mods.com/api/v2/servers?limit=1"); req.UserAgent = "SotfModsLauncherSetup/" + Version;
            var answer = req.GetResponseAsync(); if (await Task.WhenAny(answer, Task.Delay(4000)) == answer) answer.Result.Dispose(); } catch { } // never in the way of the install
    }

    // ---- downloads ----
    static WebClient Web() { var w = new WebClient(); w.Headers["User-Agent"] = "SotfModsLauncherSetup/" + Version; return w; }

    async Task<string> Fetch(string url, string what, string ext) {
        var tmp = Path.Combine(Path.GetTempPath(), "sotfml-" + Path.GetRandomFileName() + ext);
        using (var w = Web()) {
            w.DownloadProgressChanged += (s, e) => { if (e.TotalBytesToReceive > 0) Progress(string.Format("Downloading {0}, {1:0.0} of {2:0.0} MB", what, e.BytesReceived / 1048576.0, e.TotalBytesToReceive / 1048576.0), e.BytesReceived / (double)e.TotalBytesToReceive); };
            try { await w.DownloadFileTaskAsync(url, tmp); } catch { Try(() => File.Delete(tmp)); throw; }
        }
        return tmp;
    }

    async Task InstallVc() {
        var exe = await Fetch("https://aka.ms/vs/17/release/vc_redist.x64.exe", "the Visual C++ runtime", ".exe");
        try {
            Progress("Installing the Visual C++ runtime (Windows asks for permission)", 1);
            int code = await Task.Run(() => { using (var p = Process.Start(exe, "/install /passive /norestart")) { p.WaitForExit(); return p.ExitCode; } });
            if (code != 0 && code != 1638 && code != 3010 && !VcInstalled()) throw new Exception("the Visual C++ runtime did not install (code " + code + ").");
        } finally { Try(() => File.Delete(exe)); }
    }

    // The latest release's SotF-Mods-Launcher-<version>.zip, checked against GitHub's sha256. Without the API (rate limit) the
    // release page's redirect gives the version and the zip is fetched without the checksum (still over HTTPS from GitHub).
    async Task<Tuple<string, string>> DownloadLauncher() {
        Progress("Looking for the latest launcher", 0);
        string url = null, digest = null, tag = null;
        try {
            string json; using (var w = Web()) json = await w.DownloadStringTaskAsync("https://api.github.com/repos/" + Repo + "/releases/latest");
            var rel = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
            tag = rel["tag_name"] as string;
            foreach (Dictionary<string, object> a in (System.Collections.ArrayList)rel["assets"]) {
                var n = (string)a["name"];
                if (n.StartsWith("SotF-Mods-Launcher-", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) {
                    url = (string)a["browser_download_url"]; object d; if (a.TryGetValue("digest", out d)) digest = d as string; break; }
            }
        } catch { }
        if (url == null) {
            var req = (HttpWebRequest)WebRequest.Create("https://github.com/" + Repo + "/releases/latest"); req.AllowAutoRedirect = false; req.UserAgent = "SotfModsLauncherSetup/" + Version;
            using (var r = (HttpWebResponse)await req.GetResponseAsync()) tag = Regex.Match(r.Headers["Location"] ?? "", @"/tag/([^/?#]+)$").Groups[1].Value;
            if (string.IsNullOrEmpty(tag)) throw new Exception("could not reach GitHub. Check your internet connection.");
            url = "https://github.com/" + Repo + "/releases/download/" + tag + "/SotF-Mods-Launcher-" + tag.TrimStart('v') + ".zip";
        }
        var zip = await Fetch(url, "the SotF Mods Launcher", ".zip");
        if (digest != null && digest.StartsWith("sha256:")) {
            string have; using (var sha = SHA256.Create()) using (var s = File.OpenRead(zip)) have = BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "").ToLowerInvariant();
            if (have != digest.Substring(7).ToLowerInvariant()) { Try(() => File.Delete(zip)); throw new Exception("the download is damaged (checksum). Try again."); }
        }
        return Tuple.Create(zip, tag == null ? null : tag.TrimStart('v'));
    }

    static void Extract(string zipFile, string game) { // into the game root; entries that would land outside it are skipped
        var root = Path.GetFullPath(game).TrimEnd('\\') + "\\";
        using (var zip = ZipFile.OpenRead(zipFile))
            foreach (var e in zip.Entries) {
                var dest = Path.GetFullPath(Path.Combine(root, e.FullName));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                if (e.Name == "") { Directory.CreateDirectory(dest); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)); e.ExtractToFile(dest, true);
            }
    }

    static void Defender(string game) {
        try { using (var p = Process.Start(new ProcessStartInfo("powershell", "-NoProfile -Command Add-MpPreference -ExclusionPath '" + game.Replace("'", "''") + "'") { Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })) p.WaitForExit(); }
        catch { } // declined: the first start is just slower
    }

    // ---- the game ----
    static bool Running() { return Process.GetProcessesByName("SonsOfTheForest").Length > 0; }
    static bool HasGame(string dir) { try { return !string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir.Trim(), GameExe)); } catch { return false; } }
    static string Full(string dir) { return Path.GetFullPath(dir.Trim()).TrimEnd('\\'); }
    static string Read(string file) { try { return File.Exists(file) ? File.ReadAllText(file).Trim() : null; } catch { return null; } }
    static void Save(string dir) { try { Directory.CreateDirectory(Path.GetDirectoryName(SavedFile)); File.WriteAllText(SavedFile, Full(dir)); } catch { } }

    static string FindGame() { var d = Candidates().FirstOrDefault(HasGame); return d == null ? "" : Full(d); }
    static IEnumerable<string> Candidates() { // the folder chosen before, Steam's uninstall entry, every Steam library, the usual folders on every drive
        yield return Read(SavedFile); yield return Read(ManagerSavedFile);
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 }) yield return Reg(RegistryHive.LocalMachine, view, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App " + AppId, "InstallLocation");
        foreach (var lib in Libraries()) foreach (var d in InLibrary(lib)) yield return d;
        foreach (var drive in Drives()) foreach (var lib in new[] { "SteamLibrary", "Steam", @"Games\SteamLibrary", @"Games\Steam", @"Program Files (x86)\Steam", @"Program Files\Steam" })
            yield return Path.Combine(drive, lib, @"steamapps\common\Sons Of The Forest");
    }
    static IEnumerable<string> InLibrary(string lib) {
        string dir = null;
        try { var acf = Path.Combine(lib, @"steamapps\appmanifest_" + AppId + ".acf"); var m = File.Exists(acf) ? Regex.Match(File.ReadAllText(acf), @"""installdir""\s+""([^""]+)""") : Match.Empty;
            if (m.Success) dir = Path.Combine(lib, @"steamapps\common", m.Groups[1].Value.Replace(@"\\", @"\")); } catch { }
        if (dir != null) yield return dir; yield return Path.Combine(lib, @"steamapps\common\Sons Of The Forest");
    }
    static List<string> Libraries() {
        var libs = new List<string>();
        foreach (var steam in new[] { Reg(RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", "SteamPath"),
                Reg(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath"), Reg(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Valve\Steam", "InstallPath") }) {
            if (string.IsNullOrWhiteSpace(steam)) continue; Add(libs, steam);
            try { foreach (var vdf in new[] { @"steamapps\libraryfolders.vdf", @"config\libraryfolders.vdf" }.Select(f => Path.Combine(steam, f)).Where(File.Exists))
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), @"""(?:path|\d+)""[ \t]+""((?:[^""\\\r\n]|\\.)+)""")) {
                        var v = m.Groups[1].Value.Replace(@"\\", @"\"); if (v.Contains(@":\") || v.StartsWith(@"\\")) Add(libs, v); } } catch { }
        }
        return libs;
    }
    static void Add(List<string> l, string d) { try { d = Path.GetFullPath(d.Replace('/', '\\')).TrimEnd('\\'); if (!l.Contains(d, StringComparer.OrdinalIgnoreCase)) l.Add(d); } catch { } }
    static string Reg(RegistryHive hive, RegistryView view, string key, string name) {
        try { using (var b = RegistryKey.OpenBaseKey(hive, view)) using (var k = b.OpenSubKey(key)) return k == null ? null : k.GetValue(name) as string; } catch { return null; } }
    static IEnumerable<string> Drives() { try { return DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName).ToList(); } catch { return new string[0]; } }
    static bool VcInstalled() { // Visual C++ 2015-2022 x64, needed by RedLoader's native part
        try { using (var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\X64")) return k != null && Equals(k.GetValue("Installed"), 1); } catch { return false; } }

    void Browse() { // the game folder; a Steam library, its steamapps or its common folder works too
        using (var d = new FolderBrowserDialog { Description = "Choose the Sons of the Forest folder (the one with " + GameExe + ")", SelectedPath = Valid ? Game : "" }) {
            if (d.ShowDialog(this) != DialogResult.OK) return; var pick = d.SelectedPath;
            var hit = new[] { pick, Path.Combine(pick, "Sons Of The Forest"), Path.Combine(pick, @"common\Sons Of The Forest") }.Concat(InLibrary(pick)).FirstOrDefault(HasGame);
            SetGame(hit != null ? Full(hit) : pick);
            if (hit != null) Save(hit);
        }
    }
    static void Try(Action a) { try { a(); } catch { } }
}
