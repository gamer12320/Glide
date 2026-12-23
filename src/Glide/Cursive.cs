using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Glide;

/// <summary>
/// Joined handwriting as pen strokes, based on the public Hershey "Script Simplex" vector font.
/// Letters end where the next one begins, so words are drawn in one movement.
/// </summary>
internal static class Cursive
{
    sealed record Glyph(int w, int[][] s);
    static readonly Lazy<Dictionary<string, Glyph>> Font = new(() =>
    {
        using var s = typeof(Cursive).Assembly.GetManifestResourceStream("cursive.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Glyph>>(s)!;
    });

    /// <summary>Strokes in font units: baseline at y=9, capitals up to y=-12, descenders down to y=21.</summary>
    static List<List<PointF>> Line(string text, float yOff, out float width)
    {
        var strokes = new List<List<PointF>>();
        float x = 0;
        foreach (var raw in text.Normalize(NormalizationForm.FormD))
        {
            char c = raw switch { '’' or '‘' => '\'', '“' or '”' => '"', '–' or '—' => '-', _ => raw };
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                float m = x - 8, t = yOff - 5; // above the letter just written
                switch (c)
                {
                    case '\u0308': strokes.Add([new(m - 2, t), new(m - 1.4f, t + .6f)]); strokes.Add([new(m + 3, t), new(m + 3.6f, t + .6f)]); break;
                    case '\u0301': strokes.Add([new(m + 3, t - 2), new(m, t + 1)]); break;
                    case '\u0300': strokes.Add([new(m - 1, t - 2), new(m + 2, t + 1)]); break;
                    case '\u0302': strokes.Add([new(m - 2, t + 1), new(m + 1, t - 2), new(m + 4, t + 1)]); break;
                    case '\u0303': strokes.Add([new(m - 3, t), new(m - 1, t - 1.5f), new(m + 2, t), new(m + 4, t - 1.5f)]); break;
                    case '\u0327': strokes.Add([new(m + 1, yOff + 9), new(m + 2, yOff + 11), new(m, yOff + 13)]); break;
                }
                continue;
            }
            if (!Font.Value.TryGetValue(c.ToString(), out var g)) throw new ActionError("unsupported_character", $"Het teken '{c}' kan niet in handschrift worden getekend.");
            foreach (var s in g.s)
            {
                var pts = new List<PointF>(s.Length / 2);
                for (int i = 0; i + 1 < s.Length; i += 2) pts.Add(new(x + s[i], yOff + s[i + 1]));
                if (pts.Count == 0) continue;
                // Continue the previous stroke when this letter starts where the last one ended.
                if (strokes.Count > 0 && Math.Abs(strokes[^1][^1].X - pts[0].X) <= 1.5f && Math.Abs(strokes[^1][^1].Y - pts[0].Y) <= 1.5f) strokes[^1].AddRange(pts.Skip(1));
                else strokes.Add(pts);
            }
            x += g.w;
        }
        width = x;
        return strokes;
    }

    /// <summary>Fits the text in the box (physical pixels) and returns smoothed strokes.</summary>
    public static List<List<Point>> Layout(string text, Rectangle box)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) throw new ActionError("empty_text", "Er is geen tekst om te schrijven.");
        const float lineH = 38;
        float best = 0; List<List<PointF>>? pick = null;
        // Try every sensible number of lines and keep the largest writing that fits.
        for (int lines = 1; lines <= Math.Min(12, words.Length); lines++)
        {
            Line(text, 0, out float total);
            float target = total / lines;
            var rows = new List<string>(); var cur = "";
            foreach (var w in words)
            {
                var next = cur.Length == 0 ? w : cur + " " + w;
                Line(next, 0, out float nw);
                if (cur.Length > 0 && nw > target * 1.08f && rows.Count < lines - 1) { rows.Add(cur); cur = w; } else cur = next;
            }
            rows.Add(cur);
            float maxW = 1; var all = new List<List<PointF>>();
            for (int i = 0; i < rows.Count; i++) { all.AddRange(Line(rows[i], i * lineH, out float rw)); maxW = Math.Max(maxW, rw); }
            float scale = Math.Min(box.Width / (maxW + 4), box.Height / (rows.Count * lineH - 4));
            if (scale > best) { best = scale; pick = all; }
        }
        if (best < 0.45f) throw new ActionError("area_too_small", "Het schrijfvak is te klein voor deze tekst. Kies een groter vak of minder tekst.");
        best = Math.Min(best, 6);
        return pick!.Select(s => Smooth(s.Select(p => new PointF(box.Left + (p.X + 2) * best, box.Top + (p.Y + 13) * best)).ToList(), box)).ToList();
    }

    /// <summary>Catmull-Rom smoothing, so the pen follows curves instead of corners.</summary>
    public static List<Point> Smooth(List<PointF> p, Rectangle clamp)
    {
        var o = new List<Point>();
        void Add(double x, double y)
        {
            var q = new Point(Math.Clamp((int)Math.Round(x), clamp.Left, clamp.Right - 1), Math.Clamp((int)Math.Round(y), clamp.Top, clamp.Bottom - 1));
            if (o.Count == 0 || o[^1] != q) o.Add(q);
        }
        Add(p[0].X, p[0].Y);
        for (int i = 0; i + 1 < p.Count; i++)
        {
            PointF a = p[Math.Max(0, i - 1)], b = p[i], c = p[i + 1], d = p[Math.Min(p.Count - 1, i + 2)];
            double len = Math.Sqrt(Math.Pow(c.X - b.X, 2) + Math.Pow(c.Y - b.Y, 2));
            int n = Math.Clamp((int)(len / 5), 1, 40);
            for (int k = 1; k <= n; k++)
            {
                double t = (double)k / n, t2 = t * t, t3 = t2 * t;
                double F(double w, double x, double y, double z) => 0.5 * (2 * x + (y - w) * t + (2 * w - 5 * x + 4 * y - z) * t2 + (3 * x - w - 3 * y + z) * t3);
                Add(F(a.X, b.X, c.X, d.X), F(a.Y, b.Y, c.Y, d.Y));
            }
        }
        if (o.Count == 1) o.Add(new(o[0].X + 1, o[0].Y));
        return o;
    }
}
