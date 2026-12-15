using System;
using System.IO;
using System.Linq;

namespace RedLoader.Launcher;

/// <summary>
/// The player's own title logo and background (OPTIONS › LAUNCHER). The chosen picture is copied into the cache
/// (cache/custom/logo.png, background.jpg, ...), so the original can be moved or deleted afterwards.
/// </summary>
internal static class CustomArt
{
    public const string Logo = "logo", Background = "background";
    public static readonly string[] Extensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };

    static string Dir => Path.Combine(Catalog.CacheDir, "custom");

    /// <summary>The kept copy, or null when the game's own is used.</summary>
    public static string Get(string kind)
    {
        try
        {
            if (!Directory.Exists(Dir)) return null;
            return Extensions.Select(e => Path.Combine(Dir, kind + e)).FirstOrDefault(File.Exists);
        }
        catch { return null; }
    }

    /// <summary>Keeps a copy of the picture (the old one must no longer be open). Returns the copy.</summary>
    public static string Set(string kind, string source)
    {
        var ext = Path.GetExtension(source).ToLowerInvariant();
        if (!Extensions.Contains(ext)) throw new IOException("not a PNG, JPG, BMP or GIF picture");
        Directory.CreateDirectory(Dir);
        var dest = Path.Combine(Dir, kind + ext);
        var tmp = dest + ".tmp";
        File.Copy(source, tmp, true);
        Clear(kind);
        File.Move(tmp, dest);
        return dest;
    }

    /// <summary>Back to the game's own picture (the copy must no longer be open).</summary>
    public static void Clear(string kind)
    {
        foreach (var e in Extensions)
        {
            var f = Path.Combine(Dir, kind + e);
            try { if (File.Exists(f)) File.Delete(f); }
            catch (Exception x) { RLog.Warning("[Launcher] could not remove " + f + ": " + x.Message); }
        }
    }
}
