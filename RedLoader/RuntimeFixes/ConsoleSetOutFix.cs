using System;
using System.IO;
using System.Text;
using HarmonyLib;
using RedLoader;

namespace RedLoader.Preloader.RuntimeFixes;

public static class ConsoleSetOutFix
{
    private static LoggedTextWriter loggedTextWriter;
    // internal static ManualLogSource ConsoleLogSource = Logger.CreateLogSource("Console");

    public static void Apply()
    {
        loggedTextWriter = new LoggedTextWriter { Parent = Console.Out };
        Console.SetOut(loggedTextWriter);
        // SotF Mods Launcher: the patch is Harmony's first use (a third of a second of setting up). It runs while Unity
        // starts natively instead of before it, and is waited for before mods are loaded (Warmup).
        Warmup = System.Threading.Tasks.Task.Run(() =>
        {
            try { HarmonyLib.Harmony.CreateAndPatchAll(typeof(ConsoleSetOutFix)); }
            catch (Exception e) { RLog.Warning("Console.SetOut fix: " + e.Message); }
        });
    }

    /// <summary>Harmony set up in the background (see Apply); waited for before the first mod is loaded.</summary>
    public static System.Threading.Tasks.Task Warmup;

    [HarmonyPatch(typeof(Console), nameof(Console.SetOut))]
    [HarmonyPrefix]
    private static bool OnSetOut(TextWriter newOut)
    {
        loggedTextWriter.Parent = newOut;
        return false;
    }
}

internal class LoggedTextWriter : TextWriter
{
    public override Encoding Encoding { get; } = Encoding.UTF8;

    public TextWriter Parent { get; set; }

    public override void Flush() => Parent.Flush();

    public override void Write(string value)
    {
        // ConsoleSetOutFix.ConsoleLogSource.Log(LogLevel.Info, value);
        RLog.Msg(value);
        Parent.Write(value);
    }

    public override void WriteLine(string value)
    {
        // ConsoleSetOutFix.ConsoleLogSource.Log(LogLevel.Info, value);
        RLog.Msg(value);
        Parent.WriteLine(value);
    }
}
