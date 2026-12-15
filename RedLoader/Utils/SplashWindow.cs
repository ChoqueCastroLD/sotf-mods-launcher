using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RedLoader.Utils;

public class SplashWindow
{
    [DllImport("Splash.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int create_window();
    
    [DllImport("Splash.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int close_window();
    
    [DllImport("Splash.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern void print_to_console(StringBuilder str);

    [DllImport("Splash.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern void set_background_path(StringBuilder str);
    
    [DllImport("Splash.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void set_progress(float progress);
    
    [DllImport("Splash.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void show_console(bool show);

    public static int TotalProgressSteps = 100;

    public static void CreateWindow()
    {
        set_background_path(new StringBuilder(Path.Combine(LoaderEnvironment.LoaderDirectory, "bg.png")));
        
        var thread = new Thread(CreateWindowThread);
        thread.Start();
    }
    
    public static void CloseWindow()
    {
        close_window();
    }
    
    public static void PrintToConsole(string str)
    {
        if (RedLoader.Launcher.LauncherWindow.Active) { RedLoader.Launcher.LauncherWindow.SetStatus(str); return; }
        var sb = new StringBuilder(str);
        print_to_console(sb);
    }
    
    public static void SetProgress(float progress)
    {
        if (RedLoader.Launcher.LauncherWindow.Active) { RedLoader.Launcher.LauncherWindow.SetProgress(progress); return; }
        set_progress(progress);
    }

    public static void SetProgressSteps(int step)
    {
        if (RedLoader.Launcher.LauncherWindow.Active) { RedLoader.Launcher.LauncherWindow.SetProgress(step / (float)TotalProgressSteps); return; }
        set_progress(step / (float)TotalProgressSteps);
    }

    public static void HookLog()
    {
        RLog.MsgDrawingCallbackHandler -= LogCallback;
        RLog.MsgDrawingCallbackHandler += LogCallback;
    }
    
    public static void UnhookLog()
    {
        RLog.MsgDrawingCallbackHandler -= LogCallback;
    }

    private static void LogCallback(Color namesectionColor, Color textColor, string namesection, string text)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(namesection)) sb.Append($"[{namesection}] ");
        sb.Append(text);
        if (RedLoader.Launcher.LauncherWindow.Active) { RedLoader.Launcher.LauncherWindow.SetStatus(sb.ToString()); return; }
        print_to_console(sb);
    }

    private static void CreateWindowThread()
    {
        create_window();
        show_console(true);
    }
}
