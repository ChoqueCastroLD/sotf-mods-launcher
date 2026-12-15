using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// SotF Mods Launcher: a title menu shown by the loader before the game starts (Doorstop runs us
/// before Unity has a window). PLAY loads mods as RedLoader always did and the same window becomes
/// the loading screen; PLAY VANILLA makes the loader step aside so the game runs untouched.
/// Plain Win32 + GDI+ because the loader's CoreCLR has no WinForms/WPF.
/// </summary>
public static class LauncherWindow
{
    public enum Choice { Play, Vanilla, Quit }

    enum Screen { Title, Mods, Loading }

    class Mod
    {
        public string Id, Name, Version;
        public bool On;
    }

    class Item
    {
        public string Text, Right, RightDim;
        public bool RightOn;
        public float X, Y, W, H;
        public Action Run;
    }

    public static bool Active { get; private set; }

    static readonly ManualResetEventSlim Chosen = new(false);
    static Choice choice = Choice.Quit;
    static Screen screen = Screen.Title;
    static IntPtr hwnd, gdipToken, hero, logo;
    static WndProc proc;
    static int width, height, hover = -1, scroll;
    static float progress;
    static string status = "";
    static List<Mod> mods = new();
    static readonly List<Item> items = new();

    /// <summary>Skip for dedicated servers, -batchmode, --no-launcher, REDLOADER_NO_LAUNCHER or show_launcher = false.</summary>
    public static bool ShouldShow()
    {
        if (LoaderEnvironment.IsDedicatedServer || !OperatingSystem.IsWindows()) return false;
        if (!CorePreferences.ShowLauncher.Value) return false;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REDLOADER_NO_LAUNCHER"))) return false;
        var args = Environment.GetCommandLineArgs();
        return !args.Any(a => a.Equals("-batchmode", StringComparison.OrdinalIgnoreCase)
                              || a.Equals("--no-launcher", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Shows the menu and blocks the game's startup until the player picks something.</summary>
    public static Choice Show()
    {
        Active = true;
        var thread = new Thread(WindowThread) { IsBackground = true, Name = "SotF Mods Launcher" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Chosen.Wait();
        if (choice != Choice.Play) Close();
        return choice;
    }

    public static void SetProgress(float value)
    {
        progress = Math.Clamp(value, 0, 1);
        Redraw();
    }

    public static void SetStatus(string text)
    {
        status = text ?? "";
        Redraw();
    }

    /// <summary>Called once the game is up (OnApplicationLateStart).</summary>
    public static void Close()
    {
        if (hwnd != IntPtr.Zero) PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        Active = false;
    }

    static void Redraw()
    {
        if (hwnd != IntPtr.Zero) InvalidateRect(hwnd, IntPtr.Zero, false);
    }

    static void Pick(Choice c)
    {
        choice = c;
        if (c == Choice.Play)
        {
            screen = Screen.Loading;
            hover = -1;
            // keep the loading screen above the game window while Unity starts behind it
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            SetTimer(hwnd, (IntPtr)1, 400, IntPtr.Zero);
            SetTimer(hwnd, (IntPtr)2, 180_000, IntPtr.Zero); // never get stuck on top
            Redraw();
        }
        Chosen.Set();
    }

    // ---------- window thread ----------

    static void WindowThread()
    {
        try
        {
            SetThreadDpiAwarenessContext((IntPtr)(-4)); // per monitor v2, this thread only
            var input = new GdiplusStartupInput { GdiplusVersion = 1 };
            GdiplusStartup(out gdipToken, ref input, IntPtr.Zero);
            LoadArt();

            proc = WindowProc;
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

            width = GetSystemMetrics(0);
            height = GetSystemMetrics(1);
            hwnd = CreateWindowEx(0, "SotfModsLauncher", "Sons Of The Forest", WS_POPUP | WS_VISIBLE,
                0, 0, width, height, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            SetForegroundWindow(hwnd);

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
            if (hero != IntPtr.Zero) GdipDisposeImage(hero);
            if (logo != IntPtr.Zero) GdipDisposeImage(logo);
            hwnd = IntPtr.Zero;
            Active = false;
            if (!Chosen.IsSet) { choice = Choice.Play; Chosen.Set(); } // window died: just start the game
        }
    }

    static void LoadArt()
    {
        // Art comes from the player's own Steam library cache, nothing of the game is redistributed.
        var steam = (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string)?.Replace('/', '\\');
        var cache = steam == null ? "" : Path.Combine(steam, "appcache", "librarycache", "1326470");
        hero = LoadImage(Path.Combine(cache, "library_hero.jpg"));
        if (hero == IntPtr.Zero) hero = LoadImage(Path.Combine(LoaderEnvironment.LoaderDirectory, "bg.png"));
        logo = LoadImage(Path.Combine(cache, "logo.png"));
    }

    static IntPtr LoadImage(string path)
    {
        if (!File.Exists(path)) return IntPtr.Zero;
        return GdipLoadImageFromFile(path, out var img) == 0 ? img : IntPtr.Zero;
    }

    static IntPtr WindowProc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        switch (msg)
        {
            case WM_ERASEBKGND:
                return (IntPtr)1;
            case WM_PAINT:
                Paint(h);
                return IntPtr.Zero;
            case WM_MOUSEMOVE:
            {
                int x = (short)(l.ToInt64() & 0xFFFF), y = (short)((l.ToInt64() >> 16) & 0xFFFF);
                int hit = items.FindIndex(i => x >= i.X && x <= i.X + i.W && y >= i.Y && y <= i.Y + i.H);
                if (hit != hover) { hover = hit; Redraw(); }
                return IntPtr.Zero;
            }
            case WM_LBUTTONUP:
                if (screen != Screen.Loading && hover >= 0 && hover < items.Count) items[hover].Run();
                return IntPtr.Zero;
            case WM_MOUSEWHEEL:
                if (screen == Screen.Mods) { scroll -= Math.Sign((short)((w.ToInt64() >> 16) & 0xFFFF)); Redraw(); }
                return IntPtr.Zero;
            case WM_KEYDOWN:
                Key((int)w);
                return IntPtr.Zero;
            case WM_TIMER:
                if (w == (IntPtr)2) { Close(); return IntPtr.Zero; }
                Redraw();
                return IntPtr.Zero;
            case WM_CLOSE:
                if (!Chosen.IsSet) { Pick(Choice.Quit); }
                DestroyWindow(h);
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(h, msg, w, l);
    }

    static void Key(int vk)
    {
        if (screen == Screen.Loading) return;
        if (vk == 0x26) hover = hover <= 0 ? items.Count - 1 : hover - 1;           // up
        else if (vk == 0x28) hover = hover < 0 || hover >= items.Count - 1 ? 0 : hover + 1; // down
        else if (vk == 0x0D && hover >= 0 && hover < items.Count) { items[hover].Run(); return; }
        else if (vk == 0x1B && screen == Screen.Mods) { screen = Screen.Title; hover = -1; }
        Redraw();
    }

    // ---------- menu ----------

    static void BuildItems()
    {
        items.Clear();
        float x = Math.Max(60, width * 0.07f), y = height * 0.47f, rowH = Math.Max(40, height * 0.052f);
        void Add(string text, Action run, string right = null, bool on = false, string dim = null)
        {
            items.Add(new Item { Text = text, X = x - 20, Y = y, W = Math.Max(420, width * 0.3f), H = rowH - 6, Run = run, Right = right, RightOn = on, RightDim = dim });
            y += rowH;
        }

        if (screen == Screen.Title)
        {
            Add("PLAY", () => Pick(Choice.Play));
            Add("PLAY VANILLA", () => Pick(Choice.Vanilla));
            Add("MODS", () => { mods = ReadMods(); scroll = 0; hover = -1; screen = Screen.Mods; Redraw(); });
            Add("QUIT", () => Pick(Choice.Quit));
        }
        else if (screen == Screen.Mods)
        {
            y = height * 0.24f;
            int rows = Math.Max(1, (int)(height * 0.58f / rowH));
            scroll = Math.Clamp(scroll, 0, Math.Max(0, mods.Count - rows));
            foreach (var m in mods.Skip(scroll).Take(rows))
            {
                var mod = m;
                Add(mod.Name.ToUpperInvariant(), () => { Toggle(mod); Redraw(); }, mod.On ? "ON" : "OFF", mod.On, mod.Version);
            }
            y = height * 0.86f;
            Add("BACK", () => { screen = Screen.Title; hover = -1; Redraw(); });
        }
    }

    // Same layout RedLoader uses: Mods/<Id>.dll (+ .pdb) and an optional Mods/<Id>/ folder with manifest.json.
    // Disabled mods live in Mods-disabled next to it, untouched by the loader.
    static string Disabled => Path.Combine(LoaderEnvironment.GameRootDirectory, "Mods-disabled");

    static List<Mod> ReadMods()
    {
        var list = new List<Mod>();
        foreach (var (root, on) in new[] { (LoaderEnvironment.ModsDirectory, true), (Disabled, false) })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dll in Directory.GetFiles(root, "*.dll"))
            {
                var mod = new Mod { Id = Path.GetFileNameWithoutExtension(dll), On = on, Version = "" };
                mod.Name = mod.Id;
                var manifest = Path.Combine(root, mod.Id, "manifest.json");
                try
                {
                    if (File.Exists(manifest))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                        if (doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) mod.Name = n.GetString();
                        if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String) mod.Version = v.GetString();
                    }
                }
                catch { /* bad manifest: show the dll name */ }
                list.Add(mod);
            }
        }
        return list.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static void Toggle(Mod mod)
    {
        var from = mod.On ? LoaderEnvironment.ModsDirectory : Disabled;
        var to = mod.On ? Disabled : LoaderEnvironment.ModsDirectory;
        try
        {
            Directory.CreateDirectory(to);
            foreach (var ext in new[] { ".dll", ".pdb" })
            {
                var src = Path.Combine(from, mod.Id + ext);
                if (File.Exists(src)) File.Move(src, Path.Combine(to, mod.Id + ext), true);
            }
            var sub = Path.Combine(from, mod.Id);
            if (Directory.Exists(sub) && !Directory.Exists(Path.Combine(to, mod.Id))) Directory.Move(sub, Path.Combine(to, mod.Id));
            mod.On = !mod.On;
            status = "";
        }
        catch (Exception e)
        {
            status = "Could not move " + mod.Id + ": " + e.Message;
        }
    }

    // ---------- drawing ----------

    static void Paint(IntPtr h)
    {
        var dc = BeginPaint(h, out var ps);
        var mem = CreateCompatibleDC(dc);
        var bmp = CreateCompatibleBitmap(dc, width, height);
        var old = SelectObject(mem, bmp);
        try
        {
            GdipCreateFromHDC(mem, out var g);
            GdipSetSmoothingMode(g, 4);
            GdipSetInterpolationMode(g, 7);
            GdipSetTextRenderingHint(g, 4);
            Draw(g);
            GdipDeleteGraphics(g);
            BitBlt(dc, 0, 0, width, height, mem, 0, 0, 0x00CC0020);
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(bmp);
            DeleteDC(mem);
            EndPaint(h, ref ps);
        }
    }

    static void Draw(IntPtr g)
    {
        Fill(g, 0xFF000000, 0, 0, width, height);
        if (hero != IntPtr.Zero)
        {
            GdipGetImageWidth(hero, out var iw);
            GdipGetImageHeight(hero, out var ih);
            float s = Math.Max((float)width / iw, (float)height / ih);
            float w = iw * s, hh = ih * s;
            GdipDrawImageRect(g, hero, width - w, (height - hh) / 2, w, hh);
        }
        Gradient(g, 0, 0, width, height, 0xEB000000, 0x28000000, 0);
        Gradient(g, 0, height / 2f, width, height / 2f, 0x00000000, 0xC8000000, 1);

        float left = Math.Max(60, width * 0.07f);
        float big = Math.Max(22, height * 0.026f), small = Math.Max(13, height * 0.0145f);

        if (screen == Screen.Mods)
        {
            Text(g, "MODS", left - 20, height * 0.1f, big * 1.6f, 0xFFFFFFFF, true);
            Text(g, $"{mods.Count(m => m.On)} of {mods.Count} enabled  ·  click to turn on or off  ·  applies when you press PLAY",
                left - 18, height * 0.1f + big * 2.1f, small, 0xFF9A9A9A);
        }
        else if (logo != IntPtr.Zero)
        {
            GdipGetImageWidth(logo, out var lw0);
            GdipGetImageHeight(logo, out var lh0);
            float lw = Math.Min(width * 0.34f, lw0 * 1.4f), lh = lh0 * lw / lw0;
            GdipDrawImageRect(g, logo, left - 20, height * 0.12f, lw, lh);
        }
        else
        {
            Text(g, "SONS OF THE FOREST", left - 20, height * 0.18f, big * 2, 0xFFFFFFFF, true);
        }

        if (screen == Screen.Loading)
        {
            var dots = new string('.', (int)(Environment.TickCount64 / 400 % 4));
            Text(g, "LOADING" + dots, width - big * 9, height - big * 3.4f, big, 0xFFFFFFFF);
            Fill(g, 0x40FFFFFF, width - big * 9, height - big * 1.9f, big * 7.5f, 3);
            Fill(g, 0xFFC41E1E, width - big * 9, height - big * 1.9f, big * 7.5f * progress, 3);
            if (status != "") Text(g, Trim(status, 110), left - 18, height - small * 3, small, 0xFF7A7A7A);
            return;
        }

        BuildItems();
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            bool hot = i == hover;
            if (hot)
            {
                Fill(g, 0x22FFFFFF, it.X, it.Y, it.W, it.H);
                Fill(g, 0xFFC41E1E, it.X, it.Y + it.H * 0.18f, 4, it.H * 0.64f);
            }
            Text(g, it.Text, it.X + 18, it.Y + (it.H - big * 1.25f) / 2, big, hot ? 0xFFFFFFFF : 0xB9FFFFFF);
            if (it.Right != null)
            {
                Text(g, it.Right, it.X + it.W + 14, it.Y + (it.H - small * 1.3f) / 2, small, it.RightOn ? 0xFF78C878 : 0xFF8C8C8C);
                if (!string.IsNullOrEmpty(it.RightDim))
                    Text(g, it.RightDim, it.X + it.W + 14 + small * 3.5f, it.Y + (it.H - small * 1.3f) / 2, small, 0xFF8C8C8C);
            }
        }

        var foot = status != "" ? status : $"SotF Mods Launcher  ·  RedLoader {LoaderEnvironment.RedloaderVersionString}";
        Text(g, foot, left - 18, height - small * 3, small, 0xFF7A7A7A);
    }

    static string Trim(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";

    static void Fill(IntPtr g, uint argb, float x, float y, float w, float h)
    {
        GdipCreateSolidFill(argb, out var b);
        GdipFillRectangle(g, b, x, y, w, h);
        GdipDeleteBrush(b);
    }

    static void Gradient(IntPtr g, float x, float y, float w, float h, uint from, uint to, int mode)
    {
        var r = new RectF { X = x - 1, Y = y - 1, W = w + 2, H = h + 2 };
        GdipCreateLineBrushFromRect(ref r, from, to, mode, 3, out var b);
        GdipFillRectangle(g, b, x, y, w, h);
        GdipDeleteBrush(b);
    }

    static readonly Dictionary<(float, bool), IntPtr> Fonts = new();
    static IntPtr family;

    static void Text(IntPtr g, string text, float x, float y, float size, uint argb, bool bold = false)
    {
        if (family == IntPtr.Zero && GdipCreateFontFamilyFromName("Bahnschrift", IntPtr.Zero, out family) != 0)
            GdipCreateFontFamilyFromName("Segoe UI", IntPtr.Zero, out family);
        if (!Fonts.TryGetValue((size, bold), out var font))
        {
            GdipCreateFont(family, size, bold ? 1 : 0, 2, out font);
            Fonts[(size, bold)] = font;
        }
        GdipCreateSolidFill(argb, out var b);
        var r = new RectF { X = x, Y = y, W = width - x, H = size * 2 };
        GdipDrawString(g, text, text.Length, font, ref r, IntPtr.Zero, b);
        GdipDeleteBrush(b);
    }

    // ---------- interop ----------

    const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
    const uint WM_DESTROY = 0x0002, WM_PAINT = 0x000F, WM_CLOSE = 0x0010, WM_ERASEBKGND = 0x0014, WM_KEYDOWN = 0x0100,
        WM_TIMER = 0x0113, WM_MOUSEMOVE = 0x0200, WM_LBUTTONUP = 0x0202, WM_MOUSEWHEEL = 0x020A;
    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2;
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
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
    [DllImport("user32")] static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr fn);
    [DllImport("user32")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("shell32", CharSet = CharSet.Unicode)] static extern IntPtr ExtractIcon(IntPtr inst, string file, int index);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdiplus")] static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] static extern int GdipLoadImageFromFile(string file, out IntPtr img);
    [DllImport("gdiplus")] static extern int GdipDisposeImage(IntPtr img);
    [DllImport("gdiplus")] static extern int GdipGetImageWidth(IntPtr img, out uint w);
    [DllImport("gdiplus")] static extern int GdipGetImageHeight(IntPtr img, out uint h);
    [DllImport("gdiplus")] static extern int GdipCreateFromHDC(IntPtr dc, out IntPtr g);
    [DllImport("gdiplus")] static extern int GdipDeleteGraphics(IntPtr g);
    [DllImport("gdiplus")] static extern int GdipSetSmoothingMode(IntPtr g, int mode);
    [DllImport("gdiplus")] static extern int GdipSetInterpolationMode(IntPtr g, int mode);
    [DllImport("gdiplus")] static extern int GdipSetTextRenderingHint(IntPtr g, int hint);
    [DllImport("gdiplus")] static extern int GdipDrawImageRect(IntPtr g, IntPtr img, float x, float y, float w, float h);
    [DllImport("gdiplus")] static extern int GdipCreateSolidFill(uint argb, out IntPtr brush);
    [DllImport("gdiplus")] static extern int GdipCreateLineBrushFromRect(ref RectF r, uint c1, uint c2, int mode, int wrap, out IntPtr brush);
    [DllImport("gdiplus")] static extern int GdipDeleteBrush(IntPtr brush);
    [DllImport("gdiplus")] static extern int GdipFillRectangle(IntPtr g, IntPtr brush, float x, float y, float w, float h);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] static extern int GdipCreateFontFamilyFromName(string name, IntPtr collection, out IntPtr family);
    [DllImport("gdiplus")] static extern int GdipCreateFont(IntPtr family, float size, int style, int unit, out IntPtr font);
    [DllImport("gdiplus", CharSet = CharSet.Unicode)] static extern int GdipDrawString(IntPtr g, string s, int len, IntPtr font, ref RectF r, IntPtr format, IntPtr brush);
}
