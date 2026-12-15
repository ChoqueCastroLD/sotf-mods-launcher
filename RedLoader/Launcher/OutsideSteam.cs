using System;
using System.Runtime.InteropServices;

namespace RedLoader.Launcher;

/// <summary>
/// Steam runs the game inside a job that ends every process the game starts when the game ends, and it counts every
/// process the game made as the game (a new launch waits for them all). WMI makes a process that is neither.
/// </summary>
internal static class OutsideSteam
{
    /// <summary>Has WMI make the process (its parent is then WMI's host, not the game). True once it exists.</summary>
    public static bool Start(string commandLine)
    {
        if (!OperatingSystem.IsWindows()) return false;
        // COM refuses outgoing calls while the window thread answers a sent (input-synchronous) message: a thread of
        // its own makes the call either way
        var ok = false;
        var t = new System.Threading.Thread(() => ok = Make(commandLine)) { IsBackground = true };
        t.SetApartmentState(System.Threading.ApartmentState.MTA);
        t.Start();
        return t.Join(15000) && ok;
    }

    static bool Make(string commandLine)
    {
        try
        {
            var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType == null) return false;
            var locator = Activator.CreateInstance(locatorType);
            var services = Call(locator, "ConnectServer", ".", @"root\cimv2");
            var process = Call(services, "Get", "Win32_Process");
            var result = Call(process, "Create", commandLine);
            var code = Convert.ToInt32(result);
            if (code != 0) RLog.Msg($"[Launcher] WMI could not make the helper ({code})");
            return code == 0;
        }
        catch (Exception e)
        {
            RLog.Msg("[Launcher] WMI: " + (e.InnerException ?? e).Message);
            return false;
        }
    }

    static object Call(object o, string method, params object[] args) =>
        o.GetType().InvokeMember(method, System.Reflection.BindingFlags.InvokeMethod, null, o, args);
}
