using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using RedLoader.Utils;

namespace RedLoader.Launcher;

/// <summary>
/// Keeps the launcher itself (this RedLoader.dll) up to date from the repository's GitHub releases, like a Minecraft
/// launcher does: a release tagged vX.Y.Z with a RedLoader.dll asset newer than <see cref="Version"/> is downloaded
/// in the background and swapped in (a loaded dll can be renamed, not overwritten), so the next start uses it.
/// The original RedLoader backup (RedLoader.dll.orig) is never touched.
/// </summary>
internal static class SelfUpdate
{
    public const string Version = "1.4.0";
    const string Releases = "https://api.github.com/repos/ChoqueCastroLD/sotf-mods-launcher/releases/latest";

    /// <summary>A newer launcher that is already in place for the next start, or "".</summary>
    public static volatile string Installed = "";

    static string Dll => Assembly.GetExecutingAssembly().Location;

    /// <summary>Leftovers of the last swap.</summary>
    public static void Clean()
    {
        try
        {
            var old = Dll + ".old";
            if (File.Exists(old)) File.Delete(old);
        }
        catch
        {
            // still mapped by a game that is closing: next time
        }
    }

    /// <summary>Runs on the catalog worker. No release, offline or the same version: nothing happens.</summary>
    public static void Check()
    {
        try
        {
            if (string.IsNullOrEmpty(Dll) || !File.Exists(Dll)) return;
            // for testing a release before publishing it: cache/selfupdate.url holds another releases URL
            var test = Path.Combine(Catalog.CacheDir, "selfupdate.url");
            var from = File.Exists(test) ? File.ReadAllText(test).Trim() : Releases;
            using var res = Catalog.Http.GetAsync(from).GetAwaiter().GetResult();
            // no release published yet
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return;
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(res.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            var r = doc.RootElement;
            var tag = r.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            if (!System.Version.TryParse(tag.TrimStart('v', 'V'), out var latest) || latest <= System.Version.Parse(Version)) return;
            if (r.TryGetProperty("draft", out var d) && d.GetBoolean() || r.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return;
            var url = r.GetProperty("assets").EnumerateArray()
                .Where(a => a.GetProperty("name").GetString()?.Equals("RedLoader.dll", StringComparison.OrdinalIgnoreCase) == true)
                .Select(a => a.GetProperty("browser_download_url").GetString())
                .FirstOrDefault();
            if (url == null) return;

            var bytes = Catalog.Http.GetByteArrayAsync(url).GetAwaiter().GetResult();
            // a real .NET assembly, not an error page
            if (bytes.Length < 100_000 || bytes[0] != 'M' || bytes[1] != 'Z') throw new Exception("the download is not a dll");
            var fresh = Dll + ".new";
            File.WriteAllBytes(fresh, bytes);
            Clean();
            File.Move(Dll, Dll + ".old");
            File.Move(fresh, Dll);
            Installed = latest.ToString();
            RLog.Msg($"[Launcher] updated itself {Version} -> {latest}: used from the next start");
            Catalog.Tell($"Launcher {latest} installed: it opens the next time you start the game.");
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] self update: " + e.Message);
            // never leave the launcher without its dll
            try { if (!File.Exists(Dll) && File.Exists(Dll + ".old")) File.Move(Dll + ".old", Dll); } catch { }
        }
    }
}
