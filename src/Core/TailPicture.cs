namespace BmsSkins.Core;

/// <summary>One triangle of the tail seen from the side: across, up and towards the viewer, with its place on the texture.</summary>
internal readonly record struct TailTri(int Part, float X0, float Y0, float Z0, float U0, float V0, float X1, float Y1, float Z1, float U1, float V1, float X2, float Y2, float Z2, float U2, float V2);

/// <summary>The vertical tail of an aircraft, fin and root, as it looks from the side.</summary>
public sealed class Tail
{
    private readonly TailTri[] _tris;
    private readonly float _left, _bottom, _width, _height;

    /// <summary>Where the fin is on its texture, for showing it in the texture viewer.</summary>
    public TextureCrop Crop { get; }

    internal Tail(TextureCrop crop, TailTri[] tris, float left, float bottom, float width, float height) { Crop = crop; _tris = tris; _left = left; _bottom = bottom; _width = width; _height = height; }

    /// <summary>The texture files a skin's tail is drawn from.</summary>
    public IReadOnlyList<string> FilesOf(ModelFolder m, int set) => _tris.Select(t => t.Part).Distinct().Select(p => m.PaintAt(set, p)).Where(f => f != null).Select(f => m.FullPath(f!)).Distinct().ToList();

    private sealed record Paint(DecodedImage Image, bool SeeThrough);

    /// <summary>Draws the tail with the textures of one skin.</summary>
    /// <param name="size">Longest side of the picture.</param>
    /// <param name="instead">Texture names of the skin to files to use in their place, for a preview.</param>
    /// <returns>Pixels with premultiplied alpha; clear where there is no tail. Null when no texture can be read.</returns>
    public DecodedImage? Draw(ModelFolder m, int set, int size, IReadOnlyDictionary<string, string>? instead = null)
    {
        const int over = 2; // drawn larger and averaged down, for smooth edges
        float scale = size * over / Math.Max(_width, _height);
        int w = Math.Max(over, (int)(_width * scale) / over * over), h = Math.Max(over, (int)(_height * scale) / over * over);

        var paints = new Dictionary<int, Paint>();
        foreach (var g in _tris.GroupBy(t => t.Part))
        {
            if (m.PaintAt(set, g.Key) is not { } file) continue;
            var path = instead != null && instead.TryGetValue(file, out var other) ? other : m.FullPath(file);
            if (!File.Exists(path)) continue;
            // Read the texture about as finely as it will be seen.
            double seen = g.Sum(t => Math.Abs((t.X1 - t.X0) * (t.Y2 - t.Y0) - (t.X2 - t.X0) * (t.Y1 - t.Y0))) * scale * scale, on = g.Sum(t => Math.Abs((t.U1 - t.U0) * (t.V2 - t.V0) - (t.U2 - t.U0) * (t.V1 - t.V0)));
            int want = on > 0 ? (int)Math.Clamp(Math.Sqrt(seen / on), 128, 4096) : 512;
            // Levels come in powers of two; take the next one up, but not for a few pixels.
            int level = 128; while (level * 1.2 < want && level < 4096) level *= 2;
            try { paints[g.Key] = new Paint(Dds.Load(path, level), m.IsSeeThrough(set, g.Key)); }
            catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException) { }
        }
        if (paints.Count == 0) return null;

        var depth = new float[w * h]; Array.Fill(depth, float.MinValue);
        var px = new float[w * h * 4];
        foreach (var t in _tris) if (paints.TryGetValue(t.Part, out var p) && !p.SeeThrough) Fill(t, p);
        // Markings lie on top of the paint below them, farthest first.
        foreach (var t in _tris.Where(t => paints.TryGetValue(t.Part, out var p) && p.SeeThrough).OrderBy(t => t.Z0 + t.Z1 + t.Z2)) Fill(t, paints[t.Part]);

        int ow = w / over, oh = h / over; var o = new byte[ow * oh * 4];
        for (int y = 0; y < oh; y++)
            for (int x = 0; x < ow; x++)
                for (int c = 0; c < 4; c++)
                {
                    float sum = 0;
                    for (int j = 0; j < over; j++) for (int i = 0; i < over; i++) sum += px[((y * over + j) * w + x * over + i) * 4 + c];
                    o[(y * ow + x) * 4 + c] = (byte)Math.Clamp(sum / (over * over) + 0.5f, 0, 255);
                }
        return new DecodedImage(ow, oh, o);

        void Fill(in TailTri t, Paint p)
        {
            float x0 = (t.X0 - _left) * scale, y0 = h - (t.Y0 - _bottom) * scale, x1 = (t.X1 - _left) * scale, y1 = h - (t.Y1 - _bottom) * scale, x2 = (t.X2 - _left) * scale, y2 = h - (t.Y2 - _bottom) * scale;
            float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0); if (Math.Abs(area) < 1e-6f) return;
            int left = Math.Max(0, (int)MathF.Floor(Math.Min(x0, Math.Min(x1, x2)))), right = Math.Min(w - 1, (int)MathF.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
            int up = Math.Max(0, (int)MathF.Floor(Math.Min(y0, Math.Min(y1, y2)))), down = Math.Min(h - 1, (int)MathF.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
            float near = _height * 0.1f; // flat markings can dip a little under a curved fin
            for (int y = up; y <= down; y++)
                for (int x = left; x <= right; x++)
                {
                    float cx = x + 0.5f, cy = y + 0.5f;
                    float a = ((x1 - cx) * (y2 - cy) - (x2 - cx) * (y1 - cy)) / area, b = ((x2 - cx) * (y0 - cy) - (x0 - cx) * (y2 - cy)) / area, c = 1 - a - b;
                    if (a < -1e-4f || b < -1e-4f || c < -1e-4f) continue;
                    float z = a * t.Z0 + b * t.Z1 + c * t.Z2; int at = y * w + x;
                    if (p.SeeThrough ? z < depth[at] - near : z <= depth[at]) continue;
                    var (blue, green, red, alpha) = Sample(p.Image, a * t.U0 + b * t.U1 + c * t.U2, a * t.V0 + b * t.V1 + c * t.V2);
                    if (!p.SeeThrough) alpha = 1; else if (alpha < 0.02f) continue;
                    float keep = 1 - alpha; int q = at * 4;
                    px[q] = blue * alpha + px[q] * keep; px[q + 1] = green * alpha + px[q + 1] * keep; px[q + 2] = red * alpha + px[q + 2] * keep; px[q + 3] = 255 * alpha + px[q + 3] * keep;
                    if (alpha > 0.5f) depth[at] = Math.Max(depth[at], z);
                }
        }
    }

    private static (float, float, float, float) Sample(DecodedImage i, float u, float v)
    {
        float x = (u - MathF.Floor(u)) * i.Width - 0.5f, y = (v - MathF.Floor(v)) * i.Height - 0.5f; int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y); float fx = x - x0, fy = y - y0;
        int At(int px, int py) => (((py % i.Height + i.Height) % i.Height) * i.Width + (px % i.Width + i.Width) % i.Width) * 4;
        int a = At(x0, y0), b = At(x0 + 1, y0), c = At(x0, y0 + 1), d = At(x0 + 1, y0 + 1);
        float Mix(int k) => (i.Bgra[a + k] * (1 - fx) + i.Bgra[b + k] * fx) * (1 - fy) + (i.Bgra[c + k] * (1 - fx) + i.Bgra[d + k] * fx) * fy;
        return (Mix(0), Mix(1), Mix(2), Mix(3) / 255);
    }
}
