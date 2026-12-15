using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace RedLoader.Launcher;

/// <summary>
/// The settings a mod registers (SonsSdk's SettingsRegistry, the same list the in-game mod settings show, or else a
/// config category named after the mod), as options-page rows. Values are read from the mod's own entries; changes are
/// made on the game's main thread (the mod may react to them) and saved to the mod's .cfg file right away.
/// </summary>
internal static class ModSettings
{
    static readonly ConcurrentQueue<Action> mainThread = new();
    static bool watching;

    /// <summary>Main thread, once: changes made in the menu are carried out between frames.</summary>
    public static void Watch()
    {
        if (watching) return;
        watching = true;
        GlobalEvents.OnUpdate.Subscribe(() =>
        {
            while (mainThread.TryDequeue(out var a))
            {
                try { a(); }
                catch (Exception e) { RLog.Warning("[Launcher] mod setting: " + (e.InnerException ?? e).Message); }
            }
            LiveOptions.Tick();
        });
    }

    // the mod's entries, and whether its changes only count after a restart
    static (List<ConfigEntry> entries, bool restart)? Find(string modId)
    {
        try
        {
            // SonsSdk's registry, by mod id
            var reg = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SonsSdk")?.GetType("SUI.SettingsRegistry");
            if (reg?.GetField("SettingsEntries", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null) is IDictionary dict)
            {
                foreach (DictionaryEntry kv in dict)
                {
                    if (!string.Equals(kv.Key as string, modId, StringComparison.OrdinalIgnoreCase)) continue;
                    var v = kv.Value;
                    var restart = v.GetType().GetField("ChangesNeedRestart")?.GetValue(v) is true;
                    var list = new List<ConfigEntry>();
                    if (v.GetType().GetField("ConfigEntries")?.GetValue(v) is IEnumerable items)
                        foreach (var it in items)
                            if (it?.GetType().GetField("ConfigEntry")?.GetValue(it) is ConfigEntry ce) list.Add(ce);
                    // the rest of the same categories too: the registry can leave entries out (one declared on the
                    // same line as others, for one)
                    foreach (var cat0 in list.Select(e => e.Category).Where(c => c != null).Distinct().ToList())
                        foreach (var e in cat0.Entries)
                            if (!list.Contains(e)) list.Add(e);
                    if (list.Count > 0) return (list, restart);
                }
            }
            // a config category with the mod's name
            var cat = ConfigSystem.Categories.FirstOrDefault(c => string.Equals(c.Identifier, modId, StringComparison.OrdinalIgnoreCase));
            if (cat != null && cat.Entries.Count > 0) return (cat.Entries.ToList(), false);
        }
        catch (Exception e) { RLog.Warning("[Launcher] mod settings of " + modId + ": " + e.Message); }
        return null;
    }

    public static bool Has(string modId) => Rows(modId) != null;

    static readonly Dictionary<string, GameOptions.Tab> tabs = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, long> misses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The mod's settings as rows, or null when it registers none (or is not loaded).</summary>
    public static GameOptions.Tab Rows(string modId)
    {
        if (tabs.TryGetValue(modId, out var t)) return t;
        // none yet: looked up again a few seconds later (mods register theirs while the game starts), not every frame
        if (misses.TryGetValue(modId, out var at) && Environment.TickCount64 - at < 4000) return null;
        var found = Find(modId);
        if (found == null) { misses[modId] = Environment.TickCount64; return null; }
        var (entries, restart) = found.Value;
        t = new GameOptions.Tab { Name = "SETTINGS" };
        foreach (var e in entries)
        {
            if (e == null || e.IsHidden || e is KeybindConfigEntry) continue;
            var type = e.GetReflectedType();
            var o = new GameOptions.Option
            {
                Key = "Mod." + modId + "." + e.Identifier,
                Label = string.IsNullOrWhiteSpace(e.DisplayName) ? e.Identifier : e.DisplayName,
                Entry = e,
                Help = e.Description ?? "",
                NeedsRestart = restart,
            };
            if (type == typeof(bool)) { o.Kind = "toggle"; o.DefBool = (bool)Default(e); }
            else if (e.HasOptions) { o.Kind = "choice"; o.Options = e.Options.ToList(); o.DefString = e.GetDefaultValueAsString(); }
            else if (type.IsEnum) { o.Kind = "choice"; o.Options = Enum.GetNames(type).ToList(); o.DefString = e.GetDefaultValueAsString(); }
            else if (type == typeof(float) || type == typeof(int) || type == typeof(double))
            {
                o.Kind = "slider";
                o.Round = type == typeof(int);
                var def = Convert.ToSingle(Default(e), CultureInfo.InvariantCulture);
                o.DefFloat = def;
                o.Min = e.Min ?? Math.Min(0, def);
                o.Max = e.Max ?? Math.Max(def * 2, o.Round ? 10 : 1);
            }
            else continue; // text and keys: left to the in-game settings
            t.Options.Add(o);
        }
        if (t.Options.Count == 0) { misses[modId] = Environment.TickCount64; return null; }
        tabs[modId] = t;
        return t;
    }

    static object Default(ConfigEntry e) => e.GetType().GetProperty("DefaultValue")?.GetValue(e);

    // ---- values (the row shows what was set at once, the entry takes it on the next frame)

    public static object Value(GameOptions.Option o) => o.Shadow ?? o.Entry.BoxedValue;

    public static void Set(GameOptions.Option o, object v)
    {
        var e = o.Entry;
        var type = e.GetReflectedType();
        if (type.IsEnum && v is string name) v = Enum.Parse(type, name);
        else if (type != typeof(bool) && type != typeof(string) && !type.IsEnum) v = Convert.ChangeType(v, type, CultureInfo.InvariantCulture);
        o.Shadow = v;
        mainThread.Enqueue(() =>
        {
            e.BoxedValue = v;
            e.Category?.SaveToFile(false);
            o.Shadow = null;
        });
        if (o.NeedsRestart) GameOptions.NeedRestart(o.Key, o.Label + " (mod setting) changed");
    }
}
