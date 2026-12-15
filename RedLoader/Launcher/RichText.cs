using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace RedLoader.Launcher;

/// <summary>
/// Server titles, MOTDs and descriptions in rich text, like a Minecraft MOTD:
/// <c>&lt;b&gt; &lt;i&gt; &lt;u&gt; &lt;s&gt; &lt;color=#hex&gt; &lt;gradient=#a,#b&gt; &lt;rainbow&gt; &lt;wave&gt; &lt;pulse&gt; &lt;shake&gt; &lt;glow=#hex&gt; &lt;typewriter&gt;</c>
/// and Minecraft's &amp; codes. Drawn letter by letter (each letter is a cached bitmap, so the effects cost only blending).
/// </summary>
public static partial class LauncherWindow
{
    [Flags]
    enum Fx { None = 0, Bold = 1, Italic = 2, Under = 4, Strike = 8, Rainbow = 16, Wave = 32, Pulse = 64, Shake = 128, Glow = 256, Type = 512 }

    struct Glyph
    {
        public char C;
        public uint Color;      // 0: the default colour
        public Fx Fx;
        public uint GlowColor;
        public int Run, RunIndex, RunLength; // the gradient's run, for its colours
        public uint[] Stops;
    }

    static readonly Dictionary<string, List<Glyph>> richCache = new();
    static bool animated; // a drawn text moves: the page is drawn again shortly

    static readonly uint[] McColors =
    {
        0x000000, 0x0000AA, 0x00AA00, 0x00AAAA, 0xAA0000, 0xAA00AA, 0xFFAA00, 0xAAAAAA,
        0x555555, 0x5555FF, 0x55FF55, 0x55FFFF, 0xFF5555, 0xFF55FF, 0xFFFF55, 0xFFFFFF,
    };

    /// <summary>Minecraft's &amp; and § codes as tags.</summary>
    static string FromMinecraft(string s)
    {
        if (s.IndexOf('&') < 0 && s.IndexOf('§') < 0) return s;
        var sb = new System.Text.StringBuilder();
        var open = new List<string>();
        void Close() { for (int k = open.Count - 1; k >= 0; k--) sb.Append("</").Append(open[k]).Append('>'); open.Clear(); }
        for (int i = 0; i < s.Length; i++)
        {
            if ((s[i] == '&' || s[i] == '§') && i + 1 < s.Length)
            {
                var c = char.ToLowerInvariant(s[i + 1]);
                int hex = "0123456789abcdef".IndexOf(c);
                if (hex >= 0) { Close(); sb.Append($"<color=#{McColors[hex]:X6}>"); open.Add("color"); i++; continue; }
                string tag = c switch { 'l' => "b", 'o' => "i", 'n' => "u", 'm' => "s", 'k' => "shake", _ => null };
                if (tag != null) { sb.Append('<').Append(tag).Append('>'); open.Add(tag); i++; continue; }
                if (c == 'r') { Close(); i++; continue; }
            }
            sb.Append(s[i]);
        }
        Close();
        return sb.ToString();
    }

    static uint ParseHex(string h)
    {
        h = h.Trim().TrimStart('#');
        if (h.Length == 3) h = string.Concat(h.Select(c => $"{c}{c}"));
        return uint.TryParse(h, NumberStyles.HexNumber, null, out var v) ? v & 0xFFFFFF : 0xFFFFFF;
    }

    static readonly Regex TagRx = new(@"<(/?)([a-z]+)(?:=([^<>]{1,64}))?>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static List<Glyph> ParseRich(string markup)
    {
        if (richCache.TryGetValue(markup, out var cached)) return cached;
        var text = FromMinecraft(markup.Replace("\\n", "\n"));
        var list = new List<Glyph>();
        // the open tags, innermost last
        var stack = new List<(string tag, uint color, Fx fx, uint glow, uint[] stops, int run)>();
        int runs = 0, pos = 0;
        var runStart = new Dictionary<int, int>();
        void AddText(string t)
        {
            foreach (var ch in t)
            {
                var g = new Glyph { C = ch };
                foreach (var (tag, color, fx, glow, stops, run) in stack)
                {
                    g.Fx |= fx;
                    if (color != 0) g.Color = color;
                    if (glow != 0) g.GlowColor = glow;
                    if (stops != null) { g.Stops = stops; g.Run = run; g.RunIndex = list.Count - runStart[run]; g.Color = 0; }
                }
                list.Add(g);
            }
        }
        foreach (Match m in TagRx.Matches(text))
        {
            AddText(text.Substring(pos, m.Index - pos));
            pos = m.Index + m.Length;
            string name = m.Groups[2].Value.ToLowerInvariant(), arg = m.Groups[3].Value;
            if (m.Groups[1].Value == "/")
            {
                int at = stack.FindLastIndex(x => x.tag == name);
                if (at >= 0) stack.RemoveAt(at);
                continue;
            }
            switch (name)
            {
                case "b": stack.Add((name, 0, Fx.Bold, 0, null, 0)); break;
                case "i": stack.Add((name, 0, Fx.Italic, 0, null, 0)); break;
                case "u": stack.Add((name, 0, Fx.Under, 0, null, 0)); break;
                case "s": stack.Add((name, 0, Fx.Strike, 0, null, 0)); break;
                case "rainbow": stack.Add((name, 0, Fx.Rainbow, 0, null, 0)); break;
                case "wave": stack.Add((name, 0, Fx.Wave, 0, null, 0)); break;
                case "pulse": stack.Add((name, 0, Fx.Pulse, 0, null, 0)); break;
                case "shake": stack.Add((name, 0, Fx.Shake, 0, null, 0)); break;
                case "typewriter": stack.Add((name, 0, Fx.Type, 0, null, 0)); break;
                case "glow": stack.Add((name, 0, Fx.Glow, arg == "" ? 0xFFFFFF : ParseHex(arg), null, 0)); break;
                case "color": stack.Add((name, ParseHex(arg) | 0x1000000, Fx.None, 0, null, 0)); break;
                case "gradient":
                {
                    var stops = arg.Split(',').Select(ParseHex).Take(4).ToArray();
                    if (stops.Length < 2) stops = new[] { stops.FirstOrDefault(), stops.FirstOrDefault() };
                    runs++;
                    runStart[runs] = list.Count;
                    stack.Add((name, 0, Fx.None, 0, stops, runs));
                    break;
                }
                default: AddText(m.Value); break; // not a tag of ours: shown as written
            }
        }
        AddText(text.Substring(pos));
        // each gradient run's length, for its colours
        foreach (var grp in list.Select((g, i) => (g, i)).Where(x => x.g.Stops != null).GroupBy(x => x.g.Run))
        {
            int n = grp.Count();
            foreach (var (g, i) in grp) { var c = list[i]; c.RunLength = n; list[i] = c; }
        }
        if (richCache.Count > 400) richCache.Clear();
        richCache[markup] = list;
        return list;
    }

    /// <summary>The text without its markup.</summary>
    static string RichPlain(string markup) => string.IsNullOrEmpty(markup) ? "" : new string(ParseRich(markup).Select(g => g.C).ToArray());

    static uint LerpRgb(uint a, uint b, float t)
    {
        uint Ch(int sh) => (uint)Math.Clamp((int)MathF.Round(((a >> sh) & 255) + (((int)((b >> sh) & 255)) - (int)((a >> sh) & 255)) * t), 0, 255) << sh;
        return Ch(16) | Ch(8) | Ch(0);
    }

    static uint Hue(float h)
    {
        h = (h % 1 + 1) % 1 * 6;
        float x = 1 - MathF.Abs(h % 2 - 1);
        (float r, float g, float b) = h < 1 ? (1f, x, 0f) : h < 2 ? (x, 1f, 0f) : h < 3 ? (0f, 1f, x) : h < 4 ? (0f, x, 1f) : h < 5 ? (x, 0f, 1f) : (1f, 0f, x);
        return (uint)(r * 255) << 16 | (uint)(g * 255) << 8 | (uint)(b * 255);
    }

    // colours of moving text are rounded, so a letter has only a few bitmaps
    static uint Quantize(uint rgb) => rgb & 0xF0F0F0 | (rgb & 0xF0F0F0) >> 4;

    /// <summary>
    /// Draws rich text from (x, y), wrapped at <paramref name="w"/>, at most <paramref name="maxLines"/> lines; returns the
    /// height used. <paramref name="baseColor"/> is the colour of text without one; <paramref name="alpha"/> fades it all.
    /// </summary>
    static float Rich(IntPtr g, string markup, float x, float y, float w, float size, uint baseColor, float alpha = 1, int maxLines = 99, float lineGap = 1.45f, string seed = "")
    {
        if (string.IsNullOrEmpty(markup)) return 0;
        var glyphs = ParseRich(markup);
        float t = (float)clock.Elapsed.TotalSeconds, lineH = size * lineGap;
        // where each letter goes: words wrap as wholes
        var lines = new List<List<(Glyph g, float x)>> { new() };
        float cx = 0;
        int i = 0;
        while (i < glyphs.Count)
        {
            if (glyphs[i].C == '\n') { lines.Add(new()); cx = 0; i++; continue; }
            int j = i;
            float ww = 0;
            while (j < glyphs.Count && glyphs[j].C != '\n' && (j == i || glyphs[j].C != ' ')) { ww += GlyphWidth(glyphs[j], size); j++; }
            if (cx > 0 && cx + ww > w) { lines.Add(new()); cx = 0; if (glyphs[i].C == ' ') { i++; continue; } }
            for (int k = i; k < j; k++) { lines[^1].Add((glyphs[k], cx)); cx += GlyphWidth(glyphs[k], size); }
            i = j;
        }
        int shown = Math.Min(lines.Count, maxLines);
        int typed = int.MaxValue;
        if (glyphs.Any(q => (q.Fx & Fx.Type) != 0))
        {
            animated = true;
            typed = (int)(t * 18 % (glyphs.Count + 40)); // types out, holds, starts again
        }
        int n = 0;
        uint a8 = (uint)Math.Clamp(alpha * ((baseColor >> 24) / 255f) * 255, 0, 255);
        for (int l = 0; l < shown; l++)
        {
            float ly = y + l * lineH;
            var line = lines[l];
            if (l == shown - 1 && lines.Count > shown && line.Count > 0)
            {
                // cut with an ellipsis
                while (line.Count > 0 && line[^1].x + GlyphWidth(line[^1].g, size) > w - size) line.RemoveAt(line.Count - 1);
                line.Add((new Glyph { C = '…' }, line.Count > 0 ? line[^1].x + GlyphWidth(line[^1].g, size) : 0));
            }
            foreach (var (gl, gx) in line)
            {
                n++;
                if ((gl.Fx & Fx.Type) != 0 && n > typed) continue;
                if (gl.C == ' ') { Decor(g, gl, x + gx, ly, size, a8, baseColor); continue; }
                uint rgb = gl.Color != 0 ? gl.Color & 0xFFFFFF : baseColor & 0xFFFFFF;
                float ox = 0, oy = 0, k = 1;
                if (gl.Stops != null)
                {
                    float p = gl.RunLength <= 1 ? 0 : gl.RunIndex / (float)(gl.RunLength - 1) * (gl.Stops.Length - 1);
                    int s0 = Math.Min((int)p, gl.Stops.Length - 2);
                    rgb = LerpRgb(gl.Stops[s0], gl.Stops[s0 + 1], p - s0);
                }
                if ((gl.Fx & Fx.Rainbow) != 0) { rgb = Quantize(Hue(n * 0.06f - t * 0.35f)); animated = true; }
                if ((gl.Fx & Fx.Wave) != 0) { oy = MathF.Sin(t * 5 - n * 0.55f) * size * 0.14f; animated = true; }
                if ((gl.Fx & Fx.Shake) != 0)
                {
                    int f = (int)(t * 20);
                    ox = (Noise(n * 7 + f) - 0.5f) * size * 0.1f;
                    oy += (Noise(n * 13 + f) - 0.5f) * size * 0.1f;
                    animated = true;
                }
                if ((gl.Fx & Fx.Pulse) != 0) { k = 0.55f + 0.45f * (0.5f + 0.5f * MathF.Sin(t * 3.2f)); animated = true; }
                var face = (gl.Fx & (Fx.Bold | Fx.Italic)) switch { Fx.Bold => Face.Bold, Fx.Italic => Face.Italic, Fx.Bold | Fx.Italic => Face.BoldItalic, _ => Face.Roboto };
                var s = gl.C.ToString();
                uint aa = (uint)(a8 * k);
                if ((gl.Fx & Fx.Glow) != 0)
                {
                    uint ga = (uint)(aa * 0.22f) << 24 | gl.GlowColor;
                    float d = MathF.Max(1, size * 0.07f);
                    Txt(g, s, x + gx + ox - d, ly + oy, size, ga, face);
                    Txt(g, s, x + gx + ox + d, ly + oy, size, ga, face);
                    Txt(g, s, x + gx + ox, ly + oy - d, size, ga, face);
                    Txt(g, s, x + gx + ox, ly + oy + d, size, ga, face);
                }
                Txt(g, s, x + gx + ox, ly + oy, size, aa << 24 | rgb, face);
                Decor(g, gl, x + gx, ly, size, aa, rgb | 0x1000000);
            }
        }
        return shown * lineH;
    }

    static void Decor(IntPtr g, Glyph gl, float x, float y, float size, uint a8, uint rgb)
    {
        if ((gl.Fx & (Fx.Under | Fx.Strike)) == 0) return;
        float gw = GlyphWidth(gl, size), th = MathF.Max(1, size * 0.07f);
        uint c = a8 << 24 | (rgb & 0xFFFFFF);
        if ((gl.Fx & Fx.Under) != 0) Fill(g, c, x, y + size * 1.18f, gw, th);
        if ((gl.Fx & Fx.Strike) != 0) Fill(g, c, x, y + size * 0.68f, gw, th);
    }

    static float GlyphWidth(Glyph gl, float size)
    {
        var face = (gl.Fx & (Fx.Bold | Fx.Italic)) switch { Fx.Bold => Face.Bold, Fx.Italic => Face.Italic, Fx.Bold | Fx.Italic => Face.BoldItalic, _ => Face.Roboto };
        return CharWidth(Font(face, size), gl.C);
    }

    static float Noise(int n)
    {
        n = (n << 13) ^ n;
        return ((n * (n * n * 15731 + 789221) + 1376312589) & 0x7fffffff) / 2147483647f;
    }
}
