using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RedLoader.Launcher;

/// <summary>
/// Unity starts behind the launcher's menu (so PLAY only has the mods and the game's own loading left), and it makes its
/// window during that start. While the menu is open that window is kept hidden and never activated: a hook on Unity's
/// main thread sees it being created and holds back every attempt to show it, so there is no black window, taskbar
/// entry or stolen focus. At PLAY it is shown (behind the launcher, which covers it until the world is ready).
/// Everything here runs on Unity's main thread.
/// </summary>
internal static class GameWindowHold
{
    static IntPtr hook, game, original;
    static HookProc cbt;
    static WndProc subclass;
    static volatile bool holding;
    static bool wantShow;

    /// <summary>The game's window has been let show (PLAY). From then on nothing may change the game's frame pacing
    /// while a menu scene starts: see HiddenPacing.</summary>
    public static bool Released { get; private set; }

    /// <summary>Before Unity starts (Preloader.Run, main thread).</summary>
    public static void Begin()
    {
        if (!OperatingSystem.IsWindows()) return;
        holding = true;
        cbt = Cbt;
        hook = SetWindowsHookEx(WH_CBT, cbt, IntPtr.Zero, GetCurrentThreadId());
    }

    /// <summary>PLAY: Unity's window may show (behind the launcher) from now on. Main thread.</summary>
    public static void Release()
    {
        if (!holding) return;
        // quiet tests: the game's window is never shown
        if (LauncherWindow.Quiet) { RLog.Msg("[Launcher] quiet: the game window stays hidden"); return; }
        holding = false;
        Released = true;
        HiddenPacing.Shown();
        if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
        if (game != IntPtr.Zero && wantShow) ShowWindow(game, SW_SHOWNOACTIVATE);
        RLog.Msg($"[Launcher] game window {(game == IntPtr.Zero ? "not made yet" : "held behind the menu")}");
    }

    static IntPtr Cbt(int code, IntPtr w, IntPtr l)
    {
        try
        {
            if (holding && code == HCBT_CREATEWND && game == IntPtr.Zero && Class(w) == "UnityWndClass")
            {
                game = w;
                // CBT_CREATEWND { CREATESTRUCT* lpcs; HWND after }: CREATESTRUCT.style sits after 4 pointers + 4 ints
                var cs = Marshal.ReadIntPtr(l);
                var styleAt = IntPtr.Size * 4 + 16;
                var style = Marshal.ReadInt32(cs, styleAt);
                if ((style & WS_VISIBLE) != 0)
                {
                    wantShow = true;
                    Marshal.WriteInt32(cs, styleAt, style & ~WS_VISIBLE);
                }
                subclass = Proc;
                original = SetWindowLongPtr(w, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(subclass));
            }
            // never let it take the focus from the menu
            if (holding && code == HCBT_ACTIVATE && w == game && game != IntPtr.Zero) return (IntPtr)1;
        }
        catch
        {
            // a hook must never throw into Unity
        }
        return CallNextHookEx(hook, code, w, l);
    }

    static IntPtr Proc(IntPtr h, uint msg, IntPtr w, IntPtr l)
    {
        if (holding && msg == WM_WINDOWPOSCHANGING && l != IntPtr.Zero)
        {
            // WINDOWPOS { HWND hwnd; HWND after; int x, y, cx, cy; uint flags }
            var at = IntPtr.Size * 2 + 16;
            var flags = (uint)Marshal.ReadInt32(l, at);
            if ((flags & SWP_SHOWWINDOW) != 0)
            {
                wantShow = true;
                Marshal.WriteInt32(l, at, (int)(flags & ~SWP_SHOWWINDOW));
            }
        }
        return CallWindowProc(original, h, msg, w, l);
    }

    static string Class(IntPtr h)
    {
        var sb = new StringBuilder(64);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    const int WH_CBT = 5, HCBT_CREATEWND = 3, HCBT_ACTIVATE = 5, GWLP_WNDPROC = -4, SW_SHOWNOACTIVATE = 4;
    const int WS_VISIBLE = 0x10000000;
    const uint WM_WINDOWPOSCHANGING = 0x46, SWP_SHOWWINDOW = 0x40, PM_NOREMOVE = 0, PM_QS_SENDMESSAGE = 0x400000;

    delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
    delegate IntPtr WndProc(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr w, l; public uint time; public int x, y; }

    [DllImport("user32")] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr mod, uint thread);
    [DllImport("user32")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32")] static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32", EntryPoint = "CallWindowProcW")] static extern IntPtr CallWindowProc(IntPtr prev, IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32", EntryPoint = "PeekMessageW")] static extern bool PeekMessage(out MSG m, IntPtr h, uint min, uint max, uint remove);
}
