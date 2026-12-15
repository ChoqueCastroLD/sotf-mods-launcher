using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace RedLoader.Launcher;

/// <summary>
/// The launcher's title page stands in front of the game's own title screen, so it shows that screen's scene: once the
/// game's title is up behind the menu, its camera renders one picture into a texture (the menu canvas is not in it) and
/// that is kept per profile (the Modern UI title lights the scene red, the plain game blue). The launcher shows it
/// from then on, and on the next start straight away.
/// </summary>
internal static class TitleShot
{
    static string Safe(string name) => new string(name.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    /// <summary>The picture for the active profile (any thread).</summary>
    public static string PathForActive => Path.Combine(Catalog.CacheDir, $"title-{Safe(Profiles.Active.Name)}.bmp");

    /// <summary>At the title, behind the menu (main thread).</summary>
    public static void Take(Action then)
    {
        if (!LauncherWindow.Active || LauncherWindow.Played) { then?.Invoke(); return; }
        // the title screen stages its scene (camera, lights) in its first seconds
        var at = Time.realtimeSinceStartup + 4;
        Camera cam = null;
        RenderTexture rt = null, before = null;
        int frames = 0;
        LemonAction tick = null;
        void Done()
        {
            GlobalEvents.OnUpdate.Unsubscribe(tick);
            if (cam) cam.targetTexture = before;
            if (rt) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            var next = then;
            then = null;
            next?.Invoke();
        }
        tick = () =>
        {
            try
            {
                if (Time.realtimeSinceStartup < at) return;
                // PLAY: the game's camera is the game's again
                if (LauncherWindow.Played || !LauncherWindow.Active) { Done(); return; }
                if (cam == null)
                {
                    cam = Camera.main;
                    if (!cam) { Done(); return; }
                    rt = new RenderTexture(Math.Max(64, Screen.width), Math.Max(64, Screen.height), 24);
                    before = cam.targetTexture;
                    cam.targetTexture = rt;
                    return;
                }
                // the game's window is hidden, so Unity does not draw its camera by itself: it is drawn here, a few
                // times over a few frames so its exposure settles in the new target
                cam.Render();
                if (++frames < 8) return;
                var old = RenderTexture.active;
                RenderTexture.active = rt;
                var tex = (Texture2D)Activator.CreateInstance(typeof(Texture2D), rt.width, rt.height); // the stub the loader builds against has no constructors
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                RenderTexture.active = old;
                var px = tex.GetPixels32();
                int w = rt.width, h = rt.height;
                UnityEngine.Object.Destroy(tex);
                Done();
                // nothing drawn (a camera that did not render): keep what there was
                long sum = 0;
                for (int i = 0; i < px.Length; i += 101) { var c = px[i]; sum += c.r + c.g + c.b; }
                if (sum / Math.Max(1, px.Length / 101) < 3) { RLog.Warning("[Launcher] title picture came out black: not kept"); return; }
                var path = PathForActive;
                Write(path, w, h, px);
                RLog.Msg($"[Launcher] title scene kept for the menu ({w}x{h})");
                LauncherWindow.SetBackdrop(path);
            }
            catch (Exception e)
            {
                RLog.Warning("[Launcher] title picture: " + e.Message);
                try { Done(); } catch { }
            }
        };
        GlobalEvents.OnUpdate.Subscribe(tick);
    }

    // 32-bit BMP, top-down (Unity's rows run bottom-up)
    static void Write(string path, int w, int h, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<Color32> px)
    {
        var data = new byte[54 + w * h * 4];
        void I32(int at, int v) => BitConverter.GetBytes(v).CopyTo(data, at);
        data[0] = (byte)'B'; data[1] = (byte)'M';
        I32(2, data.Length); I32(10, 54); I32(14, 40); I32(18, w); I32(22, -h);
        BitConverter.GetBytes((short)1).CopyTo(data, 26);
        BitConverter.GetBytes((short)32).CopyTo(data, 28);
        I32(34, w * h * 4);
        for (int y = 0; y < h; y++)
        {
            int src = (h - 1 - y) * w, dst = 54 + y * w * 4;
            for (int x = 0; x < w; x++)
            {
                var c = px[src + x];
                data[dst++] = c.b; data[dst++] = c.g; data[dst++] = c.r; data[dst++] = 255;
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, true);
    }

    /// <summary>Reads a picture written by <see cref="Write"/>: (width, height, BGRA rows top-down) or null.</summary>
    public static (int w, int h, byte[] bgra)? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var d = File.ReadAllBytes(path);
            if (d.Length < 54 || d[0] != 'B' || d[1] != 'M') return null;
            int w = BitConverter.ToInt32(d, 18), h = -BitConverter.ToInt32(d, 22);
            if (w <= 0 || h <= 0 || d.Length < 54 + w * h * 4) return null;
            var px = new byte[w * h * 4];
            Buffer.BlockCopy(d, 54, px, 0, px.Length);
            return (w, h, px);
        }
        catch { return null; }
    }
}
