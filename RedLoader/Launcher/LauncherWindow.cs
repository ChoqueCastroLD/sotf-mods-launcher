using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// SotF Mods Launcher: the game's title menu, shown by the loader before the game starts (Doorstop runs us before
/// Unity has a window). Drawn like the Modern UI title screen: the logo at the top left, the menu as a thin list
/// down the left with a white glow on the line in hand, and the option / mod / save pages as rows over a red and
/// black backdrop. CONTINUE and LOAD go straight into the world (the window stays up as the loading screen until the
/// player is in), OPTIONS edits the game's own settings file, MODS turns mods on and off before anything is loaded,
/// and the profile at the top right swaps saved games, settings and mods as a set.
/// Plain Win32 + GDI+ because the loader's CoreCLR has no WinForms/WPF.
/// </summary>
public static partial class LauncherWindow
{
    public enum Choice { Play, Vanilla, Quit }

    enum Screen { Title, Single, Multi, NewGame, Load, Options, Mods, Profiles, Servers, Loading }

    class Mod
    {
        public string Id, Name, Version, Author, Description;
        public bool On;
    }

    class Hit
    {
        public string Key;
        public float X, Y, W, H;
        public bool Nav;
        public Action Run, Left, Right;
        public Action<float> Drag;
        public bool Vertical;   // Drag gets the fraction down the hit instead of across
        public float DragAt(float x, float y) => Math.Clamp(Vertical ? (y - Y) / Math.Max(1, H) : (x - X) / Math.Max(1, W), 0, 1);
        public bool Contains(float x, float y) => x >= X && x < X + W && y >= Y && y < Y + H;
    }

    public static bool Active { get; private set; }

    static readonly ManualResetEventSlim Chosen = new(false);
    static Choice choice = Choice.Quit;
    static Screen screen = Screen.Title;
    static IntPtr hwnd, gdipToken, hero, logo;
    static WndProc proc;
    static int width, height, scroll, tab;
    static float progress, mx = -1, my = -1;
    static string status = "", loadingWhat = "", focus, described, confirm;
    static bool keyboard, animating, dragging;
    static Hit dragHit;
    static List<Mod> mods = new();
    static List<SaveInfo> saves = new(), hosted = new();
    // the Load and New Game pages serve single player or hosting, depending on where they were opened from
    static bool mp;
    static List<SaveInfo> Shown => mp ? hosted : saves;
    static HashSet<int> existing = new();
    // saved games per id: a single-player and a multiplayer save can have the same id
    static Dictionary<int, int> perId = new();
    static int SaveCount(Profiles.Profile p) => p.Saves.Distinct().Sum(id => perId.TryGetValue(id, out var n) ? n : 0);
    static List<Hit> hits = new(), drawn = new();
    static readonly Dictionary<string, float> anim = new();
    static readonly Stopwatch clock = Stopwatch.StartNew();
    static double lastFrame;
    static string editing, editText = ""; // "new" / "rename" while a profile name is typed
    static bool editFresh;                  // editText is still the suggested name: the first key replaces it

    static float S => height / 1080f;

    // ---------------------------------------------------------------- public api

    /// <summary>Skip for dedicated servers, -batchmode, --no-launcher, REDLOADER_NO_LAUNCHER or show_launcher = false.</summary>
    /// <summary>--launcher-quiet (tests while someone uses the PC): the menu and the game stay off-screen, never take
    /// the focus and the game stays muted. Driven by messages and PrintWindow only.</summary>
    public static readonly bool Quiet = Environment.GetCommandLineArgs().Any(a => a.Equals("--launcher-quiet", StringComparison.OrdinalIgnoreCase));

    public static bool ShouldShow()
    {
        if (LoaderEnvironment.IsDedicatedServer || !OperatingSystem.IsWindows()) return false;
        if (!CorePreferences.ShowLauncher.Value) return false;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REDLOADER_NO_LAUNCHER"))) return false;
        var args = Environment.GetCommandLineArgs();
        return !args.Any(a => a.Equals("-batchmode", StringComparison.OrdinalIgnoreCase)
                              || a.Equals("--no-launcher", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Opens the launcher on its own thread and returns at once: the game starts behind the menu.</summary>
    public static void Open()
    {
        Active = true;
        pending = Speculative.TakePending();
        var thread = new Thread(WindowThread) { IsBackground = true, Name = "SotF Mods Launcher" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>Back at the title after playing (game thread): the menu opens again over the game, on its title page.</summary>
    public static void Reopen()
    {
        if (Active) return;
        Chosen.Reset();
        Ready.Reset();
        choice = Choice.Quit;
        screen = Screen.Title;
        fade = -1;
        coverOwner = IntPtr.Zero;
        progress = 0;
        status = loadingWhat = "";
        focus = described = confirm = editing = null;
        scroll = 0;
        reopened = true;
        Open();
    }

    static bool reopened, animTimer;
    const uint QuietEx = 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW

    static GameBridge.Start pending;
    static readonly ManualResetEventSlim Ready = new(false);

    /// <summary>The launcher has read the profile and the mods (the game reads them right after).</summary>
    public static void WaitReady() => Ready.Wait(15000);

    /// <summary>PLAY was pressed (or the window is gone): the game may show itself and carry out <see cref="GameBridge.Request"/>.</summary>
    public static bool Played => Chosen.IsSet && choice == Choice.Play;

    public static void SetProgress(float value)
    {
        progress = Math.Clamp(value, 0, 1);
        Redraw();
    }

    /// <summary>A line under the join's loading (in the lobby, waiting for its host...).</summary>
    public static void SetJoinNote(string text)
    {
        joinNote = text ?? "";
        Redraw();
    }

    static string joinNote = "";

    /// <summary>A join did not work (any thread): the menu is the menu again, on the servers page, with why.</summary>
    public static void BackFromJoin(string reason)
    {
        if (hwnd == IntPtr.Zero) return;
        OnUi(() =>
        {
            KillTimer(hwnd, (IntPtr)1);
            KillTimer(hwnd, (IntPtr)2);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            Chosen.Reset();
            choice = Choice.Quit;
            joinNote = loadingWhat = "";
            progress = 0;
            // back where the join was asked for: the title's PLAY ON, or the servers page
            Go(joinFromTitle ? Screen.Title : Screen.Servers);
            status = reason == null ? "" : "Could not join: " + reason;
            // a password that no longer works is forgotten, so PLAY ON asks for it again
            var badPassword = reason != null && reason.Contains("password", StringComparison.OrdinalIgnoreCase) && lastJoin != null;
            if (badPassword && Profiles.ForgetPassword(Favorites.KeyOf(lastJoin)))
                status += "  (the saved password was forgotten)";
            // and the password is asked for again right there
            if (badPassword && lastJoin.Dedicated && lastJoin.Locked && (joinFromTitle ? Profiles.Active.Menu.HasServer : srvSel == lastJoin.Key))
            {
                passFor = lastJoin;
                editing = "srv:pass";
                editText = "";
            }
            Redraw();
        });
    }

    public static void SetStatus(string text)
    {
        status = text ?? "";
        Redraw();
    }

    /// <summary>Closes the launcher with a short fade and hands the focus to the game's window. Any thread.</summary>
    public static void Close()
    {
        if (hwnd != IntPtr.Zero) PostMessage(hwnd, WM_APP + 1, IntPtr.Zero, IntPtr.Zero);
        Active = false;
    }

    static int fade = -1;
    static long nextGuard;
    static string lastState;

    static IntPtr coverOwner;

    // While the game loads behind it the launcher is what you see of the game: once Unity's window exists the launcher
    // becomes owned by it, so it always sits right above the game (never above other apps the player switches to),
    // follows it when it is minimised and restored, and is put back up if Unity minimises it while starting.
    static void GuardCover()
    {
        var now = Environment.TickCount64;
        if (now < nextGuard) return;
        nextGuard = now + 250;
        var game = FindGameWindow();
        if (game != IntPtr.Zero && game != coverOwner)
        {
            coverOwner = game;
            SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, game);
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        if (game != IntPtr.Zero && !IsIconic(game))
        {
            if (IsIconic(hwnd)) ShowWindow(hwnd, 4); // SW_SHOWNOACTIVATE
            // the game's window (hidden under the menu) is centred under the menu, so the menu never jumps and the game
            // shows up right where the menu was; moved, never resized
            if (!Quiet && GetWindowRect(game, out var gr) && GetWindowRect(hwnd, out var lr))
            {
                int x = (lr.l + lr.r - (gr.r - gr.l)) / 2, y = (lr.t + lr.b - (gr.b - gr.t)) / 2;
                if (Math.Abs(x - gr.l) > 1 || Math.Abs(y - gr.t) > 1) SetWindowPos(game, IntPtr.Zero, x, y, 0, 0, SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOSIZE | 0x4000); // SWP_ASYNCWINDOWPOS
            }
        }
        var state = $"iconic={IsIconic(hwnd)} owned={coverOwner != IntPtr.Zero} game={(game != IntPtr.Zero ? (IsIconic(game) ? "min" : "up") : "none")} front={(GetForegroundWindow() == hwnd ? "launcher" : GetForegroundWindow() == game ? "game" : "other")}";
        if (state != lastState) { lastState = state; RLog.Msg("[Launcher] cover: " + state); }
    }

    // window thread: fade out over ~0.3 s, then close
    static void FadeStep()
    {
        if (fade < 0)
        {
            var game = FindGameWindow();
            if (game != IntPtr.Zero && !Quiet) SetForegroundWindow(game);
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, (IntPtr)((long)GetWindowLongPtr(hwnd, GWL_EXSTYLE) | WS_EX_LAYERED));
            fade = 255;
            SetTimer(hwnd, (IntPtr)4, 15, IntPtr.Zero);
        }
        fade -= 40;
        if (fade <= 0)
        {
            KillTimer(hwnd, (IntPtr)4);
            PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            return;
        }
        SetLayeredWindowAttributes(hwnd, 0, (byte)fade, LWA_ALPHA);
    }

    // ---- the windowed menu's place on the screen, kept across starts (cache/window.txt: x y w h)

    static string PlaceFile => Path.Combine(Catalog.CacheDir, "window.txt");

    /// <summary>A captioned window (the game is windowed), not the full-screen one.</summary>
    static bool Framed => hwnd != IntPtr.Zero && ((long)GetWindowLongPtr(hwnd, GWL_STYLE) & WS_CAPTION) == WS_CAPTION;

    static void KeepPlace()
    {
        try
        {
            if (Quiet || !Framed || IsIconic(hwnd) || !GetWindowRect(hwnd, out var r)) return;
            Directory.CreateDirectory(Catalog.CacheDir);
            File.WriteAllText(PlaceFile, $"{r.l} {r.t} {r.r - r.l} {r.b - r.t}");
        }
        catch { }
    }

    static (int x, int y)? KeptPlace(int w, int h)
    {
        try
        {
            if (!File.Exists(PlaceFile)) return null;
            var v = File.ReadAllText(PlaceFile).Split(' ').Select(int.Parse).ToArray();
            // only for the same size, and only if its title bar is still on a screen
            if (v.Length < 4 || v[2] != w || v[3] != h) return null;
            if (MonitorFromPoint(new POINT { x = v[0] + w / 2, y = v[1] + 10 }, 0) == IntPtr.Zero) return null;
            return (v[0], v[1]);
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [DllImport("user32")] static extern IntPtr MonitorFromPoint(POINT p, uint flags);

    static IntPtr FindGameWindow()
    {
        var pid = (uint)Environment.ProcessId;
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var p);
            if (p != pid || h == hwnd || !IsWindowVisible(h)) return true;
            var cls = new System.Text.StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() != "UnityWndClass") return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    static void Redraw()
    {
        if (hwnd != IntPtr.Zero) InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    static void Pick(Choice c, SaveInfo save = null, GameBridge.Start start = null)
    {
        if (c != Choice.Quit && Catalog.Working)
        {
            status = "Wait for the downloads to finish, then press play.";
            return;
        }
        GameOptions.Save();
        if (c != Choice.Quit) Profiles.Snapshot();
        choice = c;
        GameBridge.Request = start ?? (save != null ? new GameBridge.Start { Save = save, Multiplayer = save.Multiplayer, What = save.Name } : null);
        var r = GameBridge.Request;
        Telemetry.MenuClosed(c == Choice.Quit ? "quit" : c == Choice.Vanilla ? "vanilla" : r == null ? "title"
            : r.Join ? (r.Server != null ? "join_server" : "join") : r.Save != null ? (r.Multiplayer ? "host_save" : "load_save")
            : r.Mode != null ? (r.Multiplayer ? "host_new" : "new_game") : "play");
        if (c == Choice.Play) LoadEta.Picked();
        if (c == Choice.Quit)
        {
            // the game behind the menu was never shown: nothing of it to keep
            Session.End();
            // ended at once: Steam sees it gone right away and the game can be started again at once
            System.Diagnostics.Process.GetCurrentProcess().Kill();
            Environment.Exit(0);
        }
        // the game is already loading the preloaded save and something else was chosen: a fresh start (once it is in
        // the world it goes back to its title instead: GameBridge.BackToTitle)
        if (c == Choice.Play && (Speculative.NeedsRestart() || !GameBridge.Matches(GameBridge.Request) && !GameBridge.InWorld))
        {
            screen = Screen.Loading;
            var why = Speculative.Why();
            loadingWhat = why != "" ? "Restarting: " + why : "Restarting the game for this choice";
            Redraw();
            UpdateWindow(hwnd);
            KeepPlace();
            Speculative.Restart(GameBridge.Request, null, GetWindowRect(hwnd, out var pr) ? (pr.l, pr.t, pr.r - pr.l, pr.b - pr.t) : null, SaveCover(), Framed);
        }
        if (c == Choice.Play)
        {
            GameBridge.PlayedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            screen = Screen.Loading;
            loadingWhat = GameBridge.Request?.What ?? "";
            // keep the loading screen above the game window while Unity starts and loads behind it
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            SetTimer(hwnd, (IntPtr)1, 33, IntPtr.Zero);
            SetTimer(hwnd, (IntPtr)2, 300_000, IntPtr.Zero); // never get stuck on top
            Redraw();
        }
        Chosen.Set();
    }

    static void Go(Screen s)
    {
        var leaving = screen;
        if (screen == Screen.Options) GameOptions.Save();
        // done with mods or settings: the game behind the menu restarts with them now, not at PLAY
        if (leaving is Screen.Mods or Screen.Options && s != leaving && s != Screen.Loading) ApplyChanges(s);
        screen = s;
        if (s != leaving) Telemetry.Count("page." + s);
        focus = described = confirm = editing = null;
        dropOpen = false;
        scroll = 0;
        anim["scroll"] = 0;
        selKey = null;
        gallery = 0;
        status = "";
        if (s == Screen.Mods) { mods = ReadMods(); Catalog.RescanSoon(); }
        if (s == Screen.Servers && leaving != Screen.Servers) RefreshServers();
        if (s is Screen.Load or Screen.Title or Screen.Single or Screen.Multi or Screen.Profiles) LoadSaves();
        if (s != Screen.Options) modSettings = null;
        if (s == Screen.Options) GameOptions.Load();
        Redraw();
    }

    /// <summary>The game said where its saves are (any thread): the lists are read again on the window thread.</summary>
    internal static void SavesChanged() => Post(() => { LoadSaves(); Redraw(); });

    static void LoadSaves()
    {
        var p = Profiles.Active;
        var all = Saves.List();
        existing = all.Select(x => x.Id).ToHashSet();
        perId = all.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => x.Count());
        saves = all.Where(x => !x.Multiplayer && Profiles.Owns(p, x.Id)).ToList();
        hosted = all.Where(x => x.Multiplayer && Profiles.Owns(p, x.Id)).ToList();
    }

    // ---------------------------------------------------------------- window thread

    static void WindowThread()
    {
        try
        {
            SetThreadDpiAwarenessContext((IntPtr)(-4)); // per monitor v2, this thread only
            uiThread = Environment.CurrentManagedThreadId;
            // once per process: the menu may open again after the player quits to the title
            if (gdipToken == IntPtr.Zero)
            {
                var input = new GdiplusStartupInput { GdiplusVersion = 1 };
                GdiplusStartup(out gdipToken, ref input, IntPtr.Zero);
                LoadArt();
            }
            try
            {
                GameOptions.Load();
                MigrateDisabled();
                Profiles.ImportManager();
                Profiles.Claim();
                LoadSaves();
                mods = ReadMods();
                SetAsideBlocked();
                WakeLibraries();
                Telemetry.MenuOpened(mods.Select(m => (m.Id, m.Version, m.On)).ToList(), Profiles.FirstRun, Profiles.All.Count);
            }
            catch (Exception e) { RLog.Error("[Launcher] " + e); }
            finally { Ready.Set(); }
            // a sotfmm:// link that came before the list from sotf-mods.com is opened when it arrives
            Catalog.Changed = () => { Redraw(); if (pendingLink != null) Post(TryLink); if (!librariesAsked && Catalog.Mods.Count > 0) Post(InstallMissingLibraries); };
            Pictures.Changed = Redraw;
            ServerMods.Changed = Redraw;
            Catalog.Start();

            // the window class keeps this delegate's pointer: made once, never collected
            proc ??= WindowProc;
            var hInst = GetModuleHandle(null);
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
                hInstance = hInst,
                hCursor = LoadCursor(IntPtr.Zero, IDC_ARROW),
                hIcon = ExtractIcon(hInst, LoaderEnvironment.GameExecutablePath, 0),
                lpszClassName = "SotfModsLauncher",
            };
            RegisterClassEx(ref wc);

            // Same window mode as the game: a captioned window of the game's resolution, or the whole screen.
            int sw = GetSystemMetrics(0), sh = GetSystemMetrics(1);
            var (rw, rh) = GameOptions.Resolution;
            width = sw;
            height = sh;
            if (GameOptions.Windowed && rw > 0 && rh > 0 && rw <= sw && rh <= sh)
            {
                const uint style = WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX | WS_VISIBLE;
                width = rw;
                height = rh;
                var r = new RECT { r = rw, b = rh };
                AdjustWindowRectEx(ref r, style, false, 0);
                int x = (sw - (r.r - r.l)) / 2, y = Math.Max(0, (sh - (r.b - r.t)) / 2);
                // where the player last had it (a restart for changes reopens it right there)
                if (!Quiet && KeptPlace(r.r - r.l, r.b - r.t) is { } kept) (x, y) = kept;
                if (Quiet) x = GetSystemMetrics(76) - (r.r - r.l) - 100;
                hwnd = CreateWindowEx(Quiet ? QuietEx : 0, "SotfModsLauncher", "Sons Of The Forest", style, x, y, r.r - r.l, r.b - r.t, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            }
            else
            {
                hwnd = CreateWindowEx(Quiet ? QuietEx : 0, "SotfModsLauncher", "Sons Of The Forest", WS_POPUP | WS_VISIBLE, Quiet ? GetSystemMetrics(76) - width - 100 : 0, 0, width, height, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            }
            SetTimer(hwnd, (IntPtr)5, 500, IntPtr.Zero);
            Speculative.Trace("menu window up");
            if (reopened)
            {
                // the game's window is up already: the menu is owned by it, so it always sits right above it
                nextGuard = 0;
                GuardCover();
            }
            if (!Quiet) SetForegroundWindow(hwnd);
            // the last PLAY needed a restart: carry it out straight away
            if (pending != null) Pick(Choice.Play, pending.Save, pending);
            // a restart that applied menu changes: back on the page it was made from
            else if (Speculative.ReopenScreen != null && Enum.TryParse<Screen>(Speculative.ReopenScreen, out var back) && back != Screen.Loading) Go(back);
            // a sotfmm:// link from sotf-mods.com, now or while the menu is up
            SetUpLinks();

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception e)
        {
            RLog.Error("Launcher window failed: " + e);
        }
        finally
        {
            hwnd = IntPtr.Zero;
            Active = false;
            Ready.Set();
            if (!Chosen.IsSet) { choice = Choice.Play; Chosen.Set(); } // window died: just show the game
        }
    }

    static volatile string pendingBackdrop;
    static IntPtr heroPixels;
    static bool heroIsTitle;

    /// <summary>A new picture of the game's title scene (any thread): the title page shows it.</summary>
    public static void SetBackdrop(string path)
    {
        pendingBackdrop = path;
        if (hwnd != IntPtr.Zero) PostMessage(hwnd, WM_APP + 3, IntPtr.Zero, IntPtr.Zero);
    }

    // window thread: the picture is read into memory (the file stays free for the next one)
    static bool UseBackdrop(string path)
    {
        if (TitleShot.Read(path) is not { } p) return false;
        var mem = Marshal.AllocHGlobal(p.bgra.Length);
        Marshal.Copy(p.bgra, 0, mem, p.bgra.Length);
        if (GdipCreateBitmapFromScan0(p.w, p.h, p.w * 4, 0x22009, mem, out var img) != 0) { Marshal.FreeHGlobal(mem); return false; } // 32bpp RGB
        if (hero != IntPtr.Zero) GdipDisposeImage(hero);
        if (heroPixels != IntPtr.Zero) Marshal.FreeHGlobal(heroPixels);
        hero = img;
        heroPixels = mem;
        heroIsTitle = true;
        // the title page's backdrop layer is drawn again with it
        if (titleBg != IntPtr.Zero) { DeleteObject(titleBg); titleBg = IntPtr.Zero; }
        return true;
    }

    static void LoadArt()
    {
        // Art comes from the player's own Steam library cache, nothing of the game is redistributed.
        var steam = (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string)?.Replace('/', '\\');
        var cache = steam == null ? "" : Path.Combine(steam, "appcache", "librarycache", "1326470");
        // the game's own title scene as last seen with this profile, or Steam's library picture
        // (the player's own pictures from OPTIONS › LAUNCHER come first)
        if (CustomArt.Get(CustomArt.Background) is { } bg) hero = LoadImage(bg);
        if (hero == IntPtr.Zero) try { UseBackdrop(TitleShot.PathForActive); } catch { }
        if (hero == IntPtr.Zero) hero = LoadImage(Path.Combine(cache, "library_hero.jpg"));
        if (hero == IntPtr.Zero) hero = LoadImage(Path.Combine(LoaderEnvironment.LoaderDirectory, "bg.png"));
        if (CustomArt.Get(CustomArt.Logo) is { } lg) logo = LoadImage(lg);
        if (logo == IntPtr.Zero) logo = LoadImage(Path.Combine(cache, "logo.png"));
    }

    // ---- the player's own logo / background (OPTIONS › LAUNCHER), window thread

    /// <summary>Opens the Windows picture box; the picked picture is kept and shown at once.</summary>
    static void ChoosePicture(string kind)
    {
        var file = FileDialog(false, "", "Pictures (*.png;*.jpg;*.jpeg;*.bmp;*.gif)\0*.png;*.jpg;*.jpeg;*.bmp;*.gif\0\0",
            kind == CustomArt.Logo ? "Choose a title logo" : "Choose a title background", Environment.SpecialFolder.MyPictures);
        if (file != null) UsePicture(kind, file);
    }

    static void UsePicture(string kind, string file)
    {
        // read first: a file GDI+ cannot open is refused and the current picture stays
        var test = LoadImage(file);
        if (test == IntPtr.Zero) { Catalog.Tell("Not a picture the launcher can read: " + Path.GetFileName(file), true); return; }
        GdipGetImageWidth(test, out var w);
        GdipGetImageHeight(test, out var h);
        GdipDisposeImage(test);
        try
        {
            Release(kind);
            CustomArt.Set(kind, file);
            RLog.Msg($"[Launcher] custom {kind}: {Path.GetFileName(file)} ({w}x{h})");
            Catalog.Tell($"Title {kind} set to {Path.GetFileName(file)}");
        }
        catch (Exception e) { Catalog.Tell($"Could not keep the picture: {e.Message}", true); }
        Reload(kind);
    }

    static void ResetPicture(string kind)
    {
        if (CustomArt.Get(kind) == null) return;
        Release(kind);
        CustomArt.Clear(kind);
        RLog.Msg($"[Launcher] custom {kind} removed: the game's own is used");
        Reload(kind);
    }

    // the picture in use is let go (GDI+ keeps its file open)
    static void Release(string kind)
    {
        ref var img = ref kind == CustomArt.Logo ? ref logo : ref hero;
        if (img != IntPtr.Zero) GdipDisposeImage(img);
        img = IntPtr.Zero;
        if (kind == CustomArt.Background)
        {
            if (heroPixels != IntPtr.Zero) Marshal.FreeHGlobal(heroPixels);
            heroPixels = IntPtr.Zero;
            heroIsTitle = false;
        }
    }

    static void Reload(string kind)
    {
        Release(kind);
        var steam = (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string)?.Replace('/', '\\');
        var cache = steam == null ? "" : Path.Combine(steam, "appcache", "librarycache", "1326470");
        if (kind == CustomArt.Logo)
        {
            if (CustomArt.Get(kind) is { } lg) logo = LoadImage(lg);
            if (logo == IntPtr.Zero) logo = LoadImage(Path.Combine(cache, "logo.png"));
        }
        else
        {
            if (CustomArt.Get(kind) is { } bg) hero = LoadImage(bg);
            if (hero == IntPtr.Zero) try { UseBackdrop(TitleShot.PathForActive); } catch { }
            if (hero == IntPtr.Zero) hero = LoadImage(Path.Combine(cache, "library_hero.jpg"));
            if (hero == IntPtr.Zero) hero = LoadImage(Path.Combine(LoaderEnvironment.LoaderDirectory, "bg.png"));
        }
        if (titleBg != IntPtr.Zero) { DeleteObject(titleBg); titleBg = IntPtr.Zero; }
        Redraw();
    }

    static IntPtr LoadImage(string path)
    {
        if (!File.Exists(path)) return IntPtr.Zero;
        return GdipLoadImageFromFile(path, out var img) == 0 ? img : IntPtr.Zero;
    }

    static readonly Dictionary<string, IntPtr> Thumbs = new();

    static IntPtr Thumb(string path)
    {
        if (!Thumbs.TryGetValue(path, out var img)) Thumbs[path] = img = LoadImage(path);
        return img;
    }

    // ---------------------------------------------------------------- input

    static IntPtr WindowProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return (IntPtr)1;
            case WM_PAINT:
                Paint(h);
                return IntPtr.Zero;
            case 0x0232: // WM_EXITSIZEMOVE: the player moved the window, it opens there next time
                KeepPlace();
                break;
            case WM_SIZE:
            {
                // the game's resolution changed under it, or a test sized it: everything is laid out for the new size
                int nw = (int)((long)l & 0xFFFF), nh = (int)(((long)l >> 16) & 0xFFFF);
                if (nw > 0 && nh > 0 && (nw != width || nh != height)) { width = nw; height = nh; Redraw(); }
                return IntPtr.Zero;
            }
            case WM_MOUSEMOVE:
            {
                float x = (short)(l.ToInt64() & 0xFFFF), y = (short)((l.ToInt64() >> 16) & 0xFFFF);
                if (x != mx || y != my) keyboard = false;
                mx = x;
                my = y;
                if (dragging && dragHit?.Drag != null) dragHit.Drag(dragHit.DragAt(x, y));
                Redraw();
                return IntPtr.Zero;
            }
            case WM_LBUTTONDOWN:
            {
                var hit = At(mx, my);
                if (screen != Screen.Loading && hit?.Drag != null)
                {
                    dragging = true;
                    dragHit = hit;
                    SetCapture(h);
                    hit.Drag(hit.DragAt(mx, my));
                    Redraw();
                }
                return IntPtr.Zero;
            }
            case WM_LBUTTONUP:
                if (dragging)
                {
                    dragging = false;
                    dragHit = null;
                    ReleaseCapture();
                }
                else if (screen != Screen.Loading)
                {
                    var hit = At(mx, my);
                    if (dropOpen && hit?.Key.StartsWith("dd:") != true && hit?.Key != "chip") { dropOpen = false; editing = null; confirm = null; }
                    else hit?.Run?.Invoke();
                }
                Redraw();
                return IntPtr.Zero;
            case WM_RBUTTONUP:
                if (screen != Screen.Loading)
                {
                    var hit = At(mx, my);
                    if (hit?.Left != null) hit.Left();
                    else Back();
                }
                Redraw();
                return IntPtr.Zero;
            case WM_MOUSEWHEEL:
                scroll -= Math.Sign((short)((w.ToInt64() >> 16) & 0xFFFF));
                Redraw();
                return IntPtr.Zero;
            case WM_KEYDOWN:
                Key((int)w);
                return IntPtr.Zero;
            case WM_CHAR:
                if (editing != null)
                {
                    var c = (char)w;
                    // a suggested name ("Profile 3", the old name) is replaced by the first key, like selected text
                    if (editFresh && (c == '\b' || !char.IsControl(c))) editText = "";
                    editFresh = false;
                    if (c == '\b') { if (editText.Length > 0) editText = editText[..^1]; }
                    else if (!char.IsControl(c) && editText.Length < (editing.StartsWith("srv:") ? 64 : 24)) editText += c;
                    Redraw();
                }
                else if (Typing)
                {
                    var c = (char)w;
                    if (c == '\b') { if (search.Length > 0) search = search[..^1]; }
                    else if (!char.IsControl(c) && search.Length < 40 && !(c == ' ' && search.Length == 0)) search += c;
                    scroll = 0;
                    selKey = null;
                    Redraw();
                }
                return IntPtr.Zero;
            case WM_APP:
                while (uiQueue.TryDequeue(out var job)) job();
                Redraw();
                return IntPtr.Zero;
            case WM_APP + 6:
                SwitchFinished();
                return IntPtr.Zero;
            case WM_APP + 3:
                if (pendingBackdrop != null && CustomArt.Get(CustomArt.Background) != null) pendingBackdrop = null;
                if (pendingBackdrop is { } bd) { pendingBackdrop = null; var ok = UseBackdrop(bd); RLog.Msg("[Launcher] title picture " + (ok ? "shown" : "not readable")); if (ok) Redraw(); }
                return IntPtr.Zero;
            case WM_APP + 1:
                if (fade < 0) FadeStep();
                return IntPtr.Zero;
            case WM_TIMER:
                if (w == (IntPtr)2) { Close(); return IntPtr.Zero; }
                if (w == (IntPtr)4) { FadeStep(); return IntPtr.Zero; }
                // the preload indicator moves on twice a second while the profile preloads
                if (w == (IntPtr)5) { if (screen is Screen.Title or Screen.Single or Screen.Multi or Screen.NewGame && GameBridge.Preloaded != null && !Played || Speculative.AppliedWhy != null && (appliedSince == 0 || Since(appliedSince) < NoteSeconds + 1)) Redraw(); return IntPtr.Zero; }
                if (w == (IntPtr)1 && screen == Screen.Loading && fade < 0) GuardCover();
                Redraw();
                return IntPtr.Zero;
            case WM_CLOSE:
                LogFrames();
                if (!Chosen.IsSet) Pick(Choice.Quit);
                DestroyWindow(h);
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(h, msg, w, l);
    }

    static Hit At(float x, float y)
    {
        for (int i = drawn.Count - 1; i >= 0; i--)
            if (drawn[i].Contains(x, y)) return drawn[i];
        return null;
    }

    static void Back()
    {
        if (editing != null) { editing = null; return; }
        if (dropOpen) { dropOpen = false; confirm = null; return; }
        if (screen == Screen.Mods && search != "" && modsTab is 1 or 3) { search = ""; scroll = 0; selKey = null; return; }
        // a mod's settings go back to its page
        if (screen == Screen.Options && modSettings != null) { modSettings = null; Go(Screen.Mods); return; }
        switch (screen)
        {
            case Screen.Title: break;
            case Screen.Load: case Screen.NewGame: Go(mp ? Screen.Multi : Screen.Single); break;
            case Screen.Servers: Go(Screen.Multi); break;
            default: Go(Screen.Title); break;
        }
    }

    static void Key(int vk)
    {
        if (screen == Screen.Loading)
        {
            if (vk == 0x1B && GameBridge.Joining) { joinNote = "Leaving..."; Redraw(); GameBridge.CancelJoin(); }
            return;
        }
        if (editing != null)
        {
            if (vk == 0x0D) CommitEdit();
            else if (vk == 0x1B) editing = null;
            Redraw();
            return;
        }
        // letters, digits, space and backspace go to the search (WM_CHAR types them)
        if (Typing && (vk == 0x08 || vk == 0x20 || vk is >= 0x30 and <= 0x5A || vk is >= 0x60 and <= 0x6F || vk is >= 0xBA and <= 0xE2)) return;
        var nav = drawn.Where(x => x.Nav && (!dropOpen || x.Key.StartsWith("dd:"))).ToList();
        int pos = nav.FindIndex(x => x.Key == focus);
        if (pos < 0 && !keyboard) pos = nav.FindIndex(x => x.Contains(mx, my));
        var cur = pos >= 0 ? nav[pos] : null;
        switch (vk)
        {
            case 0x26: // up
                if (nav.Count > 0) focus = nav[pos <= 0 ? nav.Count - 1 : pos - 1].Key;
                keyboard = true;
                break;
            case 0x28: // down
                if (nav.Count > 0) focus = nav[pos < 0 || pos >= nav.Count - 1 ? 0 : pos + 1].Key;
                keyboard = true;
                break;
            case 0x25: cur?.Left?.Invoke(); break;
            case 0x27: (cur?.Right ?? cur?.Run)?.Invoke(); break;
            case 0x0D: case 0x20: cur?.Run?.Invoke(); break;
            case 0x1B: case 0x08: Back(); break;
            case 0x09: // tab: next options tab
                if (screen == Screen.Options) { tab++; scroll = 0; }
                if (screen == Screen.Mods) SetModsTab((modsTab + 1) % ModTabs.Length);
                break;
        }
        Redraw();
    }

    // ---------------------------------------------------------------- mods

    // Same layout RedLoader uses: Mods/<Id>.dll (+ .pdb) and an optional Mods/<Id>/ folder with manifest.json.
    // Disabled mods live in Mods-disabled next to it, untouched by the loader.
    static string Disabled => Path.Combine(LoaderEnvironment.GameRootDirectory, "Mods-disabled");

    internal static List<(string id, bool on)> ReadModStates() => ReadMods().Select(m => (m.Id, m.On)).ToList();

    static List<Mod> ReadMods()
    {
        var list = new List<Mod>();
        foreach (var (root, on) in new[] { (Catalog.ModsDir, true), (Disabled, false) })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dll in Directory.GetFiles(root, "*.dll"))
            {
                var mod = new Mod { Id = Path.GetFileNameWithoutExtension(dll), On = on, Version = "", Author = "", Description = "" };
                mod.Name = mod.Id;
                var manifest = Path.Combine(root, mod.Id, "manifest.json");
                try
                {
                    if (File.Exists(manifest))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                        string Str(string k) => doc.RootElement.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                        mod.Name = Str("name") ?? mod.Name;
                        mod.Version = Str("version") ?? "";
                        mod.Author = Str("author") ?? "";
                        mod.Description = Str("description") ?? "";
                    }
                }
                catch { /* bad manifest: show the dll name */ }
                list.Add(mod);
            }
        }
        return list.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static bool SetMod(string id, bool on)
    {
        var from = on ? Disabled : Catalog.ModsDir;
        var to = on ? Catalog.ModsDir : Disabled;
        try
        {
            Directory.CreateDirectory(to);
            foreach (var ext in new[] { ".dll", ".pdb" })
            {
                var src = Path.Combine(from, id + ext);
                if (File.Exists(src)) File.Move(src, Path.Combine(to, id + ext), true);
            }
            var sub = Path.Combine(from, id);
            if (Directory.Exists(sub)) MoveFolder(sub, Path.Combine(to, id));
            return true;
        }
        catch (Exception e)
        {
            status = "Could not move " + id + ": " + e.Message;
            return false;
        }
    }

    static void Toggle(Mod mod)
    {
        if (SetMod(mod.Id, !mod.On)) { mod.On = !mod.On; status = ""; }
    }

    // ---------------------------------------------------------------- profiles

    static void CommitEdit()
    {
        if (editing?.StartsWith("srv:") == true) { CommitServerEdit(); return; }
        var name = editText.Trim();
        if (name == "" && editing == "new") name = "Profile " + (Profiles.All.Count + 1);
        if (name == "" && editing != "new") { editing = null; return; }
        if (editing == "new")
        {
            Profiles.Create(name);
            LoadSaves();
            mods = ReadMods();
        }
        else if (editing == "rename") Profiles.Rename(Profiles.Active.Name, name);
        else if (editing?.StartsWith("rename:") == true)
        {
            var from = editing[7..];
            var prof = Profiles.All.FirstOrDefault(x => x.Name == from);
            if (Profiles.Rename(from, name) && profSel == from) profSel = prof?.Name;
        }
        editing = null;
    }

    // The game behind the menu was started with other mods, profile or settings: it restarts in the background right away
    // (a splash stands in for the menu meanwhile) and the menu comes back on the same page, so PLAY has nothing to redo.
    // The menu as it is drawn right now, saved as a picture for the restart splash (so the swap is not seen). Null on failure.
    static string SaveCover()
    {
        try
        {
            if (backDC == IntPtr.Zero || width <= 0) return null;
            var path = Path.Combine(Catalog.CacheDir, "cover.png");
            Directory.CreateDirectory(Catalog.CacheDir);
            // a copy that was never selected into a DC (GDI+ wants that)
            var dc = CreateCompatibleDC(backDC);
            var copy = CreateCompatibleBitmap(backDC, width, height);
            var old = SelectObject(dc, copy);
            BitBlt(dc, 0, 0, width, height, backDC, 0, 0, 0x00CC0020);
            SelectObject(dc, old);
            DeleteDC(dc);
            var ok = GdipCreateBitmapFromHBITMAP(copy, IntPtr.Zero, out var bmp) == 0;
            if (ok)
            {
                var png = new Guid("557CF406-1A04-11D3-9A73-0000F81EF32E");
                ok = GdipSaveImageToFile(bmp, path, ref png, IntPtr.Zero) == 0;
                GdipDisposeImage(bmp);
            }
            DeleteObject(copy);
            return ok ? path : null;
        }
        catch
        {
            return null;
        }
    }

    static void ApplyChanges(Screen reopen)
    {
        try
        {
            if (Catalog.Working || !Speculative.NeedsRestart()) return;
            GameOptions.Save();
            Profiles.Snapshot();
            applying = Speculative.Why();
            Redraw();
            UpdateWindow(hwnd);
            (int, int, int, int)? cover = GetWindowRect(hwnd, out var r) ? (r.l, r.t, r.r - r.l, r.b - r.t) : null;
            KeepPlace();
            Speculative.Restart(null, reopen.ToString(), cover, SaveCover(), Framed);
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] apply: " + e.Message);
        }
    }

    // The profile's files are swapped on a worker (the menu keeps drawing, with the APPLYING CHANGES note up at once);
    // the restart itself is then made from the window thread.
    static volatile bool switching;

    static void SwitchProfile(string name)
    {
        if (switching) return;
        Telemetry.Count("profile.switch");
        switching = true;
        applying = "switched to profile " + name;
        dropOpen = false;
        Redraw();
        Speculative.Trace("switch to profile " + name + " asked");
        System.Threading.Tasks.Task.Run(() =>
        {
            bool ok = false;
            try { ok = Profiles.Switch(name); }
            catch (Exception e)
            {
                status = "Could not switch profile: " + e.Message;
                RLog.Error("[Launcher] " + e);
            }
            Speculative.Trace("profile files swapped");
            switchDone = ok;
            PostMessage(hwnd, WM_APP + 6, IntPtr.Zero, IntPtr.Zero);
        });
    }

    static volatile bool switchDone;

    // window thread
    static void SwitchFinished()
    {
        switching = false;
        applying = null;
        if (!switchDone) { Redraw(); return; }
        LoadSaves();
        mods = ReadMods();
        status = "";
        ApplyChanges(screen);
        Redraw();
    }

    // ---------------------------------------------------------------- painting

    static IntPtr backDC, backBmp, backOld, srcDC;
    static int backW, backH;
    // how long each frame takes to draw, for the log when the window closes (smoothness, measured)
    static readonly List<float> frameMs = new();

    static void LogFrames()
    {
        if (frameMs.Count == 0) return;
        var sorted = frameMs.OrderBy(x => x).ToList();
        float P(double q) => sorted[Math.Min(sorted.Count - 1, (int)(q * sorted.Count))];
        RLog.Msg($"[Launcher] frames: {sorted.Count} drawn, median {P(0.5):0.0} ms, p95 {P(0.95):0.0} ms, max {sorted[^1]:0.0} ms, over 16.7 ms: {sorted.Count(x => x > 16.7f)}");
    }

    static void Paint(IntPtr h)
    {
        var dc = BeginPaint(h, out var ps);
        try
        {
            if (backDC == IntPtr.Zero || backW != width || backH != height)
            {
                if (backDC != IntPtr.Zero) { SelectObject(backDC, backOld); DeleteObject(backBmp); DeleteDC(backDC); }
                backDC = CreateCompatibleDC(dc);
                backBmp = CreateCompatibleBitmap(dc, width, height);
                backOld = SelectObject(backDC, backBmp);
                backW = width;
                backH = height;
            }
            if (srcDC == IntPtr.Zero) srcDC = CreateCompatibleDC(dc);
            // every frame starts unclipped (a list's clip must never outlive it)
            var rgn = CreateRectRgn(0, 0, 0, 0);
            if (GetClipRgn(backDC, rgn) == 1 && !clipWarned) { clipWarned = true; RLog.Warning("[Launcher] a clip was left on the back buffer"); }
            DeleteObject(rgn);
            SelectClipRgn(backDC, IntPtr.Zero);
            clipTop = float.MinValue;
            clipBottom = float.MaxValue;
            GdipCreateFromHDC(backDC, out var g);
            GdipSetSmoothingMode(g, 4);
            GdipSetInterpolationMode(g, 3);
            GdipSetTextRenderingHint(g, 4);
            var now = clock.Elapsed.TotalSeconds;
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            dt = (float)Math.Clamp(now - lastFrame, 0, 0.1);
            lastFrame = now;
            animating = false;
            hits = new List<Hit>();
            Draw(g);
            drawn = hits;
            GdipFlush(g, 1);
            GdipDeleteGraphics(g);
            BitBlt(dc, 0, 0, width, height, backDC, 0, 0, 0x00CC0020);
            if (frameMs.Count < 100_000) frameMs.Add((float)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency));
        }
        catch (Exception e)
        {
            RLog.Error("[Launcher] paint: " + e);
        }
        finally
        {
            EndPaint(h, ref ps);
        }
        // a short timer only while something is still easing
        if (animating) SetTimer(hwnd, (IntPtr)3, 15, IntPtr.Zero);
        else KillTimer(hwnd, (IntPtr)3);
    }

    static float dt;
    static bool clipWarned;
    [DllImport("gdi32")] static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
    [DllImport("gdi32")] static extern int GetClipRgn(IntPtr dc, IntPtr rgn);

    /// <summary>After a profile changed under the window (a modpack or an import made a new one).</summary>
    internal static void Reload() { LoadSaves(); mods = ReadMods(); seenScan = Catalog.Scans; status = ""; }

    static void Draw(IntPtr g)
    {
        // moving rich text (server MOTDs) asks for the next frame; nothing moving, no timer
        if (animated != animTimer)
        {
            animTimer = animated;
            if (animated) SetTimer(hwnd, (IntPtr)6, 40, IntPtr.Zero);
            else KillTimer(hwnd, (IntPtr)6);
        }
        animated = false;
        // mods installed, removed or switched by the catalog: every page shows the new counts
        if (Catalog.Scans != seenScan) { seenScan = Catalog.Scans; mods = ReadMods(); }
        switch (screen)
        {
            case Screen.Title: case Screen.Single: case Screen.Multi: case Screen.NewGame: case Screen.Loading:
                Backdrop(g, false);
                if (screen == Screen.Loading) { DrawLoading(g); return; }
                if (screen == Screen.Title) { WatchPinned(); if (pinWait != default) animated = true; }
                DrawMenu(g);
                if (screen == Screen.Title) Welcome(g);
                break;
            default:
                Backdrop(g, true);
                DrawPage(g);
                break;
        }
        ProfileChip(g);
        Footer(g);
        ChangeNote(g);
    }

    // why the game restarts (drawn into the picture that stands in while it does), and after it what it was for
    static string applying;
    static long appliedSince;
    const float NoteSeconds = 15;

    // after a restart: shown while the game comes back, then for a while once it is at its title
    static bool NoteShown
    {
        get
        {
            if (applying != null) return true;
            if (Speculative.AppliedWhy == null) return false;
            if (appliedSince == 0 && GameBridge.ReachedTitle) appliedSince = System.Diagnostics.Stopwatch.GetTimestamp();
            return appliedSince == 0 || Since(appliedSince) < NoteSeconds;
        }
    }

    static double Since(long ts) => (System.Diagnostics.Stopwatch.GetTimestamp() - ts) / (double)System.Diagnostics.Stopwatch.Frequency;

    static void ChangeNote(IntPtr g)
    {
        if (!NoteShown || screen == Screen.Loading || dropOpen) return;
        // what was applied: on the title pages (on the others it would cover the page's own pictures)
        if (applying == null && screen is not (Screen.Title or Screen.Single or Screen.Multi or Screen.NewGame)) return;
        // under the profile button and its quick picks (title and single player show those)
        int quick = screen is Screen.Title or Screen.Single ? Profiles.Quick().Count : 0;
        float s = S, w = 440 * s, h = 92 * s, x = width - 36 * s - w, y = Math.Max(104 + 32 * quick + 10, 104) * s;
        float a = applying != null || appliedSince == 0 ? 1 : Math.Clamp((NoteSeconds - (float)Since(appliedSince)) / 1.5f, 0, 1);
        Rounded(g, Argb(0.88f * a, 0.06f, 0.07f, 0.08f), x, y, w, h, 4 * s);
        Fill(g, applying != null ? Argb(a, 0.9f, 0.14f, 0.1f) : Argb(a, 0.35f, 0.8f, 0.4f), x, y + 12 * s, 2 * s, h - 24 * s);
        var head = applying != null ? "APPLYING CHANGES" : "CHANGES APPLIED";
        Txt(g, head, x + 22 * s, y + 14 * s, 15 * s, Argb(a, 1, 1, 1), Face.Mont, 3);
        Txt(g, Trim(applying ?? Speculative.AppliedWhy, 52), x + 22 * s, y + 40 * s, 14 * s, Argb(0.85f * a, 0.9f, 0.9f, 0.9f), Face.Roboto, 1);
        var then = applying != null
            ? "Restarting the game" + (GameOptions.Preload ? ", then preloading the profile again" : "")
            : !GameBridge.ReachedTitle ? "The game is restarting with them"
            : "The game restarted with them" + (GameOptions.Preload && GameBridge.Preloaded != null ? ": preloading the profile again" : "");
        Txt(g, Trim(then, 60), x + 22 * s, y + 62 * s, 13 * s, Argb(0.5f * a, 1, 1, 1), Face.Roboto, 1);
    }

    // ---- backdrops (drawn once per size into a bitmap: gradients are slow in GDI+)

    static IntPtr titleBg, pageBg;
    static int bgW, bgH;

    static void Backdrop(IntPtr g, bool page)
    {
        if (bgW != width || bgH != height)
        {
            foreach (var b in new[] { titleBg, pageBg }) if (b != IntPtr.Zero) DeleteObject(b);
            titleBg = pageBg = IntPtr.Zero;
            bgW = width;
            bgH = height;
        }
        ref var hbm = ref page ? ref pageBg : ref titleBg;
        if (hbm == IntPtr.Zero)
        {
            GdipCreateBitmapFromScan0(width, height, 0, 0x26200A, IntPtr.Zero, out var bmp);
            GdipGetImageGraphicsContext(bmp, out var bg);
            GdipSetSmoothingMode(bg, 4);
            GdipSetInterpolationMode(bg, 7);
            GdipSetTextRenderingHint(bg, 4);
            if (page) PageBackdrop(bg);
            else { TitleBackdrop(bg); DrawLogo(bg); }
            GdipDeleteGraphics(bg);
            GdipCreateHBITMAPFromBitmap(bmp, out hbm, 0xFF000000);
            GdipDisposeImage(bmp);
        }
        GdipFlush(g, 1);
        var old = SelectObject(srcDC, hbm);
        BitBlt(backDC, 0, 0, width, height, srcDC, 0, 0, 0x00CC0020);
        SelectObject(srcDC, old);
    }

    // The title scene stands in as the Steam library picture, kept in full view; the left side is shaded under the list.
    static void TitleBackdrop(IntPtr g)
    {
        Fill(g, 0xFF000000, 0, 0, width, height);
        if (hero != IntPtr.Zero)
        {
            GdipGetImageWidth(hero, out var iw);
            GdipGetImageHeight(hero, out var ih);
            float k = Math.Max((float)width / iw, (float)height / ih), w = iw * k, hh = ih * k;
            GdipDrawImageRect(g, hero, width - w, (height - hh) / 2, w, hh);
        }
        // dark gradient 900 wide at the left: 0.6 * (1 - smoothstep)
        Shade(g, 0, 0, 900 * S, height, Argb(0.6f, 0.01f, 0.015f, 0.02f), true);
        // and a little at the bottom so the footer reads (the game's own scene is dark enough there)
        if (!heroIsTitle) GradientV(g, 0, height * 0.7f, width, height * 0.3f, 0x00000000, 0x66000000);
    }

    // Black, warmed from the top right by a wide red glow and from below by a deeper one; darker toward the left
    // where the rows are; a vignette closes the edges.
    static void PageBackdrop(IntPtr g)
    {
        Fill(g, Argb(1, 0.01f, 0.006f, 0.007f), 0, 0, width, height);
        Blob(g, 1.02f, 1.05f, 2.1f, Argb(0.85f, 0.62f, 0.05f, 0.05f));
        Blob(g, 0.72f, 0.55f, 1.1f, Argb(0.35f, 0.45f, 0.03f, 0.06f));
        Blob(g, 0.95f, -0.15f, 1.3f, Argb(0.45f, 0.5f, 0.08f, 0.03f));
        Blob(g, 0.15f, 1.1f, 1.0f, Argb(0.4f, 0.3f, 0.01f, 0.04f));
        Shade(g, 0, 0, width * 0.75f, height, Argb(0.55f, 0, 0, 0), true);
        // vignette
        GradientV(g, 0, 0, width, height * 0.18f, 0x73000000, 0x00000000);
        GradientV(g, 0, height * 0.82f, width, height * 0.18f, 0x00000000, 0x73000000);
    }

    // A soft round glow; (x, y) as fractions of the screen with y going up, r in screen heights.
    static void Blob(IntPtr g, float fx, float fy, float r, uint argb)
    {
        float cx = fx * width, cy = (1 - fy) * height, rad = r * height * 0.5f;
        GdipCreatePath(0, out var path);
        GdipAddPathEllipse(path, cx - rad, cy - rad, rad * 2, rad * 2);
        GdipCreatePathGradientFromPath(path, out var brush);
        GdipSetPathGradientCenterColor(brush, argb);
        var surround = new[] { argb & 0x00FFFFFF };
        int n = 1;
        GdipSetPathGradientSurroundColorsWithCount(brush, surround, ref n);
        GdipSetPathGradientSigmaBlend(brush, 1f, 1f);
        GdipFillPath(g, brush, path);
        GdipDeleteBrush(brush);
        GdipDeletePath(path);
    }

    static void DrawLogo(IntPtr g)
    {
        float s = S;
        if (logo != IntPtr.Zero)
        {
            GdipGetImageWidth(logo, out var lw0);
            GdipGetImageHeight(logo, out var lh0);
            // where the Modern UI title puts the game's logo: (X - 12, 110), 300 x 249 at 0.65
            float lw = 195 * s, lh = Math.Min(lh0 * lw / lw0, 162 * s);
            GdipDrawImageRect(g, logo, (X - 12) * s, 110 * s, lw, lh);
        }
        else Txt(g, "SONS OF THE FOREST", 150 * s, 130 * s, 44 * s, 0xFFFFFFFF, Face.Bold, 8);
    }

    // ---- the menu list (title, single player, profiles)

    const float X = 150, Width = 460, Step = 50, SubStep = 22, Size = 23;

    static void DrawMenu(IntPtr g)
    {
        var lines = new List<(string key, string text, string sub, Action run, Action extra, string extraText)>();
        void L(string key, string text, string sub, Action run, Action extra = null, string extraText = null) => lines.Add((key, text, sub, run, extra, extraText));

        switch (screen)
        {
            case Screen.Title:
            {
                var menu = Profiles.Active.Menu;
                if (menu.HasServer)
                {
                    if (editing == "srv:pass" && passFor != null)
                        L("server", "PASSWORD  " + new string('*', editText.Length) + Caret(), "Enter to join " + Trim(menu.ServerName, 40) + "  ·  Esc to cancel", CommitEdit);
                    else L("server", "PLAY ON " + Trim(menu.ServerName == "" ? "the server" : menu.ServerName, 26).ToUpperInvariant(), PinnedLine(menu), PlayPinned);
                }
                var last = saves.FirstOrDefault();
                if (last != null && !menu.HideContinue) L("continue", "CONTINUE", ContinueLine(last), () => Pick(Choice.Play, last));
                if (menu.ShowSingle) L("single", "SINGLE PLAYER", null, () => { mp = false; Go(Screen.Single); });
                if (!menu.HideMulti) L("multi", "MULTIPLAYER", "Host or join a game", () => { mp = true; Go(Screen.Multi); });
                L("options", "OPTIONS", null, () => Go(Screen.Options));
                if (Profiles.IsVanilla(Profiles.Active)) L("mods", "MODS", "Vanilla profile: no mods load", () => Go(Screen.Mods));
                else
                {
                    var up = Updates().Count;
                    L("mods", "MODS", $"{mods.Count(m => m.On)} of {mods.Count} on" + (up > 0 ? $"  ·  {up} update{(up == 1 ? "" : "s")}" : ""), () => Go(Screen.Mods));
                }
                L("profiles", "PROFILES", $"{Profiles.Active.Name} in use  ·  {Profiles.All.Count} profile{(Profiles.All.Count == 1 ? "" : "s")}", () => Go(Screen.Profiles));
                L("quit", "EXIT", null, () => Pick(Choice.Quit));
                break;
            }
            case Screen.Single:
            {
                var last = saves.FirstOrDefault();
                if (last != null) L("continue", "CONTINUE", ContinueLine(last), () => Pick(Choice.Play, last));
                if (saves.Count > 0) L("load", "LOAD GAME", saves.Count == 1 ? "1 saved game" : $"{saves.Count} saved games", () => Go(Screen.Load));
                L("new", "NEW GAME", "Pick a mode and start", () => Go(Screen.NewGame));
                L("back", "BACK", null, () => Go(Screen.Title));
                break;
            }
            case Screen.Multi:
            {
                var last = hosted.FirstOrDefault();
                if (last != null) L("continue", "CONTINUE HOSTING", last.AutoName ? SaveLine(last, false) : last.Name + " · " + SaveLine(last, false), () => Pick(Choice.Play, last));
                if (hosted.Count > 0) L("load", "HOST A SAVED GAME", hosted.Count == 1 ? "1 saved game" : $"{hosted.Count} saved games", () => Go(Screen.Load));
                L("new", "HOST A NEW GAME", "Pick a mode, friends join from their game", () => Go(Screen.NewGame));
                L("join", "JOIN A GAME", "Friends' games, public games and dedicated servers, with the mods each needs", () => Go(Screen.Servers));
                L("back", "BACK", null, () => Go(Screen.Title));
                break;
            }
            case Screen.NewGame:
            {
                foreach (var (mode, label, sub) in GameBridge.Modes)
                {
                    var m = mode;
                    L("mode:" + mode, label, sub, () => Pick(Choice.Play, null, new GameBridge.Start { Mode = m, Multiplayer = mp, What = (mp ? "Hosting a new game · " : "New game · ") + Pretty(m) }));
                }
                L("back", "BACK", null, () => Go(mp ? Screen.Multi : Screen.Single));
                break;
            }
        }

        float s = S, x = X * s;
        float total = lines.Sum(l => Step + (l.sub != null ? SubStep : 0)) * s;
        float y = Math.Min(600 * s, height - 90 * s - total);
        y = Math.Max(y, 330 * s);
        foreach (var l in lines)
        {
            float h = (Step + (l.sub != null ? SubStep : 0)) * s;
            var hit = AddHit(l.key, x - 30 * s, y - 8 * s, Width * s, h - 4 * s, l.run);
            Hit extraHit = null;
            if (l.extra != null)
            {
                float ew = TextWidth(l.extraText, 13 * s, Face.Roboto, 2) + 20 * s;
                extraHit = AddHit(l.key + ":x", x + Width * s - 30 * s - ew, y - 8 * s, ew, h - 4 * s, l.extra, nav: false);
            }
            var k = Ease(l.key, Hot(hit) || (extraHit != null && Hot(extraHit)) ? 1 : 0, 12, 8);
            float glowW = (Width - 60) * (0.35f + 0.65f * k) * s;
            GlowRight(g, x - 18 * s, y - 8 * s, glowW, h - 6 * s, 0.09f * k);
            float barH = (h / s - 10) * k * s, cy = y - 8 * s + (h - 6 * s) / 2;
            if (barH > 0.5f) Fill(g, Argb(0.9f * k, 1, 1, 1), x - 18 * s, cy - barH / 2, 2 * s, barH);
            Txt(g, l.text, x + 14 * k * s, y, Size * s, Argb(0.5f + 0.5f * k, 1, 1, 1), Face.Roboto, 4 + 3 * k);
            if (l.sub != null)
                Txt(g, l.sub, x + (1 + 14 * k) * s, y + (Size + 6) * s, 15 * s, Argb(0.4f + 0.35f * k, 0.8f, 0.8f, 0.8f), Face.Roboto, 1.5f);
            if (extraHit != null && k > 0.01f)
            {
                var over = Hot(extraHit);
                Txt(g, l.extraText, extraHit.X + 10 * s, y + 4 * s, 13 * s, over ? Argb(k, 1, 0.3f, 0.25f) : Argb(0.55f * k, 1, 1, 1), Face.Roboto, 2);
            }
            y += h;
        }
        // above the job line or the last session's note when one is there (they share the bottom)
        var below = Catalog.Doing != "" || screen == Screen.Title && Session.HasNews;
        if (status != "") Txt(g, Trim(status, 120), x, height - (below ? 112 : 70) * s, 14 * s, 0xFFFF7060, Face.Roboto, 1);
        if (screen is Screen.Title or Screen.Single or Screen.Multi or Screen.NewGame) PreloadPanel(g);
        if (Catalog.Doing != "") JobLine(g, x, height - 84 * s);
        else if (screen == Screen.Title && Session.HasNews) LastSession(g, x, height - 84 * s);
    }

    // What went wrong last time, with the logs a click away.
    static void LastSession(IntPtr g, float x, float y)
    {
        float s = S;
        Fill(g, 0xFFFF7060, x - 18 * s, y + 2 * s, 2 * s, 36 * s);
        Txt(g, Session.Headline(), x, y, 15 * s, 0xFFFF9080, Face.Roboto, 1);
        if (Session.FirstError != "") Txt(g, Trim(Session.FirstError, 90), x, y + 21 * s, 13 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 1);
        float px = x + Math.Max(TextWidth(Session.Headline(), 15 * s, Face.Roboto, 1), Session.FirstError != "" ? TextWidth(Trim(Session.FirstError, 90), 13 * s, Face.Roboto, 1) : 0) + 24 * s;
        if (Session.Errors > 0) px += Plate(g, "ls:errors", "Errors", px, y - 1 * s, 14, false, () => OpenFile(Session.ErrorsFile)) + 6 * s;
        if (System.IO.File.Exists(Session.GameLog)) px += Plate(g, "ls:log", "Game log", px, y - 1 * s, 14, false, () => OpenFile(Session.GameLog)) + 6 * s;
        // the report's code, to give when asking for help (Discord, the mod's page)
        if (Telemetry.LastCode != "") px += Plate(g, "ls:code", "Code " + Telemetry.LastCode, px, y - 1 * s, 14, false, () =>
        {
            status = CopyText(Telemetry.LastCode) ? "Code " + Telemetry.LastCode + " copied: give it when you ask for help." : "Could not copy the code.";
            Telemetry.Count("report.copy");
        }) + 6 * s;
        Plate(g, "ls:ok", "Dismiss", px, y - 1 * s, 14, false, () => { Session.Dismissed = true; Redraw(); });
    }

    /// <summary>Puts text on the clipboard (the window thread owns it for the moment).</summary>
    static bool CopyText(string text)
    {
        if (!OpenClipboard(hwnd)) return false;
        try
        {
            EmptyClipboard();
            var bytes = (text.Length + 1) * 2;
            var mem = GlobalAlloc(0x0002, (UIntPtr)bytes);
            if (mem == IntPtr.Zero) return false;
            var p = GlobalLock(mem);
            Marshal.Copy(text.ToCharArray(), 0, p, text.Length);
            Marshal.WriteInt16(p, text.Length * 2, 0);
            GlobalUnlock(mem);
            return SetClipboardData(13, mem) != IntPtr.Zero;
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32")] static extern bool OpenClipboard(IntPtr h);
    [DllImport("user32")] static extern bool CloseClipboard();
    [DllImport("user32")] static extern bool EmptyClipboard();
    [DllImport("user32")] static extern IntPtr SetClipboardData(uint format, IntPtr mem);
    [DllImport("kernel32")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32")] static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32")] static extern bool GlobalUnlock(IntPtr mem);

    static void OpenFile(string file)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", "\"" + file + "\"") { UseShellExecute = true }); }
        catch (Exception e) { status = "Could not open " + System.IO.Path.GetFileName(file) + ": " + e.Message; }
    }

    /// <summary>A status line that is news (drawn grey), not an error (red).</summary>
    static void Ok(string text) => status = infoStatus = text;

    static uint StatusColor => status == infoStatus ? Argb(0.6f, 1, 1, 1) : 0xFFFF7060;

    static string Caret() => clock.Elapsed.TotalSeconds % 1 < 0.5 ? "|" : " ";

    // "Day 7 · Normal · 3 days ago"
    static string SaveLine(SaveInfo save, bool withName)
    {
        var parts = new List<string>();
        if (withName) parts.Add(save.Name);
        if (save.Days > 0) parts.Add("Day " + save.Days);
        if (save.Mode != "") parts.Add(Pretty(save.Mode));
        parts.Add(Ago(save.Time));
        return string.Join(" · ", parts);
    }

    // A save's row under its title: when or how long ago (the title already says the day and mode when made from them)
    static string RowLine(SaveInfo save) => save.AutoName ? $"{save.Time:d MMM yyyy, h:mm tt}  ·  {Ago(save.Time)}" : SaveLine(save, false);

    static string Pretty(string mode) => System.Text.RegularExpressions.Regex.Replace(mode, "(?<=[a-z])(?=[A-Z])", " ");

    static string Ago(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 2) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} minutes ago";
        if (d.TotalHours < 2) return "an hour ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} hours ago";
        if (d.TotalDays < 2) return "yesterday";
        if (d.TotalDays < 60) return $"{(int)d.TotalDays} days ago";
        return t.ToString("d MMM yyyy");
    }

    // ---- top right: the profile in use, a dropdown of all of them, and the favourites (or the last used) under it

    static bool dropOpen;

    static void ProfileChip(IntPtr g)
    {
        if (screen == Screen.Loading) return;
        float s = S;
        var active = Profiles.Active;
        var name = active.Name.ToUpperInvariant();
        float nameW = TextWidth(name, 17 * s, Face.Mont, 3);
        float w = Math.Max(Math.Max(nameW + 70 * s, 220 * s), 0), h = 54 * s, x = width - 36 * s - w, y = 30 * s;
        var hit = AddHit("chip", x, y, w, h, () => { dropOpen = !dropOpen; editing = null; confirm = null; }, nav: false);
        var k = Ease("chip", Hot(hit) || dropOpen ? 1 : 0, 12, 8);
        Rounded(g, Argb(0.82f, 0.06f, 0.07f, 0.08f), x, y, w, h, 4 * s);
        Rounded(g, Argb(0.03f + 0.07f * k, 1, 1, 1), x, y, w, h, 4 * s);
        Fill(g, Argb(0.5f + 0.5f * k, 0.9f, 0.14f, 0.1f), x, y + 10 * s, 2 * s, h - 20 * s);
        Txt(g, "PROFILE", x + 20 * s, y + 9 * s, 11 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 3);
        Txt(g, name, x + 20 * s, y + 24 * s, 17 * s, Argb(0.8f + 0.2f * k, 1, 1, 1), Face.Mont, 3);
        float cx = x + w - 26 * s, cy = y + h / 2;
        var arrow = Argb(0.6f + 0.4f * k, 1, 1, 1);
        if (dropOpen) Triangle(g, arrow, cx - 5 * s, cy + 3 * s, cx + 5 * s, cy + 3 * s, cx, cy - 3 * s);
        else Triangle(g, arrow, cx - 5 * s, cy - 3 * s, cx + 5 * s, cy - 3 * s, cx, cy + 3 * s);

        float rowH = 50 * s, py = y + h + 6 * s;
        if (!dropOpen && screen is not (Screen.Title or Screen.Single)) return; // the pages use that corner
        if (!dropOpen)
        {
            // quick picks: small lines under the button
            float qy = y + h + 10 * s;
            foreach (var p in Profiles.Quick())
            {
                var prof = p;
                var label = (p.Favorite ? "★ " : "") + p.Name.ToUpperInvariant();
                float lw = TextWidth(label, 13 * s, Face.Mont, 3);
                var q = AddHit("q:" + p.Name, x + w - 20 * s - lw - 16 * s, qy, lw + 36 * s, 30 * s, () => SwitchProfile(prof.Name), nav: false);
                var qk = Ease("q:" + p.Name, Hot(q) ? 1 : 0, 12, 8);
                GlowLeft(g, q.X, qy, q.W, 30 * s, 0.03f + 0.09f * qk);
                Txt(g, label, x + w - 20 * s - lw - 8 * s * qk, qy + 8 * s, 13 * s, Argb(0.45f + 0.55f * qk, 1, 1, 1), Face.Mont, 3);
                qy += 32 * s;
            }
            return;
        }

        var all = Profiles.All;
        float pw = Math.Max(w, 380 * s), px = x + w - pw;
        int rowsN = all.Count + 1;
        float ph = rowsN * rowH + 12 * s + 40 * s;
        AddHit("dd:panel", px, py, pw, ph, null, nav: false);
        Rounded(g, Argb(0.94f, 0.05f, 0.055f, 0.065f), px, py, pw, ph, 4 * s);
        float ry = py + 6 * s;
        foreach (var p in all)
        {
            var prof = p;
            var on = p == active;
            var key = "dd:" + p.Name;
            bool renaming = on && editing == "rename";
            var row = AddHit(key, px, ry, pw, rowH, renaming ? CommitEdit : on ? null : () => { SwitchProfile(prof.Name); dropOpen = false; });
            // the star (favourite) at the right, then rename / delete
            float sx = px + pw - 40 * s;
            var star = AddHit(key + ":fav", sx, ry, 34 * s, rowH, () => Profiles.SetFavorite(prof.Name, !prof.Favorite), nav: false);
            Hit act = null;
            string actText = null;
            if (!renaming && p.Name != Profiles.Default && !Profiles.IsVanilla(p))
            {
                actText = on ? "RENAME" : confirm == p.Name ? "SURE?" : "DELETE";
                float aw = TextWidth(actText, 11 * s, Face.Roboto, 2) + 16 * s;
                act = AddHit(key + ":act", sx - aw - 4 * s, ry, aw, rowH, on
                    ? () => { editing = "rename"; editText = prof.Name; editFresh = true; }
                    : () => { if (confirm == prof.Name) { Profiles.Delete(prof.Name); confirm = null; } else confirm = prof.Name; }, nav: false);
            }
            bool over = Hot(row) || Hot(star) || act != null && Hot(act);
            var rk = Ease(key, over ? 1 : 0, 14, 9);
            GlowRight(g, px, ry, pw * (0.55f + 0.45f * rk), rowH, 0.1f * rk, 1.6f);
            if (on) Fill(g, Red, px, ry + 8 * s, 2 * s, rowH - 16 * s);
            var title = renaming ? editText + Caret() : p.Name.ToUpperInvariant();
            Txt(g, title, px + (20 + 6 * rk) * s, ry + 8 * s, 16 * s, Argb(on ? 1 : 0.7f + 0.3f * rk, 1, 1, 1), Face.Mont, 3);
            var count = SaveCount(p);
            var sub = renaming ? "Enter to keep · Esc to cancel"
                : (on ? "In use · " : "") + (count == 1 ? "1 saved game" : $"{count} saved games") + (Profiles.IsVanilla(p) ? " · no mods" : $" · {(on ? mods.Count(m => m.On) : p.ModsOn.Count)} mods");
            Txt(g, sub, px + (20 + 6 * rk) * s, ry + 29 * s, 12 * s, Argb(0.45f + 0.25f * rk, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
            if (act != null && (rk > 0.02f || confirm == p.Name))
                Txt(g, actText, act.X + 8 * s, ry + (rowH - 14 * s) / 2, 11 * s, Hot(act) ? Argb(1, 1, 0.3f, 0.25f) : Argb(0.55f * Math.Max(rk, 0.5f), 1, 1, 1), Face.Roboto, 2);
            Star(g, sx + 17 * s, ry + rowH / 2, 7 * s, p.Favorite ? Argb(1, 1, 0.961f, 0) : Argb(Hot(star) ? 0.8f : 0.2f + 0.2f * rk, 1, 1, 1), p.Favorite);
            ry += rowH;
        }
        // new profile
        {
            var key = "dd:new";
            bool typing = editing == "new";
            var row = AddHit(key, px, ry, pw, rowH, typing ? CommitEdit : () => { editing = "new"; editText = "Profile " + (Profiles.All.Count + 1); editFresh = true; });
            var rk = Ease(key, Hot(row) ? 1 : 0, 14, 9);
            GlowRight(g, px, ry, pw * (0.55f + 0.45f * rk), rowH, 0.1f * rk, 1.6f);
            Fill(g, Argb(0.08f, 1, 1, 1), px + 14 * s, ry, pw - 28 * s, 1);
            Txt(g, typing ? editText + Caret() : "+  NEW PROFILE", px + (20 + 6 * rk) * s, ry + 8 * s, 16 * s, Argb(0.7f + 0.3f * rk, 1, 1, 1), Face.Mont, 3);
            Txt(g, typing ? "Enter to create · Esc to cancel" : "These settings and mods, no saved games", px + (20 + 6 * rk) * s, ry + 29 * s, 12 * s, Argb(0.45f + 0.25f * rk, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
        }
        // share: a .sotfprofile file (the same one the SotF Mods Manager and modpacks use)
        {
            ry += rowH;
            Fill(g, Argb(0.08f, 1, 1, 1), px + 14 * s, ry, pw - 28 * s, 1);
            float bx = px + 20 * s;
            foreach (var (bkey, label, run) in new (string, string, Action)[] { ("dd:manage", "MANAGE PROFILES", () => Go(Screen.Profiles)), ("dd:import", "IMPORT", ImportProfile), ("dd:export", "EXPORT", () => ExportProfile()) })
            {
                if (bkey == "dd:export" && Profiles.IsVanilla(active)) continue;
                float bw = TextWidth(label, 11 * s, Face.Roboto, 2) + 16 * s;
                var b = AddHit(bkey, bx - 8 * s, ry + 4 * s, bw, 32 * s, run);
                var bk = Ease(bkey, Hot(b) ? 1 : 0, 14, 9);
                Txt(g, label, bx, ry + 13 * s, 11 * s, Argb(0.5f + 0.5f * bk, 1, 1, 1), Face.Roboto, 2);
                if (bk > 0.02f) Fill(g, Argb(bk, 0.85f, 0.1f, 0.1f), bx, ry + 30 * s, (bw - 16 * s) * bk, 2 * s);
                bx += bw + 12 * s;
            }
        }
    }

    static void ImportProfile()
    {
        dropOpen = false;
        var file = FileDialog(false, "");
        if (file == null) return;
        try { Catalog.ImportFile(file); }
        catch (Exception e) { Catalog.Tell("Could not read " + System.IO.Path.GetFileName(file) + ": " + e.Message, true); }
    }

    static void ExportProfile(string name = null)
    {
        dropOpen = false;
        name ??= Profiles.Active.Name;
        var file = FileDialog(true, string.Concat(name.Split(System.IO.Path.GetInvalidFileNameChars())) + ".sotfprofile");
        if (file == null) return;
        try
        {
            var n = Catalog.Export(file, name);
            Catalog.Tell($"Saved {System.IO.Path.GetFileName(file)}: {n} mod{(n == 1 ? "" : "s")} from sotf-mods.com (mods from elsewhere are not in it)");
        }
        catch (Exception e) { Catalog.Tell("Could not save the profile: " + e.Message, true); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct OPENFILENAME
    {
        public int lStructSize;
        public IntPtr hwndOwner, hInstance;
        public string lpstrFilter;
        public IntPtr lpstrCustomFilter;
        public int nMaxCustFilter, nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        public string lpstrInitialDir, lpstrTitle;
        public int Flags;
        public short nFileOffset, nFileExtension;
        public string lpstrDefExt;
        public IntPtr lCustData, lpfnHook;
        public string lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved, FlagsEx;
    }

    [DllImport("comdlg32", CharSet = CharSet.Unicode)] static extern bool GetOpenFileNameW(ref OPENFILENAME o);
    [DllImport("comdlg32", CharSet = CharSet.Unicode)] static extern bool GetSaveFileNameW(ref OPENFILENAME o);

    // The Windows open / save box for .sotfprofile files; null when cancelled.
    static string FileDialog(bool save, string name) =>
        FileDialog(save, name, "SotF profile (*.sotfprofile)\0*.sotfprofile;*.json\0All files\0*.*\0\0", save ? "Export profile" : "Import profile",
            Environment.SpecialFolder.DesktopDirectory, "sotfprofile");

    static string FileDialog(bool save, string name, string filter, string title, Environment.SpecialFolder folder, string ext = null)
    {
        var buf = Marshal.AllocHGlobal(2048 * 2);
        try
        {
            var init = (name + "\0").ToCharArray();
            Marshal.Copy(init, 0, buf, Math.Min(init.Length, 2047));
            var o = new OPENFILENAME
            {
                lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                hwndOwner = hwnd,
                lpstrFilter = filter,
                lpstrFile = buf,
                nMaxFile = 2048,
                lpstrInitialDir = Environment.GetFolderPath(folder),
                lpstrTitle = title,
                lpstrDefExt = ext,
                Flags = save ? 0x2 | 0x800 | 0x8 : 0x1000 | 0x800 | 0x8, // overwrite prompt / path must exist / no change dir; file must exist
            };
            var ok = save ? GetSaveFileNameW(ref o) : GetOpenFileNameW(ref o);
            return ok ? Marshal.PtrToStringUni(buf) : null;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static void Star(IntPtr g, float cx, float cy, float r, uint argb, bool filled)
    {
        GdipCreatePath(0, out var path);
        var pts = new float[20];
        for (int i = 0; i < 10; i++)
        {
            var a = -MathF.PI / 2 + i * MathF.PI / 5;
            var rr = i % 2 == 0 ? r : r * 0.45f;
            pts[i * 2] = cx + MathF.Cos(a) * rr;
            pts[i * 2 + 1] = cy + MathF.Sin(a) * rr;
        }
        for (int i = 0; i < 10; i++)
            GdipAddPathLine(path, pts[i * 2], pts[i * 2 + 1], pts[(i + 1) % 10 * 2], pts[(i + 1) % 10 * 2 + 1]);
        GdipClosePathFigure(path);
        if (filled)
        {
            GdipCreateSolidFill(argb, out var b);
            GdipFillPath(g, b, path);
            GdipDeleteBrush(b);
        }
        else
        {
            GdipCreatePen1(argb, Math.Max(1, r * 0.22f), 2, out var pen);
            GdipDrawPath(g, pen, path);
            GdipDeletePen(pen);
        }
        GdipDeletePath(path);
    }

    // The quick picks' wash: white fading out to the left (they hang from the right edge).
    static void GlowLeft(IntPtr g, float x, float y, float w, float h, float a)
    {
        if (w < 1 || a <= 0.002f) return;
        var r = new RectF { X = x - 1, Y = y, W = w + 2, H = h };
        GdipCreateLineBrushFromRect(ref r, 0x00FFFFFF, Argb(a, 1, 1, 1), 0, 3, out var b);
        GdipFillRectangle(g, b, x, y, w, h);
        GdipDeleteBrush(b);
    }

    static void Footer(IntPtr g)
    {
        float s = S;
        var on = Profiles.IsVanilla(Profiles.Active) ? 0 : mods.Count(m => m.On);
        var text = $"SotF Mods Launcher {SelfUpdate.Version}{(SelfUpdate.Installed != "" ? $" (→ {SelfUpdate.Installed} next start)" : "")}   ·   RedLoader {LoaderEnvironment.RedloaderVersionString}   ·   {on} mod{(on == 1 ? "" : "s")}";
        float w = TextWidth(text, 15 * s, Face.Roboto, 1);
        Txt(g, text, width - 36 * s - w, height - 26 * s - 18 * s, 15 * s, Argb(0.38f, 1, 1, 1), Face.Roboto, 1);
    }

    // CONTINUE says whether its save is already loading behind the menu
    static string ContinueLine(SaveInfo last)
    {
        var line = SaveLine(last, false);
        var p = GameBridge.Preloaded;
        if (p == null || p.Id != last.Id || Played) return line;
        return line + (LoadEta.Step >= LoadEta.Count ? "  ·  ready, starts at once" : $"  ·  preloading {LoadEta.WholeFraction * 100:0}%");
    }

    // PRELOADING PROFILE: the active profile's last save loads behind the menu (OPTIONS › LAUNCHER switches it off);
    // which step it is on, how many are left, a bar and when it is ready
    // The first start on a game: what happened to the player's RedLoader mods and saves, and where things are.
    static bool welcomeDone;

    static void Welcome(IntPtr g)
    {
        if (!(Profiles.FirstRun || Quiet && File.Exists(Path.Combine(Catalog.CacheDir, "welcome.test"))) || welcomeDone) return;
        float s = S, w = Math.Min(520 * s, width * 0.42f), x = width - 80 * s - w, y = Math.Max(150 * s, height * 0.3f);
        if (x < (X + Width) * s) return; // too narrow beside the menu: skipped
        int on = mods.Count(m => m.On), all = mods.Count, count = saves.Count + hosted.Count;
        var text = (all > 0
                ? $"Your {all} mod{(all == 1 ? "" : "s")} ({on} on) and {count} saved game{(count == 1 ? "" : "s")} are in profile Default, as they were: nothing was moved or removed.\n\n"
                : $"No mods yet: MODS › BROWSE installs them from sotf-mods.com. Your {count} saved game{(count == 1 ? " is" : "s are")} in profile Default.\n\n")
            + "MODS  switch mods on or off, update them, browse sotf-mods.com\n"
            + "PROFILES  sets of mods with their own saves (VANILLA plays without any); IMPORT reads a .sotfprofile from the Mods Manager\n"
            + "MULTIPLAYER › JOIN A GAME  gets the exact mods a server needs\n"
            + "OPTIONS › LAUNCHER  preload, title art, anonymous usage and crash reports (on; turn them off there)";
        Rounded(g, Argb(0.75f, 0.04f, 0.04f, 0.05f), x - 24 * s, y - 22 * s, w + 48 * s, 330 * s, 6 * s);
        Txt(g, "WELCOME TO THE SOTF MODS LAUNCHER", x, y, 16 * s, 0xFFFFFFFF, Face.Bold, 2);
        Para(g, text, x, y + 36 * s, w, 16 * s, Argb(0.85f, 1, 1, 1), y + 252 * s);
        Plate(g, "welcome:ok", "Got it", x, y + 256 * s, 15, true, () => welcomeDone = true);
    }

    static void PreloadPanel(IntPtr g)
    {
        var p = GameBridge.Preloaded;
        if (p == null || Played || Profiles.Active.Menu.HideContinue) return; // CONTINUE hidden: nothing to say about it
        float s = S, bw = 340 * s, bx = width - 80 * s - bw, by = height - 120 * s;
        var dim = Argb(0.6f, 0.8f, 0.8f, 0.8f);
        var ready = LoadEta.Step >= LoadEta.Count;
        var head = (ready ? "PROFILE READY" : "PRELOADING PROFILE") + "  ·  " + Profiles.Active.Name.ToUpperInvariant();
        Txt(g, Trim(head, 44), bx, by - 62 * s, 15 * s, Argb(0.9f, 1, 1, 1), Face.Roboto, 3);
        string what = ready ? "CONTINUE starts at once  ·  " + Trim(p.Name, 26)
            : $"{LoadEta.Names[Math.Clamp(LoadEta.Shown, 0, LoadEta.Count - 1)]}  ·  step {Math.Clamp(LoadEta.Shown, 0, LoadEta.Count - 1) + 1} of {LoadEta.Count}";
        Txt(g, what, bx, by - 36 * s, 14 * s, dim, Face.Roboto, 1.5f);
        Fill(g, Argb(0.15f, 1, 1, 1), bx, by, bw, 2 * s);
        Fill(g, ready ? Argb(1, 0.35f, 0.8f, 0.4f) : Red, bx, by, bw * LoadEta.WholeFraction, 2 * s);
        var eta = ready ? "paused until you press CONTINUE" : LoadEta.Eta;
        Txt(g, eta, bx + bw - TextWidth(eta, 14 * s, Face.Roboto, 1.5f), by + 12 * s, 14 * s, dim, Face.Roboto, 1.5f);
        Txt(g, "OPTIONS › LAUNCHER to switch off", bx, by + 34 * s, 13 * s, Argb(0.35f, 1, 1, 1), Face.Roboto, 1);
    }

    static void DrawLoading(IntPtr g)
    {
        float s = S;
        float bw = 360 * s, bx = width - 80 * s - bw, by = height - 110 * s;
        var dots = new string('.', (int)(clock.Elapsed.TotalSeconds * 2.5 % 4));
        var dim = Argb(0.6f, 0.8f, 0.8f, 0.8f);
        var red = Argb(1, 0.9f, 0.14f, 0.1f);
        Fill(g, Argb(0.15f, 1, 1, 1), bx, by, bw, 2 * s);
        var join = GameBridge.Request is { Join: true } or { Lobby: > 0 } or { Server: not null };
        if (join || (progress < 1 && LoadEta.Shown < 0))
        {
            // the server list, or mods still loading after a restart: no steps to show
            Txt(g, "LOADING" + dots, bx, by - 44 * s, Size * s, 0xFFFFFFFF, Face.Mont, 6);
            if (loadingWhat != "") Txt(g, Trim(loadingWhat, 40), bx, by - 70 * s, 15 * s, dim, Face.Roboto, 1.5f);
            if (join && joinNote != "") Txt(g, joinNote, bx, by + 14 * s, 14 * s, dim, Face.Roboto, 1);
            else if (join && GameBridge.Joining) Txt(g, "Esc gives up", bx, by + 14 * s, 14 * s, Argb(0.35f, 1, 1, 1), Face.Roboto, 1);
            if (progress < 1) Fill(g, red, bx, by, bw * progress, 2 * s);
            else
            {
                float t = (float)(clock.Elapsed.TotalSeconds % 1.6 / 1.6), seg = bw * 0.25f;
                float sx = bx - seg + (bw + seg) * t, ex = Math.Min(bx + bw, sx + seg);
                sx = Math.Max(bx, sx);
                if (ex > sx) Fill(g, red, sx, by, ex - sx, 2 * s);
            }
        }
        else
        {
            // the load as its steps: done ones ticked, the running one lit, the rest to come; the bar and the time left
            // are learnt from the last loads
            int n = LoadEta.Count, cur = Math.Clamp(LoadEta.Shown < 0 ? 1 : LoadEta.Shown, 0, n);
            float ly = by - 64 * s - n * 24 * s;
            if (loadingWhat != "") Txt(g, Trim(loadingWhat, 40), bx, ly - 34 * s, 15 * s, dim, Face.Roboto, 1.5f);
            for (int i = 0; i < n; i++)
            {
                // a load from the title skips the start; it is shown done
                bool done = i < cur, now = i == cur;
                var col = now ? 0xFFFFFFFF : done ? Argb(0.5f, 0.8f, 0.8f, 0.8f) : Argb(0.28f, 1, 1, 1);
                if (done) Txt(g, "✓", bx, ly + i * 24 * s, 15 * s, col, Face.Roboto, 0);
                else if (now) Fill(g, red, bx + 3 * s, ly + i * 24 * s + 6 * s, 8 * s, 8 * s);
                else Fill(g, Argb(0.28f, 1, 1, 1), bx + 5 * s, ly + i * 24 * s + 8 * s, 4 * s, 4 * s);
                Txt(g, LoadEta.Names[i], bx + 22 * s, ly + i * 24 * s, 15 * s, col, Face.Roboto, 1.5f);
                if (now)
                {
                    var t = $"{LoadEta.StepElapsed:0} s";
                    Txt(g, t, bx + bw - TextWidth(t, 14 * s, Face.Roboto, 1), ly + i * 24 * s, 14 * s, dim, Face.Roboto, 1);
                }
            }
            var head = cur >= n ? "READY" : $"STEP {cur + 1} OF {n}{dots}";
            Txt(g, head, bx, by - 44 * s, Size * s, 0xFFFFFFFF, Face.Mont, 6);
            Fill(g, red, bx, by, bw * LoadEta.WholeFraction, 2 * s);
            var eta = LoadEta.Eta;
            Txt(g, eta, bx + bw - TextWidth(eta, 15 * s, Face.Roboto, 1.5f), by + 12 * s, 15 * s, dim, Face.Roboto, 1.5f);
            var left = Math.Max(0, n - cur - 1);
            var el = $"{LoadEta.SincePicked:0} s since play  ·  " + (left == 0 ? "last step" : $"{left} more step{(left == 1 ? "" : "s")} after this");
            Txt(g, el, bx, by + 12 * s, 15 * s, Argb(0.4f, 1, 1, 1), Face.Roboto, 1.5f);
        }
        if (status != "") Txt(g, Trim(status, 110), X * s, height - 44 * s, 14 * s, Argb(0.38f, 1, 1, 1), Face.Roboto, 1);
    }

    // ---- pages: options, mods, saves

    const float Left = 60, ControlWidth = 380, RowHeight = 54;

    // the lists narrow on squarer screens (4:3, 5:4, 16:10) so the details pane beside them always fits
    static float Gap => width / S < 1700 ? 60 : 160;
    // on wide screens (21:9 and up) the pane keeps a 16:9 width, or its picture would push the text off the page
    static float PaneWidth(float x) => Math.Min(width - 80 * S - x, 720 * S);
    static float ContentWidth => Math.Clamp(width / S - Left - Gap - 80 - 400, 600, 960);
    static readonly uint Red = Argb(1, 0.9f, 0.14f, 0.1f), Ink = Argb(1, 0.05f, 0.03f, 0.03f);

    static void DrawPage(IntPtr g)
    {
        float s = S, left = Left * s;
        if (screen == Screen.Servers)
        {
            DrawServersPage(g);
            BackPlate(g);
            if (status != "") Txt(g, Trim(status, 120), left, height - 90 * s, 14 * s, StatusColor, Face.Roboto, 1);
            return;
        }
        if (screen == Screen.Profiles)
        {
            DrawProfilesPage(g);
            BackPlate(g);
            if (status != "") Txt(g, Trim(status, 120), left, height - 90 * s, 14 * s, StatusColor, Face.Roboto, 1);
            return;
        }
        if (screen == Screen.Mods)
        {
            DrawModsPage(g);
            BackPlate(g);
            if (status != "") Txt(g, Trim(status, 120), left, height - 130 * s, 14 * s, StatusColor, Face.Roboto, 1);
            return;
        }
        var heading = screen switch { Screen.Options => modSettings != null ? modSettingsName : "Settings", Screen.Mods => "Mods", _ => mp ? "Host a Saved Game" : "Load Game" };
        Txt(g, heading, left, 38 * s, 44 * s, 0xFFFFFFFF, Face.Bold, 1);

        float top = 112 * s;
        if (screen == Screen.Options)
        {
            var tabs = OptionTabs;
            tab = (tab % tabs.Count + tabs.Count) % tabs.Count;
            float tx = left;
            for (int i = 0; i < tabs.Count; i++)
            {
                var index = i;
                tx += Plate(g, "tab" + i, tabs[i].Name, tx, 100 * s, 22, i == tab, () => { tab = index; scroll = 0; described = null; }) + 6 * s;
            }
            top = 170 * s;
        }
        else
        {
            var sub = screen == Screen.Mods
                ? $"{mods.Count(m => m.On)} of {mods.Count} on  ·  applied when you leave this page  ·  kept per profile"
                : $"{Shown.Count} {(mp ? "multiplayer " : "")}saved game{(Shown.Count == 1 ? "" : "s")} in profile {Profiles.Active.Name}  ·  click one to {(mp ? "host" : "play")} it";
            Txt(g, sub, left + 2 * s, 100 * s, 16 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 1);
            top = 150 * s;
        }

        float bottom = height - 120 * s;
        switch (screen)
        {
            case Screen.Options: OptionRows(g, top, bottom); break;
            case Screen.Load: SaveRows(g, top, bottom); break;
        }

        BackPlate(g);
        if (status != "") Txt(g, Trim(status, 120), left, height - 90 * s, 14 * s, StatusColor, Face.Roboto, 1);
    }

    // OPTIONS, or one mod's settings (opened from its page under MODS)
    static GameOptions.Tab modSettings;
    static string modSettingsName = "";
    static List<GameOptions.Tab> OptionTabs => modSettings != null ? new List<GameOptions.Tab> { modSettings } : GameOptions.Tabs.Where(t => t.Name != "CUSTOM GAME").ToList();

    internal static void OpenModSettings(string name, GameOptions.Tab rows)
    {
        modSettings = rows;
        modSettingsName = name;
        tab = 0;
        Go(Screen.Options);
    }

    // Back at the bottom right
    static void BackPlate(IntPtr g)
    {
        float s = S, bw = PlateWidth("Back", 21);
        Plate(g, "back", "Back", width - 80 * s - bw, height - 60 * s - 40 * s, 21, false, Back);
    }

    // The rows take the left half; what the row in hand does is shown on the right.
    static void OptionRows(IntPtr g, float top, float bottom)
    {
        float s = S, left = Left * s, rowH = RowHeight * s, cw = Math.Min(ContentWidth * s, width - left * 2);
        var tabs = OptionTabs;
        var tab0 = tabs[(tab % tabs.Count + tabs.Count) % tabs.Count];
        var opts = tab0.Options;
        GameOptions.Option current = null;
        ListView(g, opts, left, top, cw, bottom, rowH, (opt, y, _) =>
        {
            var key = "o:" + opt.Key;
            var hit = opt.Kind == "picture"
                ? AddHit(key, left, y, cw, rowH, () => ChoosePicture(opt.Help), () => ResetPicture(opt.Help), () => ChoosePicture(opt.Help))
                : AddHit(key, left, y, cw, rowH, () => GameOptions.Step(opt, 1), () => GameOptions.Step(opt, -1), () => GameOptions.Step(opt, 1));
            var hot = Hot(hit);
            if (hot) described = key;
            if (described == key) current = opt;
            RowBack(g, key, left, y, cw, rowH, hot || described == key);
            float k = anim.GetValueOrDefault(key);
            Txt(g, opt.Label, left + (18 + 6 * k) * s, y + (rowH - 24 * s) / 2 - 2 * s, 22 * s, Argb(0.85f + 0.15f * k, 1, 1, 1), Face.Mont, 0.5f);
            Control(g, opt, key, left + cw - (ControlWidth + 18) * s, y, ControlWidth * s, rowH);
        });
        current ??= opts.FirstOrDefault();
        if (current != null)
        {
            var info = current.Kind switch
            {
                "slider" => $"From {Num(current, current.Min)} to {Num(current, current.Max)}.\nDefault: {Num(current, current.DefFloat)}.",
                "toggle" => $"Default: {(current.DefBool ? "On" : "Off")}.",
                _ => (current.Options.Count > 0 && current.Options.Count <= 12 ? string.Join(" · ", current.Options.Select(x => current.Key == "Gui.Language" ? x : x)) + "\n" : "")
                     + (string.IsNullOrEmpty(current.DefString) ? "" : $"Default: {current.DefString}."),
            };
            if (current.Entry != null)
            {
                Info(g, current.Label, (current.Help != "" ? current.Help + "\n\n" : "") + info
                    + (current.NeedsRestart ? "\n\nThis mod applies its changes on the next start: the game restarts with them when you press play."
                        : "\n\nSaved to the mod's own settings file; the mod takes it at once.")
                    + "\nThe same settings are in the game's pause menu › Mod settings.");
                return;
            }
            if (current.Kind == "picture")
            {
                var file = CustomArt.Get(current.Help);
                Info(g, current.Label, (current.Help == CustomArt.Logo
                        ? "Your own logo at the top left of the title page, in place of the game's. A PNG with a transparent background looks best; it is drawn 195 wide at 1080p, taller pictures are cut at 162."
                        : "Your own picture behind the title page, in place of the game's title scene. It fills the screen and is cropped to it; the left side is shaded so the menu reads.")
                    + "\n\nPNG, JPG, BMP or GIF. A copy is kept by the launcher, so the file can be moved afterwards. For every profile."
                    + (file != null ? "\n\nIn use: your picture. GAME'S (or ←) goes back to the game's own." : "\n\nIn use: the game's own.")
                    + "\n\nCUSTOM… (click, Enter or →) opens the picture to use.");
                return;
            }
            if (current.Key == Telemetry.Key)
                info += "\n\nHelps fix what breaks and see what is used. Sent to sotf-mods.com with a random id made on this PC: "
                    + "the launcher and Windows versions, your language, which pages and buttons are used (counts), how long you play, "
                    + "your mods and their versions, and after a crash or mod errors a report with the errors and the end of the "
                    + "game's log, with names, folders, Steam ids, IP and e-mail addresses removed. The title then shows a code "
                    + "(SML-XXXX-XXXX) to give when you ask for help.\n\nNever sent: your Steam name or id, profile, save or "
                    + "server names, passwords. Off: nothing is sent and what was waiting is deleted.";
            if (current.Key == GameOptions.PreloadKey)
                info += "\n\nWhile you are in the menu the game already loads the last save of the active profile, so CONTINUE "
                    + "starts at once. The title page shows how far it is. Mods, profiles and other saves can still be chosen: "
                    + "the game then goes back to its title first. Off: nothing loads until you press play.";
            Info(g, current.Label, info + (current.Key.StartsWith("Launcher.") ? "\n\nClick or use ← → to change it. Saved with the launcher."
                : LiveOptions.AtStartOnly(current.Key)
                    ? "\n\nClick or use ← → to change it. Saved to the game's own settings; the game behind the menu restarts to take it when you leave this page."
                    : LiveOptions.NotListened(current.Key)
                        ? "\n\nClick or use ← → to change it. Saved to the game's own settings. With a save preloaded the game behind the menu restarts to take it when you leave this page."
                        : "\n\nClick or use ← → to change it. Saved to the game's own settings and applied to the game at once."));
        }
    }

    static string Num(GameOptions.Option o, float v) => o.Round || o.Max > 2 ? Math.Round(v).ToString() : Math.Round(v * 100) + "%";

    // ---- PROFILES: every profile in a list, and what can be done with the one picked at the right
    static string profSel;

    static void DrawProfilesPage(IntPtr g)
    {
        float s = S, left = Left * s, top = 150 * s, bottom = height - 120 * s, rowH = 84 * s, cw = Math.Min(ContentWidth * s, width - left * 2);
        var all = Profiles.All;
        var active = Profiles.Active;
        Txt(g, "Profiles", left, 38 * s, 44 * s, 0xFFFFFFFF, Face.Bold, 1);
        Txt(g, "Each keeps its own mods, game settings and saved games", left + 2 * s, 100 * s, 16 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 1);
        var sel = all.FirstOrDefault(p => p.Name == profSel) ?? active;
        profSel = sel.Name;
        var items = all.ToList();
        items.Add(null); // + NEW PROFILE
        ListView(g, items, left, top, cw, bottom, rowH, (p, y, _) =>
        {
            if (p == null)
            {
                const string nk = "pf:new";
                bool typing = editing == "new";
                var nh = AddHit(nk, left, y, cw, rowH, typing ? CommitEdit : () => { editing = "new"; editText = "Profile " + (Profiles.All.Count + 1); editFresh = true; });
                RowBack(g, nk, left, y, cw, rowH, Hot(nh) || typing);
                float nkk = anim.GetValueOrDefault(nk);
                Txt(g, typing ? editText + Caret() : "+  NEW PROFILE", left + (22 + 6 * nkk) * s, y + 16 * s, 22 * s, Argb(0.75f + 0.25f * nkk, 1, 1, 1), Face.Mont, 0.5f);
                Txt(g, typing ? "Enter to create  ·  Esc to cancel" : $"Starts with the mods and settings of {(Profiles.IsVanilla(active) ? Profiles.Default : active.Name)}, no saved games",
                    left + (22 + 6 * nkk) * s, y + 50 * s, 15 * s, Argb(0.5f + 0.3f * nkk, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
                return;
            }
            var prof = p;
            var key = "pf:" + p.Name;
            var hit = AddHit(key, left, y, cw - 56 * s, rowH, () => { profSel = prof.Name; confirm = null; if (editing?.StartsWith("rename:") == true) editing = null; });
            var star = AddHit(key + ":fav", left + cw - 56 * s, y, 56 * s, rowH, () => Profiles.SetFavorite(prof.Name, !prof.Favorite), nav: false);
            RowBack(g, key, left, y, cw, rowH, Hot(hit) || Hot(star) || p == sel);
            float k = anim.GetValueOrDefault(key);
            if (p == active) Fill(g, Red, left, y + 16 * s, 3 * s, rowH - 32 * s);
            var title = editing == "rename:" + p.Name ? editText + Caret() : p.Name.ToUpperInvariant();
            Txt(g, title, left + (22 + 6 * k) * s, y + 16 * s, 22 * s, Argb(0.85f + 0.15f * k, 1, 1, 1), Face.Mont, 0.5f);
            Txt(g, ProfileLine(p), left + (22 + 6 * k) * s, y + 50 * s, 15 * s, Argb(0.5f + 0.3f * k, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
            Star(g, left + cw - 28 * s, y + rowH / 2, 9 * s, p.Favorite ? Argb(1, 1, 0.961f, 0) : Argb(Hot(star) ? 0.8f : 0.25f, 1, 1, 1), p.Favorite);
        });

        // the one picked
        float ix = (Left + ContentWidth + Gap) * s, iw = PaneWidth(ix);
        if (iw < 220 * s) return;
        bool on = sel == active, fixedName = sel.Name == Profiles.Default || Profiles.IsVanilla(sel);
        float ty = 150 * s;
        var renaming = editing == "rename:" + sel.Name;
        Txt(g, renaming ? editText + Caret() : Trim(sel.Name, 28), ix, ty, 34 * s, 0xFFFFFFFF, Face.Bold, 0.5f);
        Fill(g, Argb(0.25f, 1, 1, 1), ix, ty + 50 * s, iw, Math.Max(1, 2 * s));
        var buttons = new List<(string key, string label, bool lit, Action run)>();
        if (on)
        {
            if (!Profiles.IsVanilla(sel)) buttons.Add(("pb:mods", "Mods", false, () => Go(Screen.Mods)));
            buttons.Add(("pb:opts", "Game settings", false, () => Go(Screen.Options)));
            if (saves.Count > 0) buttons.Add(("pb:saves", "Saved games", false, () => { mp = false; Go(Screen.Load); }));
        }
        else buttons.Add(("pb:use", "Use this profile", true, () => SwitchProfile(sel.Name)));
        if (!fixedName) buttons.Add(("pb:rename", renaming ? "Keep name" : "Rename", false, renaming ? CommitEdit : () => { editing = "rename:" + sel.Name; editText = sel.Name; editFresh = true; }));
        buttons.Add(("pb:fav", sel.Favorite ? "Unfavourite" : "Favourite", false, () => Profiles.SetFavorite(sel.Name, !sel.Favorite)));
        if (!Profiles.IsVanilla(sel)) buttons.Add(("pb:export", "Export", false, () => ExportProfile(sel.Name)));
        if (!on && !fixedName)
            buttons.Add(("pb:delete", confirm == "pf:" + sel.Name ? "Sure? Delete" : "Delete", false, () =>
            {
                if (confirm != "pf:" + sel.Name) { confirm = "pf:" + sel.Name; return; }
                confirm = null;
                if (Profiles.Delete(sel.Name)) { Ok("Profile " + sel.Name + " deleted; its saved games moved to " + Profiles.Default + "."); profSel = null; mods = ReadMods(); }
            }));
        buttons.Add(("pb:import", "Import a profile", false, ImportProfile));
        float by = PlateRows(g, buttons, ix, ty + 70 * s, iw) + 10 * s;
        // what its title menu shows (lit = shown)
        var m = sel.Menu;
        Txt(g, "TITLE MENU", ix, by, 13 * s, Argb(0.55f, 1, 1, 1), Face.Roboto, 3);
        by += 24 * s;
        var menuButtons = new List<(string key, string label, bool lit, Action run)>
        {
            ("pm:cont", "Continue", !m.HideContinue, () => Profiles.ChangeMenu(sel, x => x.HideContinue = !x.HideContinue)),
            ("pm:single", "Single player", m.ShowSingle, () => Profiles.ChangeMenu(sel, x => x.HideSingle = !x.HideSingle)),
            ("pm:multi", "Multiplayer", !m.HideMulti, () => Profiles.ChangeMenu(sel, x => x.HideMulti = !x.HideMulti)),
        };
        if (m.HasServer) menuButtons.Add(("pm:server", "Play on " + Trim(m.ServerName, 18), true, null));
        by = PlateRows(g, menuButtons, ix, by, iw);
        var presets = new List<(string key, string label, bool lit, Action run)>
        {
            ("pm:full", "Full menu", false, () => Profiles.ChangeMenu(sel, x => x.HideContinue = x.HideSingle = x.HideMulti = false)),
            ("pm:sp", "Single player only", false, () => Profiles.ChangeMenu(sel, x => { x.HideContinue = x.HideSingle = false; x.HideMulti = true; })),
        };
        if (m.HasServer)
        {
            presets.Add(("pm:srvonly", "Server only", false, () => Profiles.ChangeMenu(sel, x => x.HideContinue = x.HideSingle = x.HideMulti = true)));
            presets.Add(("pm:unpin", "Unpin server", false, () => Profiles.Pin(sel, null)));
        }
        by = PlateRows(g, presets, ix, by, iw);
        var text = ProfileLine(sel) + (sel.LastUsed > DateTime.MinValue && !on ? "  ·  last used " + Ago(sel.LastUsed) : "") + "\n\n"
            + (Profiles.IsVanilla(sel) ? "The game as it ships: no mod loads at all. Saved games made here stay here.\n\n"
                : sel.Name == Profiles.Default ? "The first profile. It cannot be renamed or deleted; saved games of deleted profiles move here.\n\n" : "")
            + (on ? "In use: the menu shows its saved games, and MODS and OPTIONS change this profile."
                : "USE THIS PROFILE restarts the game behind the menu with its mods and settings (a few seconds); you stay on this page.")
            + (!on && !fixedName ? "\n\nDELETE asks twice. Its saved games are kept: they move to " + Profiles.Default + "." : "")
            + "\n\nTITLE MENU: lit buttons show on the title. A single-player modpack can hide MULTIPLAYER; a server's profile can show only PLAY ON its server ("
            + (m.HasServer ? "pinned: " + Trim(m.ServerName, 30) : "pin one from SERVERS › a server › PIN TO PROFILE") + ")."
            + "\n\nEXPORT saves it as a .sotfprofile file (its mods from sotf-mods.com, its title menu and pinned server) that IMPORT, or the SotF Mods Manager, can read."
            + (renaming ? "\n\nType the new name: Enter to keep it, Esc to cancel." : "");
        Para(g, text, ix, by + 8 * s, iw, 20 * s, Argb(0.7f, 1, 1, 1), bottom);
    }

    // ---------------------------------------------------------------- servers

    // the SERVERS page replaces the game's server list: FEATURED servers (the SotF Mods Launcher Server mod, listed on
    // sotf-mods.com, with picture, rich title, MOTD and modpack), players' games (Steam lobbies) and dedicated servers;
    // search by name or by player, language, mode, friends only, not full; DIRECT and passwords. The game's own pages are
    // never shown.
    static string srvSel, srvQuery = "", srvLang = "", directState = "";
    static int srvSource, srvBy, srvMode; // source: 0 all, 1 featured, 2 players' games, 3 dedicated, 4 favorites; by: 0 name, 1 player
    static bool srvFriends, srvNotFull;
    static ServerMods.Server directFound, passFor;
    static readonly string[] SourceNames = { "All", "Featured", "Players' games", "Dedicated", "Favorites" };
    static readonly string[] ModeFilter = { "All modes", "Normal", "Hard", "HardSurvival", "Peaceful", "Creative", "Custom" };
    static readonly Dictionary<string, (int scans, int count, ServerMods.Plan plan)> plans = new();

    static void RefreshServers()
    {
        Featured.Refresh();
        if (srvSource is 0 or 1 or 2 or 4) ServerMods.Refresh();
        if (srvSource is 0 or 1 or 3 or 4) ServerMods.RefreshDedicated();
    }

    static void SetSource(int source)
    {
        if (srvSource == source) return;
        srvSource = source;
        srvSel = null;
        scroll = 0;
        if (source is 0 or 2 or 4 && ServerMods.State is "idle" or "failed" or "waiting") ServerMods.Refresh();
        if (source is 0 or 1 or 3 or 4 && ServerMods.DedicatedState is "idle" or "failed" or "waiting") ServerMods.RefreshDedicated();
        if (Featured.State is "idle" or "failed") Featured.Refresh();
    }

    static string NormMode(string m) => (m ?? "").Replace(" ", "").Replace("_", "").ToLowerInvariant();

    // a featured server also seen on Steam: Steam's details (how to connect, ping, version) go with it
    static void FillFromSteam(ServerMods.Server f, IEnumerable<ServerMods.Server> lobbies, IEnumerable<ServerMods.Server> dedicated)
    {
        if (f.Dedicated)
        {
            var d = dedicated.FirstOrDefault(x => x.Ip == f.Ip && (x.Port == f.Port || x.QueryPort == f.QueryPort && f.QueryPort != 0));
            if (d == null) return;
            f.Guid = d.Guid; f.Hash = d.Hash; f.Ping = d.Ping; f.VersionOk = d.VersionOk; f.HasSave = d.HasSave; f.IpNum = d.IpNum;
            if (f.ServerId == 0) f.ServerId = d.ServerId;
            if (f.Port == 0) f.Port = d.Port;
            if (f.QueryPort == 0) f.QueryPort = d.QueryPort;
        }
        else if (lobbies.FirstOrDefault(x => x.Lobby == f.Lobby) is { } l)
        {
            f.Friend = l.Friend;
            if (f.PlayerNames.Count == 0) f.PlayerNames = l.PlayerNames;
        }
    }

    // the servers of the source, before the filters
    static List<ServerMods.Server> SourceServers()
    {
        var lobbies = ServerMods.List;
        var dedicated = ServerMods.DedicatedList;
        var featured = Featured.List;
        foreach (var f in featured) FillFromSteam(f, lobbies, dedicated);
        var keys = featured.Select(f => f.Key).ToHashSet();
        IEnumerable<ServerMods.Server> l = srvSource switch
        {
            1 => featured,
            2 => featured.Where(f => !f.Dedicated).Concat(lobbies.Where(x => !keys.Contains(x.Key))),
            3 => featured.Where(f => f.Dedicated).Concat(dedicated.Where(x => !keys.Contains(x.Key))),
            _ => featured.Concat(lobbies.Where(x => !keys.Contains(x.Key))).Concat(dedicated.Where(x => !keys.Contains(x.Key))),
        };
        if (srvSource == 4)
        {
            var favs = l.Where(Favorites.Is).ToList();
            var online = favs.Select(Favorites.KeyOf).ToHashSet();
            if (directFound != null && Favorites.Is(directFound)) online.Add(Favorites.KeyOf(directFound));
            l = favs.Concat(Favorites.Missing(online));
        }
        if (directFound != null && srvSource is 0 or 3) l = new[] { directFound }.Concat(l.Where(x => x.Key != directFound.Key));
        return l.ToList();
    }

    static bool PassesSearch(ServerMods.Server sv, string q)
    {
        if (q == "") return true;
        if (srvBy == 1) return Featured.PlayersOf(sv).Any(n => n.Contains(q, StringComparison.OrdinalIgnoreCase));
        return sv.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
               || sv.Featured && (RichPlain(sv.Title).Contains(q, StringComparison.OrdinalIgnoreCase) || RichPlain(sv.Motd).Contains(q, StringComparison.OrdinalIgnoreCase)
                                  || sv.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)));
    }

    static List<ServerMods.Server> ShownServers(List<ServerMods.Server> all)
    {
        var q = (editing == "srv:q" ? editText : srvQuery).Trim();
        IEnumerable<ServerMods.Server> l = all;
        if (srvFriends) l = l.Where(x => x.Friend);
        if (srvNotFull) l = l.Where(x => x.Limit == 0 || x.Members < x.Limit);
        if (srvMode > 0) l = l.Where(x => NormMode(x.Mode) == NormMode(ModeFilter[srvMode]));
        if (srvLang != "") l = l.Where(x => Featured.LanguagesOf(x).Contains(srvLang));
        // by player: Steam is asked who is on the dedicated servers that are left (a few at a time)
        if (srvBy == 1 && q.Length >= 2) Featured.AskPlayers(l);
        return l.Where(x => PassesSearch(x, q)).ToList();
    }

    static void NextLanguage(List<ServerMods.Server> all)
    {
        var langs = all.SelectMany(Featured.LanguagesOf).GroupBy(x => x).OrderByDescending(x => x.Count()).Select(x => x.Key).ToList();
        int at = srvLang == "" ? -1 : langs.IndexOf(srvLang);
        srvLang = at + 1 < langs.Count ? langs[at + 1] : "";
        srvSel = null;
        scroll = 0;
    }

    static void CommitServerEdit()
    {
        var what = editing;
        var text = editText;
        editing = null;
        if (what == "srv:q") { srvQuery = text.Trim(); srvSel = null; scroll = 0; }
        else if (what == "srv:direct")
        {
            var address = text.Trim();
            if (address == "") return;
            if (!address.Contains(':')) { status = "Type the address as ip:port, e.g. 203.0.113.7:27016"; return; }
            directState = "looking";
            status = "";
            ServerMods.Direct(address, sv =>
            {
                directState = "";
                if (sv == null) status = "Nothing answered at " + address + ": check the address and its port";
                else { directFound = sv; if (srvSource is 1 or 2) srvSource = 3; srvSel = sv.Key; status = ""; }
                Redraw();
            });
        }
        else if (what == "srv:pass" && passFor != null)
        {
            var sv = passFor;
            passFor = null;
            // the profile's pinned server: typed once
            var m = Profiles.Active.Menu;
            if (m.HasServer && (Favorites.KeyOf(sv) == m.ServerKey || sv.Dedicated && sv.Ip + ":" + sv.Port == m.ServerAddress))
                Profiles.ChangeMenu(Profiles.Active, x => x.ServerPassword = text);
            JoinServer(sv, text);
        }
    }

    // what joining takes (or installing the whole modpack), worked out again only when the mods on disk change
    static ServerMods.Plan PlanOf(ServerMods.Server sv, bool all = false)
    {
        if (sv.Mods == null || Catalog.State != "ready") return null;
        var key = (all ? "all|" : "") + sv.Key;
        if (plans.TryGetValue(key, out var c) && c.scans == Catalog.Scans && c.count == sv.Mods.Count) return c.plan;
        var p = ServerMods.PlanFor(sv, all);
        plans[key] = (Catalog.Scans, sv.Mods.Count, p);
        return p;
    }

    static string ServerLine(ServerMods.Server sv, bool shortForm = false)
    {
        if (sv.Offline) return $"not in the list now  ·  JOIN looks for it at {sv.Ip}:{sv.Port}";
        var bits = new List<string> { $"{sv.Members}/{sv.Limit} players" };
        if (sv.Mode != "") bits.Add(Pretty(sv.Mode));
        var langs = Featured.LanguagesOf(sv);
        if (langs.Count > 0) bits.Add(string.Join("/", langs.Select(x => x.ToUpperInvariant())) + (sv.LangGuessed ? "?" : ""));
        if (sv.Dedicated)
        {
            if (sv.Ping > 0) bits.Add(sv.Ping + " ms");
            if (sv.Locked) bits.Add("password");
            if (!sv.VersionOk) bits.Add("another game version");
            if (sv.HasSave && !shortForm) bits.Add("you played here");
        }
        else if (sv.Featured) bits.Add("a player's game");
        if (sv.Friend) bits.Add("a friend's game");
        if (sv.Mods == null) { if (!shortForm) bits.Add("mods not listed"); }
        else
        {
            var p = PlanOf(sv);
            if (p == null) bits.Add($"{sv.Mods.Count} mod{(sv.Mods.Count == 1 ? "" : "s")}");
            else if (p.NoChange) bits.Add(p.Ready.Count == 0 ? "no mods needed" : $"ready: {p.Ready.Count} mod{(p.Ready.Count == 1 ? "" : "s")}");
            else bits.Add(p.Get.Count > 0 ? $"needs {p.Get.Count} mod{(p.Get.Count == 1 ? "" : "s")}" : $"{p.Off.Count} of your mods off for it");
        }
        var q = srvQuery.Trim();
        if (srvBy == 1 && q != "")
        {
            var who = Featured.PlayersOf(sv).Where(n => n.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (who.Count > 0) bits.Insert(0, "playing: " + string.Join(", ", who));
        }
        return string.Join("  ·  ", bits);
    }

    static ServerMods.Server lastJoin;
    static bool joinFromTitle;

    static void JoinServer(ServerMods.Server sv, string password = null)
    {
        lastJoin = sv;
        joinFromTitle = screen == Screen.Title;
        if (sv.Dedicated && !sv.VersionOk) { status = "It runs another version of the game: it cannot be joined."; return; }
        if (sv.Members >= sv.Limit && sv.Limit > 0) { status = "It is full."; return; }
        if (sv.Dedicated && sv.Locked && password == null) { passFor = sv; editing = "srv:pass"; editText = ""; status = ""; return; }
        // a featured server that Steam's list has not shown: asked for by its address first (how to connect to it)
        if (sv.Dedicated && sv.Guid == "")
        {
            status = "Finding it on Steam...";
            // its address (query port, then game port); then this PC itself: a server hosted at home is not reached through
            // its own public address from inside (most routers do not loop back), so it is asked for on 127.0.0.1 and taken
            // only if its Steam id is the one sotf-mods.com gave
            var tries = new List<(string address, bool local)>();
            if (sv.QueryPort != 0) tries.Add(($"{sv.Ip}:{sv.QueryPort}", false));
            tries.Add(($"{sv.Ip}:{sv.Port}", false));
            if (sv.ServerId != 0 && sv.Port != 0)
            {
                // the game's request takes the game port; this PC's LAN addresses, then loopback
                try
                {
                    foreach (var ip in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName()))
                        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(ip))
                            tries.Add(($"{ip}:{sv.Port}", true));
                }
                catch { }
                tries.Add(($"127.0.0.1:{sv.Port}", true));
            }
            int at = 0;
            void Next() => ServerMods.Direct(tries[at].address, x => Found(x));
            void Found(ServerMods.Server d)
            {
                var local = tries[at].local;
                if (local && d != null && d.ServerId != sv.ServerId) d = null; // another server on this PC
                if (d == null && ++at < tries.Count) { Next(); return; }
                OnUi(() =>
                {
                    if (d == null) { status = "It does not answer on Steam right now."; Redraw(); return; }
                    if (local) { sv.Ip = d.Ip != "" ? d.Ip : tries[at].address.Split(':')[0]; RLog.Msg($"[Launcher] join: the server is on this PC, joining it on {sv.Ip}"); }
                    sv.Guid = d.Guid; sv.Hash = d.Hash; sv.VersionOk = d.VersionOk; sv.Ping = d.Ping;
                    if (sv.Offline) { sv.Locked = d.Locked; sv.Members = d.Members; sv.Limit = d.Limit; }
                    if (sv.ServerId == 0) sv.ServerId = d.ServerId;
                    if (sv.Port == 0) sv.Port = d.Port;
                    status = "";
                    if (sv.Guid == "") { status = "Steam does not give the server's game id: try DIRECT."; Redraw(); return; }
                    JoinServer(sv, password);
                });
            }
            Next();
            return;
        }
        var start = new GameBridge.Start { Lobby = sv.Dedicated ? 0 : sv.Lobby, Server = sv, Password = password ?? "", Multiplayer = true, What = "Joining " + (sv.Name == "" ? "the server" : sv.Name) };
        var plan = PlanOf(sv);
        if (plan == null || plan.NoChange) { Pick(Choice.Play, null, start); return; }
        if (Catalog.Working) { status = "Wait for the downloads to finish, then join."; return; }
        Catalog.ForServer(sv, plan, () => Pick(Choice.Play, null, start));
    }

    // the server's whole modpack (optional mods too) into a profile of its own, without joining
    static void InstallModpack(ServerMods.Server sv)
    {
        var plan = PlanOf(sv, true);
        if (plan == null) { status = "sotf-mods.com is not reachable now."; return; }
        if (Catalog.Working) { status = "Wait for the downloads to finish."; return; }
        if (plan.NoChange && Profiles.Active.Name.StartsWith("Server ")) { status = "You have its modpack in this profile."; return; }
        Catalog.ForServer(sv, plan, () =>
        {
            Ok($"Modpack installed: profile Server {Trim(sv.Name, 30)}");
            ApplyChanges(Screen.Servers);
            Redraw();
        });
    }

    static void DrawServersPage(IntPtr g)
    {
        float s = S, left = Left * s, top = 250 * s, bottom = height - 120 * s, cw = Math.Min(ContentWidth * s, width - left * 2);
        var all = SourceServers();
        var list = ShownServers(all);
        bool steamBusy = ServerMods.State == "refreshing" || ServerMods.DedicatedState == "refreshing";
        bool busy = steamBusy || Featured.State == "refreshing";
        Txt(g, "Servers", left, 38 * s, 44 * s, 0xFFFFFFFF, Face.Bold, 1);
        int featuredCount = all.Count(x => x.Featured);
        var sub = (list.Count == all.Count ? $"{all.Count} server{(all.Count == 1 ? "" : "s")}" : $"{list.Count} of {all.Count}")
                  + (featuredCount > 0 ? $"  ·  {featuredCount} featured" : srvSource == 1 && Featured.State == "none" ? "  ·  the featured list opens soon on sotf-mods.com" : "")
                  + (Featured.Asking > 0 ? $"  ·  asking {Featured.Asking} servers who is playing..." : busy ? "  ·  more coming..." : "  ·  joining gets the mods it needs");
        if ((srvSource == 1 ? Featured.State : ServerMods.State) == "waiting") sub = "Waiting for the game to reach Steam...";
        Txt(g, sub, left + 2 * s, 100 * s, 16 * s, Argb(0.5f, 1, 1, 1), Face.Roboto, 1);

        // the sources, DIRECT and REFRESH
        float cx = left, cy = 140 * s;
        for (int i = 0; i < SourceNames.Length; i++)
        {
            var index = i;
            cx += Plate(g, "sf:src" + i, SourceNames[i], cx, cy, 14, srvSource == i, () => SetSource(index)) + 6 * s;
        }
        cx += 22 * s;
        var typingAddress = editing == "srv:direct";
        cx += Plate(g, "sf:direct", typingAddress ? "ip:port  " + editText + Caret() : directState == "looking" ? "Looking..." : "Direct", cx, cy, 14, typingAddress,
            typingAddress ? CommitEdit : () => { editing = "srv:direct"; editText = ""; }) + 6 * s;
        Plate(g, "sf:refresh", busy ? "Refreshing" : "Refresh", cx, cy, 14, false, RefreshServers);

        // the search and the filters
        cx = left;
        cy = 192 * s;
        var searching = editing == "srv:q";
        var hint = srvBy == 1 ? "Search a player" : "Search a server";
        cx += Plate(g, "sf:q", searching ? editText + Caret() : srvQuery == "" ? hint : srvQuery, cx, cy, 14, searching || srvQuery != "",
            searching ? CommitEdit : () => { editing = "srv:q"; editText = srvQuery; }) + 6 * s;
        cx += Plate(g, "sf:by", srvBy == 1 ? "By player" : "By name", cx, cy, 14, false, () => { srvBy = 1 - srvBy; srvSel = null; scroll = 0; }) + 22 * s;
        cx += Plate(g, "sf:lang", srvLang == "" ? "All languages" : Featured.LanguageName(srvLang), cx, cy, 14, srvLang != "", () => NextLanguage(all)) + 6 * s;
        cx += Plate(g, "sf:mode", srvMode == 0 ? "All modes" : Pretty(ModeFilter[srvMode]), cx, cy, 14, srvMode > 0, () => { srvMode = (srvMode + 1) % ModeFilter.Length; srvSel = null; scroll = 0; }) + 6 * s;
        if (srvSource != 3) cx += Plate(g, "sf:fr", "Friends", cx, cy, 14, srvFriends, () => { srvFriends = !srvFriends; srvSel = null; scroll = 0; }) + 6 * s;
        Plate(g, "sf:full", "Not full", cx, cy, 14, srvNotFull, () => { srvNotFull = !srvNotFull; srvSel = null; scroll = 0; });

        if (list.Count == 0)
        {
            string text = busy && all.Count == 0 ? ""
                : all.Count > 0 ? (srvBy == 1 && srvQuery != "" ? (Featured.Asking > 0 ? "Asking the servers who is playing..." : "Nobody by that name on these servers. Players' games only show who is playing for friends and featured servers.") : "None of them passes the filters.")
                : srvSource == 1 ? (Featured.State == "none" || Featured.State == "failed"
                    ? "Featured servers are the ones that run the SotF Mods Launcher Server mod: they show here with their picture, MOTD and modpack. The list on sotf-mods.com opens soon."
                    : "No featured server is online now.")
                : srvSource == 4 ? "No favorites yet: pick a server and press FAVORITE. Favorite dedicated servers stay here when they go offline."
                : srvSource == 3 ? "No dedicated server answered. DIRECT finds one by its address."
                : "No game found. Friends' games show here as well as public ones; private games only by invite (Steam's join).";
            if (text != "") Para(g, text, left, top, cw, 18 * s, Argb(0.6f, 1, 1, 1), bottom);
            return;
        }
        var sel = list.FirstOrDefault(x => x.Key == srvSel) ?? list[0];
        srvSel = sel.Key;
        float rowH = (srvSource == 1 ? 112 : 84) * s;
        ListView(g, list, left, top, cw, bottom, rowH, (sv, y, _) =>
        {
            var server = sv;
            var key = "sv:" + sv.Key;
            var hit = AddHit(key, left, y, cw, rowH, () => { if (srvSel == server.Key && confirm == key) JoinServer(server); srvSel = server.Key; confirm = key; if (editing == "srv:pass") editing = null; });
            RowBack(g, key, left, y, cw, rowH, Hot(hit) || sv == sel);
            float k = anim.GetValueOrDefault(key);
            float a = sv.VersionOk ? 1 : 0.45f;
            if (sv.Featured || sv.Friend || sv == directFound) Fill(g, sv.Featured ? Argb(1, 1, 0.75f, 0.2f) : Red, left, y + 12 * s, 3 * s, rowH - 24 * s);
            float tx = left + (22 + 6 * k) * s;
            if (sv.Featured)
            {
                float th = rowH - 20 * s, tw = MathF.Round(th * 16 / 9);
                if (sv.Thumb == "" && sv.Image == "") Monogram(g, sv.Title != "" ? sv.Title : sv.Name, tx, y + 10 * s, tw, th, a);
                else Picture(g, "svt:" + sv.Key, sv.Thumb != "" ? sv.Thumb : sv.Image, tx, y + 10 * s, tw, th, a);
                tx += tw + 16 * s;
                float tmax = left + cw - 56 * s - tx;
                Rich(g, sv.Title != "" ? sv.Title : sv.Name, tx, y + 10 * s, tmax, 20 * s, Argb((0.9f + 0.1f * k) * a, 1, 1, 1), 1, 1);
                Rich(g, sv.Motd, tx, y + 38 * s, tmax, 14 * s, Argb(0.75f * a, 0.85f, 0.85f, 0.85f), 1, srvSource == 1 ? 2 : 1, 1.4f);
                Txt(g, Trim(ServerLine(sv, true), 80), tx, y + rowH - 26 * s, 13 * s, Argb((0.45f + 0.3f * k) * a, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
                if (sv.Promoted) Txt(g, "★", left + cw - 60 * s, y + 6 * s, 15 * s, Argb(1, 1, 0.75f, 0.2f), Face.Roboto, 0);
            }
            else
            {
                Txt(g, Trim(sv.Name == "" ? "(no name)" : sv.Name, 40), tx, y + 16 * s, 22 * s, Argb((0.85f + 0.15f * k) * a, 1, 1, 1), Face.Mont, 0.5f);
                Txt(g, ServerLine(sv, true), tx, y + 50 * s, 15 * s, Argb((0.5f + 0.3f * k) * a, 0.8f, 0.8f, 0.8f), Face.Roboto, 1);
            }
            if (Favorites.Is(sv)) Txt(g, "♥", left + cw - 62 * s, y + rowH / 2 - 11 * s, 17 * s, Argb(a, 1, 0.35f, 0.4f), Face.Roboto, 0);
            var p = PlanOf(sv);
            uint dot = !sv.VersionOk ? Argb(0.2f, 1, 1, 1) : sv.Mods == null ? Argb(0.35f, 1, 1, 1) : p == null || p.NoChange ? Argb(1, 0.35f, 0.85f, 0.4f) : Argb(1, 1, 0.75f, 0.2f);
            Ellipse(g, dot, left + cw - 34 * s, y + rowH / 2 - 6 * s, 12 * s, 12 * s);
        });

        // the one picked
        float ix = (Left + ContentWidth + Gap) * s, iw = PaneWidth(ix);
        if (iw < 220 * s) return;
        float ty = 140 * s;
        if (sel.Featured && (sel.Image != "" || sel.Thumb != ""))
        {
            float ih = MathF.Min(MathF.Round(iw * 9 / 16), height * 0.24f);
            Picture(g, "svb:" + sel.Key, sel.Image != "" ? sel.Image : sel.Thumb, ix, ty, MathF.Round(iw), MathF.Round(ih), 1);
            ty += ih + 18 * s;
        }
        if (sel.Featured)
        {
            ty += Rich(g, sel.Title != "" ? sel.Title : sel.Name, ix, ty, iw, 28 * s, 0xFFFFFFFF, 1, 2, 1.3f) + 4 * s;
            if (sel.Motd != "") ty += Rich(g, sel.Motd, ix, ty, iw, 16 * s, Argb(0.85f, 0.9f, 0.9f, 0.9f), 1, 2, 1.4f) + 6 * s;
        }
        else
        {
            Txt(g, Trim(sel.Name == "" ? "(no name)" : sel.Name, 28), ix, ty, 34 * s, 0xFFFFFFFF, Face.Bold, 0.5f);
            ty += 50 * s;
        }
        Fill(g, Argb(0.25f, 1, 1, 1), ix, ty, iw, Math.Max(1, 2 * s));
        var plan = PlanOf(sel);
        float by = ty + 16 * s;
        var sb = new List<(string key, string label, bool lit, Action run)>();
        if (editing == "srv:pass" && passFor == sel)
        {
            sb.Add(("sv:pass", "Password: " + new string('*', editText.Length) + Caret(), false, null));
            sb.Add(("sv:join", "Join", true, CommitEdit));
        }
        else
        {
            var join = plan == null || plan.NoChange ? "Join" : plan.Get.Count > 0 ? "Get mods and join" : "Join";
            sb.Add(("sv:join", join, sel.VersionOk, () => JoinServer(sel)));
            if (sel.Featured && sel.Mods is { Count: > 0 }) sb.Add(("sv:pack", "Install modpack", false, () => InstallModpack(sel)));
            var fav = Favorites.Is(sel);
            sb.Add(("sv:fav", fav ? "♥ Favorite" : "♡ Favorite", false, () => { Favorites.Toggle(sel); status = Favorites.Is(sel) ? "Added to your favorites." : "Removed from your favorites."; }));
            var pinned = Profiles.Active.Menu.ServerKey == Favorites.KeyOf(sel);
            sb.Add(("sv:pin", pinned ? "Unpin" : "Pin to profile", false, () =>
            {
                Profiles.Pin(Profiles.Active, pinned ? null : sel);
                Ok(pinned ? "Unpinned from profile " + Profiles.Active.Name + "." : $"PLAY ON {Trim(sel.Name, 30)} is now first on the title of profile {Profiles.Active.Name}.");
            }));
            if (sel.Discord != "") sb.Add(("sv:discord", "Discord", false, () => OpenUrl(sel.Discord)));
            if (sel.Website != "") sb.Add(("sv:web", "Website", false, () => OpenUrl(sel.Website)));
        }
        by = PlateRows(g, sb, ix, by, iw) - 48 * s;
        var t = new System.Text.StringBuilder();
        t.Append(ServerLine(sel)).Append('\n');
        if (sel.Dedicated && sel.Ip != "") t.Append("Address  ").Append(sel.Ip).Append(':').Append(sel.Port).Append('\n');
        var names = Featured.PlayersOf(sel);
        if (names.Count > 0) t.Append("Playing  ").Append(string.Join(", ", names.Take(12))).Append(names.Count > 12 ? $" and {names.Count - 12} more" : "").Append('\n');
        if (sel.Tags.Count > 0) t.Append("Tags  ").Append(string.Join(", ", sel.Tags)).Append('\n');
        t.Append('\n');
        if (sel.Dedicated && !sel.VersionOk) t.Append("It runs another version of the game, so it cannot be joined until one of you updates.\n\n");
        if (sel.Dedicated && sel.Locked && editing != "srv:pass") t.Append("It has a password: JOIN asks for it.\n\n");
        if (sel.Mods == null)
            t.Append(sel.Dedicated
                ? "This server does not list its mods. JOIN goes in with your mods as they are; if the game says a mod is missing, ask its owner which ones it uses."
                : "Its host does not run the SotF Mods Launcher, so its mods are not known. JOIN goes in with your mods as they are; if the game says a mod is missing, ask the host which ones it uses.");
        else if (plan == null)
            t.Append(Catalog.State == "offline" ? "sotf-mods.com cannot be reached: the mods this game needs cannot be got now." : "Loading the list from sotf-mods.com...");
        else
        {
            string Names(IEnumerable<string> x) => string.Join(", ", x);
            if (plan.Get.Count > 0)
            {
                // one line each while few, else one wrapped list (the pane must not run out of room)
                if (plan.Get.Count <= 2)
                {
                    t.Append("TO GET\n");
                    foreach (var (e, v) in plan.Get)
                    {
                        var have = Catalog.LocalOf(e);
                        t.Append("  ").Append(e.Name).Append(' ').Append(v != "" ? v : e.Latest)
                         .Append(have == null ? "  (new)" : $"  (you have {have.Version})").Append('\n');
                    }
                }
                else
                {
                    int fresh = plan.Get.Count(x => Catalog.LocalOf(x.e) == null);
                    t.Append($"TO GET ({plan.Get.Count}{(fresh > 0 ? $", {fresh} new" : "")})  ")
                     .Append(string.Join(", ", plan.Get.Select(x => x.e.Name + " " + (x.version != "" ? x.version : x.e.Latest)))).Append('\n');
                }
                t.Append('\n');
            }
            if (plan.Ready.Count > 0) t.Append(sel.Featured ? "REQUIRED, READY  " : "READY  ").Append(Names(plan.Ready)).Append("\n\n");
            if (plan.Off.Count > 0) t.Append("OFF FOR THIS GAME  ").Append(Names(plan.Off)).Append("  (every player needs them, and the host does not have them)\n\n");
            if (plan.NoVersion.Count > 0) t.Append("VERSION NOT DOWNLOADABLE  ").Append(Names(plan.NoVersion)).Append("  (sotf-mods.com does not have it: JOIN gets the latest, which may not match the host)\n\n");
            if (plan.Unknown.Count > 0) t.Append("NOT ON SOTF-MODS.COM  ").Append(Names(plan.Unknown)).Append("  (ask the host for them)\n\n");
            if (plan.Optional.Count > 0) t.Append(sel.Featured ? "OPTIONAL (IN ITS MODPACK)  " : "THE HOST ALSO USES  ").Append(Names(plan.Optional)).Append("  (not needed to join)\n\n");
            t.Append(plan.NoChange
                ? "You have everything it needs: JOIN goes straight in."
                : $"JOIN gets {(plan.Get.Count > 0 ? "these mods, in the host's versions," : "this ready")} into a profile of its own (Server {Trim(sel.Name, 30)}): your other profiles keep their mods. The game restarts behind the menu with them and joins.");
            if (sel.Featured) t.Append("\nINSTALL MODPACK gets all of them, optional ones too, into that profile without joining.");
        }
        float py = by + 60 * s;
        if (sel.Featured && sel.Description != "")
        {
            py += Rich(g, sel.Description, ix, py, iw, 15 * s, Argb(0.85f, 1, 1, 1), 1, 5, 1.5f) + 10 * s;
            Fill(g, Argb(0.15f, 1, 1, 1), ix, py, iw, 1);
            py += 14 * s;
        }
        Para(g, t.ToString().TrimEnd(), ix, py, iw, 15 * s, Argb(0.7f, 1, 1, 1), bottom);
    }

    static void OpenUrl(string url)
    {
        if (!url.StartsWith("https://")) return;
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { status = "Could not open the link: " + e.Message; }
    }

    // ---- a profile's pinned server (PLAY ON on the title)

    static DateTime pinWait;

    static ServerMods.Server FindPinned(Profiles.MenuSetup m)
    {
        if (!m.HasServer) return null;
        var all = Featured.List.Concat(ServerMods.List).Concat(ServerMods.DedicatedList).ToList();
        foreach (var sv in all) if (Favorites.KeyOf(sv) == m.ServerKey) return sv;
        if (m.ServerAddress != "") foreach (var sv in all) if (sv.Dedicated && sv.Ip + ":" + sv.Port == m.ServerAddress) return sv;
        return null;
    }

    static string PinnedLine(Profiles.MenuSetup m)
    {
        if (pinWait != default) return "Looking for it...";
        var sv = FindPinned(m);
        if (sv == null) return m.ServerKey.StartsWith("p2p:") ? "A player's game: it shows when they host it" : m.ServerAddress != "" ? "Joins it at " + m.ServerAddress : "Not online right now";
        var plan = PlanOf(sv);
        return $"{sv.Members}/{sv.Limit} players" + (sv.Mode != "" ? "  ·  " + Pretty(sv.Mode) : "") + (sv.Locked ? "  ·  password" : "")
            + (plan is { Get.Count: > 0 } ? $"  ·  gets {plan.Get.Count} mod{(plan.Get.Count == 1 ? "" : "s")} first" : "");
    }

    /// <summary>Keeps the pinned server's details fresh while the title shows (sotf-mods.com answers are cached 15 s).</summary>
    static void WatchPinned()
    {
        var m = Profiles.Active.Menu;
        if (!m.HasServer) { pinWait = default; return; }
        if (Featured.State is "idle" or "failed") Featured.Refresh();
        if (m.ServerKey.StartsWith("p2p:") && ServerMods.State is "idle" or "failed") ServerMods.Refresh();
        if (!m.ServerKey.StartsWith("p2p:") && m.ServerAddress != "" && ServerMods.DedicatedState is "idle" or "failed") ServerMods.RefreshDedicated();
        if (pinWait == default) return;
        if (FindPinned(m) != null) { pinWait = default; PlayPinned(); }
        else if ((DateTime.Now - pinWait).TotalSeconds > 25) { pinWait = default; status = Trim(m.ServerName, 40) + " is not online right now."; }
    }

    static void PlayPinned()
    {
        var m = Profiles.Active.Menu;
        var sv = FindPinned(m);
        if (sv == null && m.ServerAddress != "")
        {
            var i = m.ServerAddress.LastIndexOf(':');
            if (i > 0 && int.TryParse(m.ServerAddress[(i + 1)..], out var port))
                sv = new ServerMods.Server { Dedicated = true, Name = m.ServerName, Ip = m.ServerAddress[..i], Port = port, QueryPort = m.ServerQueryPort, Offline = true };
        }
        if (sv == null)
        {
            // a player's game, or the lists are still loading: looked for for a while
            pinWait = DateTime.Now;
            status = "";
            Featured.Refresh();
            if (GameBridge.ReachedTitle) ServerMods.Refresh();
            Redraw();
            return;
        }
        JoinServer(sv, sv.Locked && m.ServerPassword != "" ? m.ServerPassword : null);
    }

    static string ProfileLine(Profiles.Profile p)
    {
        var on = p == Profiles.Active;
        var count = SaveCount(p);
        return (on ? "In use  ·  " : "") + (count == 1 ? "1 saved game" : $"{count} saved games")
            + (Profiles.IsVanilla(p) ? "  ·  no mods" : $"  ·  {(on ? mods.Count(m => m.On) : p.ModsOn.Count)} mods on");
    }

    static void SaveRows(IntPtr g, float top, float bottom)
    {
        float s = S, left = Left * s, rowH = 112 * s, cw = Math.Min(ContentWidth * s, width - left * 2);
        SaveInfo current = null;
        ListView(g, Shown, left, top, cw, bottom, rowH, (save, y, _) =>
        {
            var key = "s:" + save.Id;
            var hit = AddHit(key, left, y, cw, rowH, () => Pick(Choice.Play, save));
            var hot = Hot(hit);
            if (hot) described = key;
            if (described == key) current = save;
            RowBack(g, key, left, y, cw, rowH, hot || described == key);
            float k = anim.GetValueOrDefault(key);
            float tw = 160 * s, th = 90 * s, tx = left + (18 + 6 * k) * s, ty = y + (rowH - th) / 2;
            Picture(g, "sv:" + save.Id, save.Thumbnail, tx, ty, tw, th, 1);
            Txt(g, save.Name, tx + tw + 22 * s, ty + 10 * s, 24 * s, Argb(0.85f + 0.15f * k, 1, 1, 1), Face.Mont, 0.5f);
            Txt(g, RowLine(save), tx + tw + 22 * s, ty + 48 * s, 15 * s, Argb(0.5f + 0.3f * k, 0.8f, 0.8f, 0.8f), Face.Roboto, 1.5f);
        });
        current ??= Shown.FirstOrDefault();
        if (current == null)
        {
            Info(g, "No saved games", $"Profile {Profiles.Active.Name} has none yet. Start a new game and it will be kept here.");
            return;
        }
        // a bigger picture over the info
        float ix = (Left + ContentWidth + Gap) * s, iw = PaneWidth(ix);
        if (iw > 200 * s)
        {
            Picture(g, "svb:" + current.Id, current.Thumbnail, ix, 112 * s, MathF.Round(iw), MathF.Round(iw * 9 / 16), 1);
        }
        SavePane(g, current, iw > 200 * s ? 112 * s + iw * 9 / 16 + 70 * s : 192 * s);
    }

    // ---- what can be done with a saved game: move or copy it to another profile, host a single-player world (or play a
    // hosted one alone), delete it (kept 30 days, UNDO puts it back)

    static string saveAct, lastBin, lastBinName;

    static void SavePane(IntPtr g, SaveInfo save, float ty)
    {
        float s = S, ix = (Left + ContentWidth + Gap) * s, iw = PaneWidth(ix), bottom = height - 120 * s;
        if (iw < 220 * s) return;
        Txt(g, Trim(save.Name, 40), ix, ty, 34 * s, 0xFFFFFFFF, Face.Bold, 0.5f);
        Fill(g, Argb(0.25f, 1, 1, 1), ix, ty + 50 * s, iw, Math.Max(1, 2 * s));
        var others = Profiles.All.Where(p => p != Profiles.Active).ToList();
        var b = new List<(string key, string label, bool lit, Action run)>();
        var id = save.Id;
        if (saveAct == "move:" + id || saveAct == "copy:" + id)
        {
            var copy = saveAct.StartsWith("copy");
            foreach (var p in others)
            {
                var to = p.Name;
                b.Add(("sa:to:" + to, "→ " + Trim(to, 22), false, () => SaveTo(save, to, copy)));
            }
            b.Add(("sa:cancel", "Cancel", false, () => saveAct = null));
        }
        else
        {
            b.Add(("sa:play", mp ? "Host it" : "Play", true, () => Pick(Choice.Play, save)));
            if (others.Count > 0)
            {
                b.Add(("sa:move", "Move to profile", false, () => saveAct = "move:" + id));
                b.Add(("sa:copy", "Copy to profile", false, () => saveAct = "copy:" + id));
            }
            b.Add(("sa:kind", save.Multiplayer ? "Copy as single player" : "Copy to host", false, () => CopyKind(save)));
            b.Add(("sa:del", confirm == "sa:del:" + id ? "Sure? Delete" : "Delete", false, () => DeleteSave(save)));
        }
        if (lastBin != null) b.Add(("sa:undo", "Undo delete", false, UndoDelete));
        float by = PlateRows(g, b, ix, ty + 66 * s, iw);
        var text = $"{SaveLine(save, false)}\n{save.Time:f}\n\n"
            + (saveAct == "move:" + id ? "Pick the profile it goes to: it leaves this one (the save itself is not changed)."
                : saveAct == "copy:" + id ? "Pick the profile that gets a copy: this one keeps the original."
                : (mp ? "HOST IT starts the lobby by itself; friends join from their game." : "PLAY loads it straight away.")
                  + (save.Multiplayer ? "\nCOPY AS SINGLE PLAYER makes a copy you play alone." : "\nCOPY TO HOST makes a copy under MULTIPLAYER, so friends can join this world.")
                  + "\nDELETE asks twice; the save is kept 30 days in _Redloader/Profiles/DeletedSaves and UNDO DELETE puts it back.");
        Para(g, text, ix, by + 8 * s, iw, 20 * s, Argb(0.7f, 1, 1, 1), bottom);
    }

    static bool InUse(SaveInfo save)
    {
        if (GameBridge.Preloaded?.Id != save.Id) return false;
        status = "It is loaded behind the menu (preload): play another save first, or switch the preload off in OPTIONS › LAUNCHER.";
        return true;
    }

    static void SaveTo(SaveInfo save, string profile, bool copy)
    {
        saveAct = null;
        try
        {
            if (copy) { Profiles.CopySave(save, profile, save.Multiplayer); Ok($"Copied {Trim(save.Name, 30)} to profile {profile}."); }
            else
            {
                if (InUse(save)) return;
                Profiles.GiveSave(save.Id, profile);
                Ok($"{Trim(save.Name, 30)} moved to profile {profile}.");
            }
        }
        catch (Exception e) { status = "Could not do it: " + e.Message; }
        LoadSaves();
        described = null;
    }

    static void CopyKind(SaveInfo save)
    {
        try
        {
            Profiles.CopySave(save, Profiles.Active.Name, !save.Multiplayer);
            Ok(save.Multiplayer ? $"A single-player copy of {Trim(save.Name, 30)} is under SINGLE PLAYER › LOAD GAME."
                : $"A copy of {Trim(save.Name, 30)} is under MULTIPLAYER › HOST A SAVED GAME.");
        }
        catch (Exception e) { status = "Could not copy it: " + e.Message; }
        LoadSaves();
    }

    static void DeleteSave(SaveInfo save)
    {
        if (confirm != "sa:del:" + save.Id) { confirm = "sa:del:" + save.Id; return; }
        confirm = null;
        if (InUse(save)) return;
        try
        {
            lastBin = Profiles.TrashSave(save);
            lastBinName = save.Name;
            Ok($"{Trim(save.Name, 30)} deleted. UNDO DELETE puts it back.");
        }
        catch (Exception e) { status = "Could not delete it: " + e.Message; }
        LoadSaves();
        described = null;
    }

    static void UndoDelete()
    {
        try
        {
            if (lastBin != null && Profiles.RestoreSave(lastBin)) Ok($"{Trim(lastBinName ?? "The save", 30)} is back.");
            else status = "It could not be put back (a save with its id is there again).";
        }
        catch (Exception e) { status = "Could not put it back: " + e.Message; }
        lastBin = null;
        LoadSaves();
    }

    static void Info(IntPtr g, string title, string text, float y0 = 0)
    {
        float s = S, x = (Left + ContentWidth + Gap) * s, w = PaneWidth(x);
        if (w < 220 * s) return;
        float ty = y0 > 0 ? y0 : 192 * s;
        Txt(g, Trim(title, 40), x, ty, 34 * s, 0xFFFFFFFF, Face.Bold, 0.5f);
        Fill(g, Argb(0.25f, 1, 1, 1), x, ty + 50 * s, w, Math.Max(1, 2 * s));
        Para(g, text, x, ty + 70 * s, w, 20 * s, Argb(0.7f, 1, 1, 1));
    }

    // A white wash behind the row in hand, fading out to the right; a thin rule under each row.
    static void RowBack(IntPtr g, string key, float x, float y, float w, float h, bool on)
    {
        var k = Ease(key, on ? 1 : 0, 16, 9);
        if (k > 0.005f) GlowRight(g, x, y, w * (0.55f + 0.45f * k), h, 0.1f * k, 1.6f);
        Fill(g, Argb(0.07f, 1, 1, 1), x, y + h - 1, w, 1);
    }

    // Rows that scroll smoothly: the wheel moves a whole row, the drawn position eases to it; rows are clipped to the
    // list and so are their hit areas.
    static float clipTop = float.MinValue, clipBottom = float.MaxValue;

    static void ListView<T>(IntPtr g, IReadOnlyList<T> items, float x, float top, float w, float bottom, float rowH, Action<T, float, int> row)
    {
        int rows = Math.Max(1, (int)((bottom - top) / rowH));
        scroll = Math.Clamp(scroll, 0, Math.Max(0, items.Count - rows));
        var pos = Math.Clamp(Ease("scroll", scroll, 16, 16), 0, Math.Max(0, items.Count - rows));
        float listH = rows * rowH;
        Clip(g, x - 40 * S, top, w + 80 * S, listH);
        try
        {
            int first = (int)MathF.Floor(pos);
            for (int i = first; i < items.Count && i <= first + rows; i++)
                row(items[i], top + (i - pos) * rowH, i);
        }
        finally
        {
            Unclip(g);
        }
        ScrollBar(g, x + w + 8 * S, top, listH, pos, rows, items.Count);
    }

    static void Clip(IntPtr g, float x, float y, float w, float h)
    {
        GdipFlush(g, 1);
        GdipSetClipRect(g, x, y, w, h, 0);
        IntersectClipRect(backDC, (int)x, (int)y, (int)MathF.Ceiling(x + w), (int)MathF.Ceiling(y + h));
        clipTop = y;
        clipBottom = y + h;
    }

    static void Unclip(IntPtr g)
    {
        GdipFlush(g, 1);
        GdipResetClip(g);
        SelectClipRgn(backDC, IntPtr.Zero);
        clipTop = float.MinValue;
        clipBottom = float.MaxValue;
    }

    // A bitmap made by Pictures, blended in at its own size.
    static void Blit(IntPtr g, IntPtr hbm, float x, float y, int w, int h, float alpha)
    {
        if (hbm == IntPtr.Zero || alpha <= 0.004f) return;
        GdipFlush(g, 1);
        var old = SelectObject(srcDC, hbm);
        AlphaBlend(backDC, (int)MathF.Round(x), (int)MathF.Round(y), w, h, srcDC, 0, 0, w, h, (int)(Math.Clamp(alpha, 0, 1) * 255) << 16 | 1 << 24);
        SelectObject(srcDC, old);
    }

    // Runs on the window thread (profile changes from the download worker) and waits for it.
    static readonly System.Collections.Concurrent.ConcurrentQueue<Action> uiQueue = new();

    internal static void OnUi(Action a)
    {
        if (hwnd == IntPtr.Zero || Environment.CurrentManagedThreadId == uiThread) { a(); return; }
        using var done = new ManualResetEventSlim(false);
        Exception error = null;
        uiQueue.Enqueue(() =>
        {
            try { a(); }
            catch (Exception e) { error = e; }
            finally { done.Set(); }
        });
        PostMessage(hwnd, WM_APP, IntPtr.Zero, IntPtr.Zero);
        if (!done.Wait(30_000)) throw new TimeoutException("the launcher window did not answer");
        if (error != null) throw error;
    }

    static int uiThread;

    // The old SotF Mods Manager turned mods off as Mods/<id>.dll.disabled: those move to Mods-disabled, which the launcher uses.
    /// <summary>
    /// Moves a mod's folder. A game that is still closing can make the folder again at the old place (a mod writing its
    /// log), so a folder already there is merged into: the moved files win, nothing of the mod is left behind.
    /// </summary>
    static void MoveFolder(string from, string to)
    {
        if (!Directory.Exists(to)) { Directory.Move(from, to); return; }
        foreach (var f in Directory.GetFiles(from)) File.Move(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) MoveFolder(d, Path.Combine(to, Path.GetFileName(d)));
        Directory.Delete(from, false);
    }

    static void MigrateDisabled()
    {
        var mods = Catalog.ModsDir;
        if (!Directory.Exists(mods)) return;
        foreach (var f in Directory.GetFiles(mods, "*.dll.disabled"))
        {
            try
            {
                var id = Path.GetFileName(f)[..^".dll.disabled".Length];
                Directory.CreateDirectory(Disabled);
                var dll = Path.Combine(Disabled, id + ".dll");
                if (File.Exists(dll)) { File.Delete(f); continue; }
                File.Move(f, dll);
                var sub = Path.Combine(mods, id);
                if (Directory.Exists(sub) && !Directory.Exists(Path.Combine(Disabled, id))) Directory.Move(sub, Path.Combine(Disabled, id));
            }
            catch (Exception e) { RLog.Warning("[Launcher] " + e.Message); }
        }
    }

    // The bar beside a list: dragged, or clicked anywhere on its track, it scrolls the list there.
    static void ScrollBar(IntPtr g, float x, float y, float h, float first, int shown, int count)
    {
        if (count <= shown) return;
        float s = S;
        var hit = AddHit("scrollbar", x - 8 * s, y, 20 * s, h, null, nav: false);
        hit.Vertical = true;
        // the thumb follows the pointer by its middle
        hit.Drag = f =>
        {
            scroll = (int)Math.Clamp(MathF.Round(f * count - shown / 2f), 0, count - shown);
            anim["scroll"] = scroll;
        };
        var k = Ease("scrollbar", Hot(hit) ? 1 : 0, 14, 10);
        float bw = (3 + 4 * k) * s, bx = x + 1.5f * s - bw / 2;
        Fill(g, Argb(0.08f + 0.06f * k, 1, 1, 1), bx, y, bw, h);
        Fill(g, Argb(0.5f + 0.4f * k, 1, 1, 1), bx, y + h * first / count, bw, h * shown / count);
    }

    // A choice of off / on is a switch, one of up to three a row of buttons, more is ‹ value ›, a range is a bar.
    static void Control(IntPtr g, GameOptions.Option o, string key, float x, float y, float w, float rowH)
    {
        float s = S, cy = y + rowH / 2;
        float k = anim.GetValueOrDefault(key);
        switch (o.Kind)
        {
            case "picture":
            {
                var custom = CustomArt.Get(o.Help) != null;
                float seg = (w - 6 * s) / 2, h = 36 * s;
                for (int i = 0; i < 2; i++)
                {
                    float sx = x + i * (seg + 6 * s);
                    var kind = o.Help;
                    var hit = AddHit(key + ":" + i, sx, cy - h / 2, seg, h, i == 0 ? () => ResetPicture(kind) : () => ChoosePicture(kind), nav: false);
                    var sel = (i == 1) == custom;
                    var under = Hot(hit);
                    Rounded(g, sel ? 0xFFFFFFFF : Argb(under ? 0.08f : 0.035f, 1, 1, 1), sx, cy - h / 2, seg, h, 3 * s);
                    var label = i == 0 ? "Game's" : "Custom…";
                    float lw = TextWidth(label, 15 * s, Face.Mont, 1);
                    Txt(g, label, sx + (seg - lw) / 2, cy - 10 * s, 15 * s, sel ? Ink : Argb(under ? 1 : 0.7f, 1, 1, 1), Face.Mont, 1);
                }
                break;
            }
            case "toggle":
            case "onoff":
            {
                var on = GameOptions.Display(o) == "ON";
                Txt(g, on ? "On" : "Off", x + w - 90 * s - TextWidth(on ? "On" : "Off", 17 * s, Face.Mont, 1), cy - 11 * s, 17 * s, Argb(on ? 1 : 0.55f, 1, 1, 1), Face.Mont, 1);
                Switch(g, key, x + w - 72 * s, cy, on, k);
                break;
            }
            case "slider":
            {
                float bx = x, bw = w - 80 * s;
                float frac = Math.Clamp((GameOptions.GetFloat(o) - o.Min) / Math.Max(0.0001f, o.Max - o.Min), 0, 1);
                var hit = AddHit(key + ":bar", bx - 6 * s, y, bw + 12 * s, rowH, null, () => GameOptions.Step(o, -1), () => GameOptions.Step(o, 1), nav: false);
                hit.Drag = f =>
                {
                    var v = o.Min + f * (o.Max - o.Min);
                    v = o.Round || o.Max > 2 ? MathF.Round(v) : MathF.Round(v * 20) / 20;
                    GameOptions.SetFloat(o, v);
                    if (o.Key.StartsWith("Graphics.") && o.Key != "Graphics.QualityPreset") GameOptions.SetString(GameOptions.Tabs.SelectMany(t => t.Options).First(x2 => x2.Key == "Graphics.QualityPreset"), "Custom");
                };
                var over = Hot(hit);
                Rounded(g, Argb(0.1f, 1, 1, 1), bx, cy - 2 * s, bw, 4 * s, 2 * s);
                Rounded(g, Red, bx, cy - 2 * s, Math.Max(4 * s, bw * frac), 4 * s, 2 * s);
                float r = (over ? 9 : 7) * s;
                Ellipse(g, 0xFFFFFFFF, bx + bw * frac - r, cy - r, r * 2, r * 2);
                var value = GameOptions.Display(o);
                Txt(g, value, x + w - TextWidth(value, 17 * s, Face.Mont, 1), cy - 11 * s, 17 * s, 0xFFFFFFFF, Face.Mont, 1);
                break;
            }
            default:
            {
                var current = GameOptions.GetString(o);
                if (o.Options.Count is >= 2 and <= 3)
                {
                    int n = o.Options.Count;
                    float seg = (w - 6 * s * (n - 1)) / n, h = 36 * s;
                    for (int i = 0; i < n; i++)
                    {
                        var value = o.Options[i];
                        float sx = x + i * (seg + 6 * s);
                        var hit = AddHit(key + ":" + i, sx, cy - h / 2, seg, h, () => GameOptions.SetChoice(o, value), nav: false);
                        var sel = string.Equals(value, current, StringComparison.OrdinalIgnoreCase);
                        var under = Hot(hit);
                        Rounded(g, sel ? 0xFFFFFFFF : Argb(under ? 0.08f : 0.035f, 1, 1, 1), sx, cy - h / 2, seg, h, 3 * s);
                        var label = GameOptions.Pretty(o, value);
                        float lw = TextWidth(label, 15 * s, Face.Mont, 1);
                        Txt(g, label, sx + (seg - lw) / 2, cy - 10 * s, 15 * s, sel ? Ink : Argb(under ? 1 : 0.7f, 1, 1, 1), Face.Mont, 1);
                    }
                }
                else
                {
                    var value = GameOptions.Display(o);
                    float aw = 36 * s;
                    var l = AddHit(key + ":l", x, y, aw, rowH, () => GameOptions.Step(o, -1), nav: false);
                    var r = AddHit(key + ":r", x + w - aw, y, aw, rowH, () => GameOptions.Step(o, 1), nav: false);
                    Chevron(g, x + aw / 2, cy, -1, Argb(Hot(l) ? 1 : 0.45f + 0.3f * k, 1, 1, 1));
                    Chevron(g, x + w - aw / 2, cy, 1, Argb(Hot(r) ? 1 : 0.45f + 0.3f * k, 1, 1, 1));
                    var shown = Trim(value, 26);
                    float vw = TextWidth(shown, 17 * s, Face.Mont, 1);
                    Txt(g, shown, x + (w - vw) / 2, cy - 11 * s, 17 * s, 0xFFFFFFFF, Face.Mont, 1);
                }
                break;
            }
        }
    }

    static void Switch(IntPtr g, string key, float x, float cy, bool on, float hover)
    {
        float s = S, w = 58 * s, h = 28 * s;
        var k = Ease(key + ":sw", on ? 1 : 0, 16, 16);
        k = k * k * (3 - 2 * k);
        Rounded(g, Lerp(Argb(0.07f + 0.04f * hover, 1, 1, 1), Red, k), x, cy - h / 2, w, h, h / 2);
        float r = 10 * s, kx = x + 4 * s + r + (w - 8 * s - r * 2) * k;
        Ellipse(g, Argb(0.7f + 0.3f * k, 1, 1, 1), kx - r, cy - r, r * 2, r * 2);
    }

    static void Triangle(IntPtr g, uint argb, float x1, float y1, float x2, float y2, float x3, float y3)
    {
        GdipCreatePath(0, out var path);
        GdipAddPathLine(path, x1, y1, x2, y2);
        GdipAddPathLine(path, x2, y2, x3, y3);
        GdipClosePathFigure(path);
        GdipCreateSolidFill(argb, out var b);
        GdipFillPath(g, b, path);
        GdipDeleteBrush(b);
        GdipDeletePath(path);
    }

    static void Chevron(IntPtr g, float cx, float cy, int dir, uint argb)
    {
        float s = S;
        for (int i = 0; i < 6; i++)
        {
            float dx = (i - 3) * dir * 1.2f * s;
            Fill(g, argb, cx + dx - s, cy - (6 - i) * s - s, 2 * s, 2 * s);
            Fill(g, argb, cx + dx - s, cy + (6 - i) * s - s, 2 * s, 2 * s);
        }
    }

    // Tabs and buttons: small rounded plates, white when chosen.
    /// <summary>Plates in rows that wrap inside the pane; returns the y under the last row.</summary>
    static float PlateRows(IntPtr g, IEnumerable<(string key, string label, bool lit, Action run)> list, float x, float y, float w)
    {
        float s = S, bx = x;
        bool any = false;
        foreach (var b in list)
        {
            float bw = PlateWidth(b.label, 15);
            if (bx > x && bx + bw > x + w) { bx = x; y += 48 * s; }
            bx += Plate(g, b.key, b.label, bx, y, 15, b.lit, b.run) + 8 * s;
            any = true;
        }
        return any ? y + 48 * s : y;
    }

    static float PlateWidth(string label, float size) => TextWidth(label.ToUpperInvariant(), size * S, Face.Bold, 1) + 36 * S;

    static float Plate(IntPtr g, string key, string label, float x, float y, float size, bool on, Action run)
    {
        float s = S, w = PlateWidth(label, size), h = 40 * s;
        var hit = AddHit(key, x, y, w, h, run, nav: false);
        var k = Ease(key, Hot(hit) ? 1 : 0, 12, 8);
        Rounded(g, on ? 0xFFFFFFFF : Argb(0.03f + 0.06f * k, 1, 1, 1), x, y, w, h, 3 * s);
        var text = label.ToUpperInvariant();
        float tw = TextWidth(text, size * s, Face.Bold, 1);
        Txt(g, text, x + (w - tw) / 2, y + (h - size * s * 1.25f) / 2, size * s, on ? Ink : Argb(0.72f + 0.28f * k, 1, 1, 1), Face.Bold, 1);
        return w;
    }

    // ---- hits and easing

    static Hit AddHit(string key, float x, float y, float w, float h, Action run, Action left = null, Action right = null, bool nav = true)
    {
        if (y < clipTop) { h -= clipTop - y; y = clipTop; }
        if (y + h > clipBottom) h = clipBottom - y;
        if (h < 0) h = 0;
        if (switching) run = left = right = null; // the profile is being swapped: nothing else may start meanwhile
        var hit = new Hit { Key = key, X = x, Y = y, W = w, H = h, Run = run, Left = left, Right = right, Nav = nav };
        hits.Add(hit);
        return hit;
    }

    static bool Hot(Hit hit)
    {
        if (dropOpen && !(hit.Key.StartsWith("dd:") || hit.Key == "chip")) return false;
        if (keyboard) return hit.Key == focus;
        return dragging ? dragHit?.Key == hit.Key : hit.Contains(mx, my);
    }

    static float Ease(string key, float target, float up, float down)
    {
        var v = anim.GetValueOrDefault(key);
        if (Math.Abs(v - target) < 0.002f) { anim[key] = target; return target; }
        v += (target - v) * (1 - MathF.Exp(-dt * (target > v ? up : down)));
        anim[key] = v;
        animating = true;
        return v;
    }

    // ---------------------------------------------------------------- drawing helpers

    static uint Argb(float a, float r, float g, float b) =>
        ((uint)(Math.Clamp(a, 0, 1) * 255) << 24) | ((uint)(Math.Clamp(r, 0, 1) * 255) << 16) | ((uint)(Math.Clamp(g, 0, 1) * 255) << 8) | (uint)(Math.Clamp(b, 0, 1) * 255);

    static uint Lerp(uint a, uint b, float t)
    {
        uint C(int shift) => (uint)Math.Round(((a >> shift) & 0xFF) + ((((b >> shift) & 0xFF) - (float)((a >> shift) & 0xFF)) * t)) << shift;
        return C(24) | C(16) | C(8) | C(0);
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";

    static void Fill(IntPtr g, uint argb, float x, float y, float w, float h)
    {
        GdipCreateSolidFill(argb, out var b);
        GdipFillRectangle(g, b, x, y, w, h);
        GdipDeleteBrush(b);
    }

    static void Ellipse(IntPtr g, uint argb, float x, float y, float w, float h)
    {
        GdipCreateSolidFill(argb, out var b);
        GdipFillEllipse(g, b, x, y, w, h);
        GdipDeleteBrush(b);
    }

    static void Rounded(IntPtr g, uint argb, float x, float y, float w, float h, float r)
    {
        r = Math.Min(r, Math.Min(w, h) / 2);
        if (r < 0.5f) { Fill(g, argb, x, y, w, h); return; }
        GdipCreatePath(0, out var path);
        float d = r * 2;
        GdipAddPathArc(path, x, y, d, d, 180, 90);
        GdipAddPathArc(path, x + w - d, y, d, d, 270, 90);
        GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0, 90);
        GdipAddPathArc(path, x, y + h - d, d, d, 90, 90);
        GdipClosePathFigure(path);
        GdipCreateSolidFill(argb, out var b);
        GdipFillPath(g, b, path);
        GdipDeleteBrush(b);
        GdipDeletePath(path);
    }

    // White fading out to the right with alpha a·k^p (k going from 1 at the left to 0 at the right).
    static void GlowRight(IntPtr g, float x, float y, float w, float h, float a, float p = 2)
    {
        if (w < 1 || a <= 0.002f) return;
        var r = new RectF { X = x - 1, Y = y, W = w + 2, H = h };
        GdipCreateLineBrushFromRect(ref r, Argb(a, 1, 1, 1), 0x00FFFFFF, 0, 3, out var b);
        var pos = new[] { 0f, 0.2f, 0.4f, 0.6f, 0.8f, 1f };
        var fac = pos.Select(t => 1 - MathF.Pow(1 - t, p)).ToArray();
        GdipSetLineBlend(b, fac, pos, pos.Length);
        GdipFillRectangle(g, b, x, y, w, h);
        GdipDeleteBrush(b);
    }

    // A colour at the left fading to nothing at the right as 1 - smoothstep.
    static void Shade(IntPtr g, float x, float y, float w, float h, uint argb, bool smooth)
    {
        var r = new RectF { X = x - 1, Y = y, W = w + 2, H = h };
        GdipCreateLineBrushFromRect(ref r, argb, argb & 0x00FFFFFF, 0, 3, out var b);
        if (smooth)
        {
            var pos = new[] { 0f, 0.125f, 0.25f, 0.375f, 0.5f, 0.625f, 0.75f, 0.875f, 1f };
            var fac = pos.Select(t => t * t * (3 - 2 * t)).ToArray();
            GdipSetLineBlend(b, fac, pos, pos.Length);
        }
        GdipFillRectangle(g, b, x, y, w, h);
        GdipDeleteBrush(b);
    }

    static void GradientV(IntPtr g, float x, float y, float w, float h, uint from, uint to)
    {
        var r = new RectF { X = x, Y = y - 1, W = w, H = h + 2 };
        GdipCreateLineBrushFromRect(ref r, from, to, 1, 3, out var b);
        GdipFillRectangle(g, b, x, y, w, h);
        GdipDeleteBrush(b);
    }

    // ---- text: Roboto (embedded, Apache 2.0), as the game's Modern UI title draws it; letter spacing as in
    // TextMeshPro (hundredths of an em), drawn a character at a time.

    enum Face { Mont, Bold, Roboto, Italic, BoldItalic }

    static IntPtr fonts, montFamily, robotoFamily, format;
    static readonly Dictionary<(Face, int), IntPtr> Fonts = new();
    static readonly Dictionary<(IntPtr, char), float> Advance = new();
    static IntPtr measureG;

    static IntPtr Font(Face face, float size)
    {
        if (format == IntPtr.Zero)
        {
            GdipStringFormatGetGenericTypographic(out var generic);
            GdipCloneStringFormat(generic, out format);
            GdipSetStringFormatFlags(format, 0x4000 | 0x1000 | 0x800); // no clip, no wrap, measure trailing spaces
            GdipNewPrivateFontCollection(out fonts);
            // the game's Modern UI title falls back to Roboto (the game has no Montserrat): the launcher draws in it too
            using var stream = typeof(LauncherWindow).Assembly.GetManifestResourceStream("RedLoader.Launcher.Roboto-Regular.ttf");
            if (stream != null)
            {
                var bytes = new byte[stream.Length];
                using (var ms = new MemoryStream(bytes)) stream.CopyTo(ms);
                var mem = Marshal.AllocCoTaskMem(bytes.Length); // kept for the life of the process, GDI+ reads from it
                Marshal.Copy(bytes, 0, mem, bytes.Length);
                GdipPrivateAddMemoryFont(fonts, mem, bytes.Length);
                GdipCreateFontFamilyFromName("Roboto", fonts, out robotoFamily);
            }
            if (robotoFamily == IntPtr.Zero && GdipCreateFontFamilyFromName("Roboto", IntPtr.Zero, out robotoFamily) != 0)
                GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out robotoFamily);
            montFamily = robotoFamily;
        }
        var px = (int)Math.Round(size * 4);
        if (!Fonts.TryGetValue((face, px), out var font))
        {
            GdipCreateFont(face == Face.Roboto ? robotoFamily : montFamily, px / 4f, face switch { Face.Bold => 1, Face.Italic => 2, Face.BoldItalic => 3, _ => 0 }, 2, out font);
            Fonts[(face, px)] = font;
        }
        return font;
    }

    static float CharWidth(IntPtr font, char c)
    {
        if (Advance.TryGetValue((font, c), out var w)) return w;
        if (measureG == IntPtr.Zero)
        {
            var dc = GetDC(IntPtr.Zero);
            GdipCreateFromHDC(dc, out measureG);
            GdipSetTextRenderingHint(measureG, 4);
        }
        var layout = new RectF { W = 10000, H = 1000 };
        GdipMeasureString(measureG, c.ToString(), 1, font, ref layout, format, out var box, out _, out _);
        Advance[(font, c)] = w = box.W;
        return w;
    }

    static float TextWidth(string text, float size, Face face, float spacing)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var font = Font(face, size);
        float extra = size * spacing / 100f, w = 0;
        foreach (var c in text) w += CharWidth(font, c) + extra;
        return w - extra;
    }

    // Each piece of text is drawn once (white or its colour, antialiased, onto a transparent bitmap) and then only
    // blended in with its alpha: drawing glyphs with GDI+ every frame is what made the menu crawl.
    class TextBmp { public IntPtr Hbm; public int W, H, Pad; public float Width; }
    static readonly Dictionary<string, TextBmp> TextCache = new();

    static float Txt(IntPtr g, string text, float x, float y, float size, uint argb, Face face = Face.Mont, float spacing = 0)
    {
        if (string.IsNullOrEmpty(text) || (argb >> 24) == 0) return 0;
        var key = $"{(int)face}|{size:F2}|{spacing:F2}|{argb & 0xFFFFFF:X6}|{text}";
        if (!TextCache.TryGetValue(key, out var t))
        {
            if (TextCache.Count > 4000)
            {
                foreach (var v in TextCache.Values) if (v.Hbm != IntPtr.Zero) DeleteObject(v.Hbm);
                TextCache.Clear();
            }
            TextCache[key] = t = RenderText(text, size, argb | 0xFF000000, face, spacing);
        }
        if (t.Hbm != IntPtr.Zero)
        {
            GdipFlush(g, 1);
            var old = SelectObject(srcDC, t.Hbm);
            int blend = (int)(argb >> 24) << 16 | 1 << 24; // AC_SRC_OVER, constant alpha, AC_SRC_ALPHA
            AlphaBlend(backDC, (int)MathF.Round(x) - t.Pad, (int)MathF.Round(y) - t.Pad, t.W, t.H, srcDC, 0, 0, t.W, t.H, blend);
            SelectObject(srcDC, old);
        }
        return t.Width;
    }

    static TextBmp RenderText(string text, float size, uint argb, Face face, float spacing)
    {
        int pad = (int)MathF.Ceiling(size * 0.3f) + 2;
        float tw = TextWidth(text, size, face, spacing);
        int w = (int)MathF.Ceiling(tw + size * 0.5f) + pad * 2, h = (int)MathF.Ceiling(size * 1.5f) + pad * 2;
        var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
        var hbm = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        var t = new TextBmp { Hbm = hbm, W = w, H = h, Pad = pad, Width = tw };
        if (hbm == IntPtr.Zero) return t;
        GdipCreateBitmapFromScan0(w, h, w * 4, 0xE200B, bits, out var bmp); // premultiplied, as AlphaBlend wants
        GdipGetImageGraphicsContext(bmp, out var tg);
        GdipSetTextRenderingHint(tg, 4);
        GdipCreateSolidFill(argb, out var b);
        var font = Font(face, size);
        if (spacing <= 0.01f)
        {
            var r = new RectF { X = pad, Y = pad, W = w, H = h };
            GdipDrawString(tg, text, text.Length, font, ref r, format, b);
        }
        else
        {
            float cx = pad, extra = size * spacing / 100f;
            foreach (var c in text)
            {
                if (c != ' ')
                {
                    var r = new RectF { X = cx, Y = pad, W = size * 3, H = size * 2 };
                    GdipDrawString(tg, c.ToString(), 1, font, ref r, format, b);
                }
                cx += CharWidth(font, c) + extra;
            }
        }
        GdipDeleteBrush(b);
        GdipDeleteGraphics(tg);
        GdipDisposeImage(bmp);
        return t;
    }

    // Word-wrapped paragraph.
    static float Para(IntPtr g, string text, float x, float y, float w, float size, uint argb, float maxY = float.MaxValue)
    {
        float lineH = size * 1.55f;
        foreach (var para in text.Split('\n'))
        {
            if (para.Length == 0) { y += lineH * 0.6f; continue; }
            var line = "";
            foreach (var word in para.Split(' '))
            {
                var next = line.Length == 0 ? word : line + " " + word;
                if (TextWidth(next, size, Face.Roboto, 0) > w && line.Length > 0)
                {
                    if (y + lineH * 2 > maxY) { Txt(g, FitText(line + " " + word, size, Face.Roboto, 0, w - size) + (line.EndsWith("…") ? "" : ""), x, y, size, argb, Face.Roboto); return y + lineH; }
                    Txt(g, line, x, y, size, argb, Face.Roboto);
                    y += lineH;
                    line = word;
                }
                else line = next;
            }
            if (line.Length > 0)
            {
                if (y + lineH > maxY) return y;
                Txt(g, line, x, y, size, argb, Face.Roboto);
                y += lineH;
            }
            if (y + lineH > maxY) return y;
        }
        return y;
    }

    // ---------------------------------------------------------------- interop

    const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000, WS_CAPTION = 0x00C00000, WS_SYSMENU = 0x00080000, WS_MINIMIZEBOX = 0x00020000;
    const uint WM_DESTROY = 0x0002, WM_SIZE = 0x0005, WM_PAINT = 0x000F, WM_CLOSE = 0x0010, WM_ERASEBKGND = 0x0014, WM_KEYDOWN = 0x0100, WM_CHAR = 0x0102,
        WM_TIMER = 0x0113, WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_MOUSEWHEEL = 0x020A;
    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, WM_APP = 0x8000;
    static readonly IntPtr HWND_TOPMOST = new(-1), IDC_ARROW = new(32512);

    delegate IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public int x, y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase, l, t, r, b, fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int l, t, r, b; }

    delegate bool EnumWindowsProc(IntPtr h, IntPtr l);

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RectF { public float X, Y, W, H; }

    [StructLayout(LayoutKind.Sequential)]
    struct GdiplusStartupInput
    {
        public uint GdiplusVersion;
        public IntPtr DebugEventCallback;
        public int SuppressBackgroundThread, SuppressExternalCodecs;
    }

    [DllImport("user32", CharSet = CharSet.Unicode)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32")] static extern void PostQuitMessage(int code);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32")] static extern bool InvalidateRect(IntPtr h, IntPtr r, bool erase);
    [DllImport("user32")] static extern IntPtr BeginPaint(IntPtr h, out PAINTSTRUCT ps);
    [DllImport("user32")] static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);
    [DllImport("user32")] static extern int GetSystemMetrics(int i);
    [DllImport("user32")] static extern IntPtr LoadCursor(IntPtr inst, IntPtr id);
    [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32")] static extern bool UpdateWindow(IntPtr h);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32")] static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr fn);
    [DllImport("user32")] static extern bool KillTimer(IntPtr h, IntPtr id);
    [DllImport("user32")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    const int GWL_EXSTYLE = -20, GWL_STYLE = -16;
    const uint SWP_NOACTIVATE = 0x10, SWP_NOZORDER = 0x4;
    const int GWLP_HWNDPARENT = -8;
    static readonly IntPtr HWND_NOTOPMOST = new(-2);
    [DllImport("user32")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    const uint WS_EX_LAYERED = 0x80000, LWA_ALPHA = 0x2;
    [DllImport("user32")] static extern IntPtr SetCapture(IntPtr h);
    [DllImport("user32")] static extern bool ReleaseCapture();
    [DllImport("user32")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32")] static extern bool AdjustWindowRectEx(ref RECT r, uint style, bool menu, uint ex);
    [DllImport("user32")] static extern bool EnumWindows(EnumWindowsProc fn, IntPtr l);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int max);
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern IntPtr ExtractIcon(IntPtr inst, string file, int index);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32")] static extern int IntersectClipRect(IntPtr dc, int l, int t, int r, int b);
    [DllImport("gdi32")] static extern int SelectClipRgn(IntPtr dc, IntPtr rgn);
    [DllImport("gdiplus")] static extern int GdipSetClipRect(IntPtr g, float x, float y, float w, float h, int mode);
    [DllImport("gdiplus")] static extern int GdipResetClip(IntPtr g);
    [DllImport("msimg32")] static extern bool AlphaBlend(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int blend);
    [DllImport("gdiplus")] static extern int GdipFlush(IntPtr g, int intention);
    [DllImport("gdiplus")] static extern int GdipCreateBitmapFromHBITMAP(IntPtr hbm, IntPtr pal, out IntPtr bmp);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] static extern int GdipSaveImageToFile(IntPtr img, string file, ref Guid encoder, IntPtr pars);
    [DllImport("gdiplus")] static extern int GdipCreateHBITMAPFromBitmap(IntPtr bmp, out IntPtr hbm, uint background);
    [DllImport("gdiplus")] static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] static extern int GdipLoadImageFromFile(string file, out IntPtr img);
    [DllImport("gdiplus")] static extern int GdipDisposeImage(IntPtr img);
    [DllImport("gdiplus")] static extern int GdipGetImageWidth(IntPtr img, out uint w);
    [DllImport("gdiplus")] static extern int GdipGetImageHeight(IntPtr img, out uint h);
    [DllImport("gdiplus")] static extern int GdipCreateFromHDC(IntPtr dc, out IntPtr g);
    [DllImport("gdiplus")] static extern int GdipDeleteGraphics(IntPtr g);
    [DllImport("gdiplus")] static extern int GdipSetSmoothingMode(IntPtr g, int mode);
    [DllImport("gdiplus")] static extern int GdipSetInterpolationMode(IntPtr g, int mode);
    [DllImport("gdiplus")] static extern int GdipSetCompositingMode(IntPtr g, int mode);
    [DllImport("gdiplus")] static extern int GdipSetTextRenderingHint(IntPtr g, int hint);
    [DllImport("gdiplus")] static extern int GdipDrawImageRect(IntPtr g, IntPtr img, float x, float y, float w, float h);
    [DllImport("gdiplus")] static extern int GdipDrawImageRectI(IntPtr g, IntPtr img, int x, int y, int w, int h);
    [DllImport("gdiplus")] static extern int GdipCreateBitmapFromScan0(int w, int h, int stride, int format, IntPtr scan0, out IntPtr bmp);
    [DllImport("gdiplus")] static extern int GdipGetImageGraphicsContext(IntPtr img, out IntPtr g);
    [DllImport("gdiplus")] static extern int GdipCreateSolidFill(uint argb, out IntPtr brush);
    [DllImport("gdiplus")] static extern int GdipCreateLineBrushFromRect(ref RectF r, uint c1, uint c2, int mode, int wrap, out IntPtr brush);
    [DllImport("gdiplus")] static extern int GdipSetLineBlend(IntPtr brush, float[] blend, float[] positions, int count);
    [DllImport("gdiplus")] static extern int GdipDeleteBrush(IntPtr brush);
    [DllImport("gdiplus")] static extern int GdipFillRectangle(IntPtr g, IntPtr brush, float x, float y, float w, float h);
    [DllImport("gdiplus")] static extern int GdipFillEllipse(IntPtr g, IntPtr brush, float x, float y, float w, float h);
    [DllImport("gdiplus")] static extern int GdipCreatePath(int fillMode, out IntPtr path);
    [DllImport("gdiplus")] static extern int GdipDeletePath(IntPtr path);
    [DllImport("gdiplus")] static extern int GdipAddPathArc(IntPtr path, float x, float y, float w, float h, float start, float sweep);
    [DllImport("gdiplus")] static extern int GdipAddPathEllipse(IntPtr path, float x, float y, float w, float h);
    [DllImport("gdiplus")] static extern int GdipAddPathLine(IntPtr path, float x1, float y1, float x2, float y2);
    [DllImport("gdiplus")] static extern int GdipCreatePen1(uint argb, float width, int unit, out IntPtr pen);
    [DllImport("gdiplus")] static extern int GdipDeletePen(IntPtr pen);
    [DllImport("gdiplus")] static extern int GdipDrawPath(IntPtr g, IntPtr pen, IntPtr path);
    [DllImport("gdiplus")] static extern int GdipClosePathFigure(IntPtr path);
    [DllImport("gdiplus")] static extern int GdipFillPath(IntPtr g, IntPtr brush, IntPtr path);
    [DllImport("gdiplus")] static extern int GdipCreatePathGradientFromPath(IntPtr path, out IntPtr brush);
    [DllImport("gdiplus")] static extern int GdipSetPathGradientCenterColor(IntPtr brush, uint argb);
    [DllImport("gdiplus")] static extern int GdipSetPathGradientSurroundColorsWithCount(IntPtr brush, uint[] argb, ref int count);
    [DllImport("gdiplus")] static extern int GdipSetPathGradientSigmaBlend(IntPtr brush, float focus, float scale);
    [DllImport("gdiplus")] static extern int GdipNewPrivateFontCollection(out IntPtr collection);
    [DllImport("gdiplus")] static extern int GdipPrivateAddMemoryFont(IntPtr collection, IntPtr memory, int length);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] static extern int GdipCreateFontFamilyFromName(string name, IntPtr collection, out IntPtr family);
    [DllImport("gdiplus")] static extern int GdipCreateFont(IntPtr family, float size, int style, int unit, out IntPtr font);
    [DllImport("gdiplus")] static extern int GdipStringFormatGetGenericTypographic(out IntPtr format);
    [DllImport("gdiplus")] static extern int GdipCloneStringFormat(IntPtr format, out IntPtr clone);
    [DllImport("gdiplus")] static extern int GdipSetStringFormatFlags(IntPtr format, int flags);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] static extern int GdipMeasureString(IntPtr g, string s, int len, IntPtr font, ref RectF layout, IntPtr format, out RectF box, out int chars, out int lines);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] static extern int GdipDrawString(IntPtr g, string s, int len, IntPtr font, ref RectF r, IntPtr format, IntPtr brush);
}
