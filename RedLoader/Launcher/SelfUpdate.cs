using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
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
    public const string Version = "1.7.4";
    const string Releases = "https://api.github.com/repos/ChoqueCastroLD/sotf-mods-launcher/releases/latest";

    /// <summary>A newer launcher that is already in place for the next start, or "".</summary>
    public static volatile string Installed = "";

    static string Dll => Assembly.GetExecutingAssembly().Location;

    // the file is a RedLoader assembly whose launcher says the release's version (read as metadata, never loaded)
    static bool Carries(string path, Version version)
    {
        try
        {
            if (AssemblyName.GetAssemblyName(path).Name != "RedLoader") return false;
            var text = System.Text.Encoding.Unicode.GetBytes(version.ToString(version.Build >= 0 ? 3 : 2));
            var bytes = File.ReadAllBytes(path);
            return bytes.AsSpan().IndexOf(text) >= 0;
        }
        catch
        {
            return false;
        }
    }

    static string BootFile => Path.Combine(Path.GetDirectoryName(Dll)!, "launcher-boot.txt");

    /// <summary>
    /// At the very start: counts starts that never got to the menu. A launcher that just updated itself and then fails
    /// to open its menu 3 times in a row is swapped back for the one before it (kept as RedLoader.dll.prev), which runs
    /// from the next start; the failing one is kept as RedLoader.dll.bad and not installed again.
    /// </summary>
    public static void Boot()
    {
        try
        {
            var parts = File.Exists(BootFile) ? File.ReadAllText(BootFile).Trim().Split(' ') : Array.Empty<string>();
            var count = parts.Length == 2 && parts[0] == Version && int.TryParse(parts[1], out var c) ? c + 1 : 1;
            // the dll this one replaced: .old until this version's menu came up once (then Clean removes it), .prev after
            var prev = File.Exists(Dll + ".old") ? Dll + ".old" : Dll + ".prev";
            // only a version that never got to its menu here is rolled back
            var ok = Path.Combine(Path.GetDirectoryName(Dll)!, "launcher-ok.txt");
            var worked = File.Exists(ok) && File.ReadAllText(ok).Trim() == Version;
            if (count >= 3 && !worked && File.Exists(prev))
            {
                RLog.Error($"[Launcher] launcher {Version} did not get to its menu {count - 1} times: going back to the previous one at the next start");
                var bad = Dll + ".bad";
                if (File.Exists(bad)) File.Delete(bad);
                File.Move(Dll, bad);
                File.Move(prev, Dll);
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(Dll)!, "launcher-skip.txt"), Version);
                count = 0;
                rolledBack = true;
            }
            File.WriteAllText(BootFile, $"{Version} {count}");
        }
        catch (Exception e) { RLog.Warning("[Launcher] boot check: " + e.Message); }
    }

    /// <summary>The menu is up: this version works, and the one it replaced is kept as the fallback.</summary>
    static bool rolledBack;

    public static void BootOk()
    {
        if (rolledBack) return; // this run is the version being given up: it must not mark itself as working
        try
        {
            File.WriteAllText(BootFile, $"{Version} 0");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(Dll)!, "launcher-ok.txt"), Version);
            var old = Dll + ".old";
            if (File.Exists(old)) File.Copy(old, Dll + ".prev", true);
        }
        catch { }
    }

    /// <summary>Leftovers of the last swap.</summary>
    public static void Clean()
    {
        try
        {
            foreach (var old in Directory.GetFiles(Path.GetDirectoryName(Dll)!, Path.GetFileName(Dll) + ".old*"))
                try { File.Delete(old); } catch { /* still mapped by a game that is closing: next time */ }
            var fresh = Dll + ".new";
            if (File.Exists(fresh)) File.Delete(fresh);
        }
        catch
        {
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
            // a version that already failed here and was rolled back is not installed again
            var skip = Path.Combine(Path.GetDirectoryName(Dll)!, "launcher-skip.txt");
            if (File.Exists(skip) && File.ReadAllText(skip).Trim() == latest.ToString()) return;
            if (r.TryGetProperty("draft", out var d) && d.GetBoolean() || r.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return;
            var asset = r.GetProperty("assets").EnumerateArray()
                .FirstOrDefault(a => a.GetProperty("name").GetString()?.Equals("RedLoader.dll", StringComparison.OrdinalIgnoreCase) == true);
            if (asset.ValueKind != JsonValueKind.Object) return;
            var url = asset.GetProperty("browser_download_url").GetString();
            // GitHub's own checksum of the asset ("sha256:..."), when it gives one
            var digest = asset.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String ? dg.GetString() ?? "" : "";
            RLog.Msg($"[Launcher] launcher {latest} available (this is {Version}): downloading");

            var bytes = Catalog.Http.GetByteArrayAsync(url).GetAwaiter().GetResult();
            // a real .NET assembly, not an error page or a cut download
            if (bytes.Length < 100_000 || bytes[0] != 'M' || bytes[1] != 'Z') throw new Exception("the download is not a dll");
            if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                && !Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest.Substring(7), StringComparison.OrdinalIgnoreCase))
                throw new Exception("the download does not match the release's checksum");
            Clean();
            var fresh = Dll + ".new";
            File.WriteAllBytes(fresh, bytes);
            // it must be this loader: an assembly named RedLoader that carries the launcher
            if (!Carries(fresh, latest)) { File.Delete(fresh); throw new Exception("the download is not a launcher build"); }
            // the running dll can be renamed, not overwritten; an older .old still in use gets a name of its own
            var aside = File.Exists(Dll + ".old") ? Dll + ".old" + DateTime.UtcNow.Ticks : Dll + ".old";
            File.Move(Dll, aside);
            try { File.Move(fresh, Dll); }
            catch { File.Move(aside, Dll); throw; }
            Installed = latest.ToString();
            RLog.Msg($"[Launcher] updated itself {Version} -> {latest}: used from the next start");
            Catalog.Tell($"Launcher {latest} installed: it opens the next time you start the game.");
        }
        catch (Exception e)
        {
            RLog.Warning("[Launcher] self update: " + e.Message);
            // never leave the launcher without its dll
            try { if (!File.Exists(Dll) && File.Exists(Dll + ".old")) File.Move(Dll + ".old", Dll); } catch { }
            try { if (File.Exists(Dll + ".new")) File.Delete(Dll + ".new"); } catch { }
        }
    }
}
