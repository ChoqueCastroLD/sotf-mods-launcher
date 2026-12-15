using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace RedLoader.Launcher;

/// <summary>
/// Game options changed in the menu reach the game running behind it the way its own options menu does it
/// (GameSettingsManager.SetSetting, then the setting's change callbacks), so the preloaded save is kept.
/// Only the options the game takes when it starts (its window's resolution and mode) still need a restart.
/// </summary>
internal static class LiveOptions
{
    // the hidden game's window would change size or mode behind the menu: taken at the next start
    static readonly HashSet<string> atStart = new(StringComparer.Ordinal) { "Display.Resolution", "Display.Fullscreen" };

    public static bool AtStartOnly(string key) => atStart.Contains(key);

    // nothing in the game listens for these (seen on 1.5.0): a loaded world only takes them when it loads again
    static readonly HashSet<string> notListened = new(StringComparer.Ordinal) { "Graphics.QualityPreset", "Graphics.AmbientOcclusionQuality", "Graphics.WaterDisplacement" };

    /// <summary>A preloaded world would need a restart to show this option (any thread).</summary>
    public static bool NotListened(string key) { lock (notListened) return notListened.Contains(key); }

    static readonly object gate = new();
    static readonly Dictionary<string, object> pending = new();
    static long since, nextTry;

    /// <summary>Any thread: the value goes to the game on its next frame (the latest one per option).</summary>
    public static void Apply(string key, object value)
    {
        lock (gate)
        {
            pending[key] = value;
            if (since == 0) since = Environment.TickCount64;
            nextTry = 0;
        }
    }

    static Type manager, callbacks;
    static Func<bool> ready;

    /// <summary>Main thread, every frame (ModSettings' queue): cheap when nothing is waiting.</summary>
    public static void Tick()
    {
        if (since == 0 || Environment.TickCount64 < nextTry) return;
        KeyValuePair<string, object>[] todo;
        lock (gate) todo = pending.ToArray();
        if (!Ready())
        {
            // the game has not read its settings yet: it reads them from the file the menu writes, and these are
            // set on top as soon as it can take them
            nextTry = Environment.TickCount64 + 500;
            if (Environment.TickCount64 - since < 180_000) return;
            foreach (var kv in todo) GameOptions.NeedRestart(kv.Key, Name(kv.Key) + " changed");
            Clear(todo);
            return;
        }
        foreach (var kv in todo)
        {
            try
            {
                var t = kv.Value.GetType();
                var set = manager.GetMethod("SetSetting", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), t }, null);
                var run = callbacks?.GetMethod("RunCallbacks", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), t }, null);
                if (set == null) throw new MissingMethodException("SetSetting(" + t.Name + ")");
                // in the world, an option nothing listens to (read once when the world loads, or kept as another
                // type by the game) would only show after a restart
                var listened = Listened(kv.Key, t);
                set.Invoke(null, new[] { kv.Key, kv.Value });
                run?.Invoke(null, new[] { kv.Key, kv.Value });
                if (listened == false) lock (notListened) notListened.Add(kv.Key);
                if (listened == false && GameBridge.InWorld)
                {
                    GameOptions.NeedRestart(kv.Key, Name(kv.Key) + " changed");
                    RLog.Msg($"[Launcher] option {kv.Key} = {kv.Value} set; the loaded world only takes it on a restart");
                }
                else RLog.Msg($"[Launcher] option {kv.Key} = {kv.Value} applied to the running game");
            }
            catch (Exception e)
            {
                // could not be put in: taken at the next start instead
                RLog.Warning($"[Launcher] option {kv.Key} could not be applied live ({(e.InnerException ?? e).Message}): restart");
                GameOptions.NeedRestart(kv.Key, Name(kv.Key) + " changed");
            }
        }
        Clear(todo);
    }

    static string Name(string key) => GameOptions.Label(key);

    // whether the game has a change callback for the option, of the value's type (null: cannot tell)
    static bool? Listened(string key, Type t)
    {
        try
        {
            var name = t == typeof(bool) ? "BoolActions" : t == typeof(int) ? "IntActions" : t == typeof(float) ? "FloatActions" : "StringActions";
            var dict = callbacks?.GetProperty(name, BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            var has = dict?.GetType().GetMethod("ContainsKey");
            return has == null ? null : (bool)has.Invoke(dict, new object[] { key });
        }
        catch
        {
            return null;
        }
    }

    static void Clear(KeyValuePair<string, object>[] done)
    {
        lock (gate)
        {
            foreach (var kv in done)
                if (pending.TryGetValue(kv.Key, out var v) && Equals(v, kv.Value)) pending.Remove(kv.Key);
            if (pending.Count == 0) since = 0;
        }
    }

    // the game's settings manager is up (it is a scene object: none before the first scene)
    static bool Ready()
    {
        try
        {
            if (manager == null)
            {
                manager = Find("Sons.Settings.GameSettingsManager");
                callbacks = Find("Sons.Settings.SettingCallbacks");
                if (manager == null) return false;
                // SingletonBehaviour<T>: a static member of the manager's own type
                for (var b = manager.BaseType; b != null && ready == null; b = b.BaseType)
                {
                    var p = b.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).FirstOrDefault(x => x.PropertyType == manager);
                    if (p != null) ready = () => p.GetValue(null) is UnityEngine.Object o && o;
                }
                ready ??= () => true;
            }
            return ready();
        }
        catch
        {
            return false;
        }
    }

    static Type Find(string name) => AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(name)).FirstOrDefault(t => t != null);
}
