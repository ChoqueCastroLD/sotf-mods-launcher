using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace RedLoader.Launcher;

/// <summary>
/// Pictures for the launcher (mod pictures from sotf-mods.com, save thumbnails): downloaded once into the cache,
/// decoded by Windows (WIC reads WebP, PNG and JPEG), scaled and cropped to the exact size they are drawn at on a
/// worker thread, and handed to the window as premultiplied bitmaps it only has to blend in.
/// </summary>
internal static unsafe class Pictures
{
    public class Pic
    {
        public IntPtr Hbm;
        public int W, H;
        public bool Failed;
    }

    static readonly Dictionary<string, Pic> ready = new();
    static readonly HashSet<string> asked = new();
    static readonly ConcurrentStack<(string key, string src, int w, int h)> todo = new();
    static readonly ConcurrentQueue<(string key, byte[] px, int w, int h)> done = new();
    static readonly SemaphoreSlim signal = new(0);
    static bool started;
    public static Action Changed = () => { };

    static string Dir => Path.Combine(Catalog.CacheDir, "pics");

    /// <summary>The picture at w x h (cropped to fill), or null while it loads. Window thread only.</summary>
    public static Pic Get(string src, int w, int h)
    {
        if (string.IsNullOrEmpty(src) || w < 2 || h < 2) return null;
        Drain();
        var key = $"{w}x{h}|{src}";
        if (ready.TryGetValue(key, out var p)) return p;
        if (asked.Add(key))
        {
            if (!started)
            {
                started = true;
                for (int i = 0; i < 3; i++) new Thread(Work) { IsBackground = true, Name = "Launcher pictures " + i }.Start();
            }
            todo.Push((key, src, w, h)); // newest first: what is on screen now loads before what was scrolled past
            signal.Release();
        }
        return null;
    }

    static void Drain()
    {
        while (done.TryDequeue(out var d))
        {
            var pic = new Pic { W = d.w, H = d.h, Failed = d.px == null };
            if (d.px != null)
            {
                var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = d.w, biHeight = -d.h, biPlanes = 1, biBitCount = 32 };
                pic.Hbm = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out var bits, IntPtr.Zero, 0);
                if (pic.Hbm != IntPtr.Zero) Marshal.Copy(d.px, 0, bits, d.px.Length);
                else pic.Failed = true;
            }
            ready[d.key] = pic;
        }
        // keep memory bounded: forget everything once there is a lot (what is on screen comes back quickly from the disk cache)
        if (ready.Count > 400)
        {
            foreach (var p in ready.Values) if (p.Hbm != IntPtr.Zero) DeleteObject(p.Hbm);
            ready.Clear();
            asked.Clear();
        }
    }

    static void Work()
    {
        CoInitializeEx(IntPtr.Zero, 0); // MTA
        while (true)
        {
            signal.Wait();
            if (!todo.TryPop(out var job)) continue;
            byte[] px = null;
            try
            {
                var file = Fetch(job.src, job.w);
                if (file != null) px = Decode(file, job.w, job.h);
            }
            catch (Exception e) { RLog.Warning("[Launcher] picture: " + e.Message); }
            done.Enqueue((job.key, px, job.w, job.h));
            Changed();
        }
    }

    // sotf-mods.com keeps resized copies next to each original (320 and 640 px wide)
    static string Fetch(string src, int w)
    {
        if (!src.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return File.Exists(src) ? src : null;
        var size = w <= 340 ? "320" : w <= 700 ? "640" : null;
        var url = size != null ? Regex.Replace(src, @"original\.webp$", size + ".webp") : src;
        Directory.CreateDirectory(Dir);
        var file = Path.Combine(Dir, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url))) + ".img");
        if (File.Exists(file) && new FileInfo(file).Length > 0) return file;
        byte[] data;
        try { data = Catalog.Http.GetByteArrayAsync(url).GetAwaiter().GetResult(); }
        catch when (url != src) { data = Catalog.Http.GetByteArrayAsync(src).GetAwaiter().GetResult(); }
        var tmp = file + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, file, true);
        return file;
    }

    // ---------------------------------------------------------------- WIC

    [ThreadStatic] static IntPtr factory;

    static readonly Guid ClsidFactory = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    static readonly Guid IidFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    static readonly Guid Pbgra = new("6fddc324-4e03-4bfe-b185-3d77768dc910");

    [StructLayout(LayoutKind.Sequential)] struct WICRect { public int X, Y, W, H; }

    static void** V(IntPtr p) => *(void***)p;
    static void Release(IntPtr p) { if (p != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)V(p)[2])(p); }
    static void Check(int hr, string what) { if (hr < 0) throw new Exception($"{what} failed (0x{hr:X8})"); }

    /// <summary>Premultiplied BGRA of the picture scaled to cover w x h and cropped to it.</summary>
    static byte[] Decode(string file, int w, int h)
    {
        if (factory == IntPtr.Zero)
        {
            var clsid = ClsidFactory;
            var iid = IidFactory;
            Check(CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out factory), "WIC");
        }
        IntPtr dec = IntPtr.Zero, frame = IntPtr.Zero, conv = IntPtr.Zero, scaler = IntPtr.Zero;
        try
        {
            fixed (char* name = file)
            {
                IntPtr d;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, char*, Guid*, uint, int, IntPtr*, int>)V(factory)[3])(factory, name, null, 0x80000000, 0, &d), "open");
                dec = d;
            }
            IntPtr f;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)V(dec)[13])(dec, 0, &f), "frame");
            frame = f;
            uint sw, sh;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, uint*, int>)V(frame)[3])(frame, &sw, &sh), "size");
            if (sw == 0 || sh == 0) return null;

            IntPtr c;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)V(factory)[10])(factory, &c), "converter");
            conv = c;
            var fmt = Pbgra;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, int, IntPtr, double, int, int>)V(conv)[8])(conv, frame, &fmt, 0, IntPtr.Zero, 0.0, 0), "convert");

            var k = Math.Max((double)w / sw, (double)h / sh);
            uint tw = (uint)Math.Max(w, Math.Ceiling(sw * k)), th = (uint)Math.Max(h, Math.Ceiling(sh * k));
            IntPtr s;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)V(factory)[11])(factory, &s), "scaler");
            scaler = s;
            // Fant: a good, cheap downscale
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, int, int>)V(scaler)[8])(scaler, conv, tw, th, 3), "scale");

            var rect = new WICRect { X = (int)(tw - w) / 2, Y = (int)(th - h) / 2, W = w, H = h };
            var px = new byte[w * h * 4];
            fixed (byte* b = px)
                Check(((delegate* unmanaged[Stdcall]<IntPtr, WICRect*, uint, uint, byte*, int>)V(scaler)[7])(scaler, &rect, (uint)(w * 4), (uint)px.Length, b), "pixels");
            return px;
        }
        catch
        {
            // a damaged cache file is fetched again next time
            if (file.StartsWith(Dir, StringComparison.OrdinalIgnoreCase)) try { File.Delete(file); } catch { }
            throw;
        }
        finally
        {
            Release(scaler);
            Release(conv);
            Release(frame);
            Release(dec);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("ole32")] static extern int CoInitializeEx(IntPtr reserved, uint model);
    [DllImport("ole32")] static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint ctx, ref Guid iid, out IntPtr obj);
    [DllImport("gdi32")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr o);
}
