using System.Buffers.Binary;

namespace BmsSkins.Core;

/// <param name="Part">Which paint texture: a material position that every skin of the aircraft fills, see <see cref="ModelFolder.PaintAt"/>.</param>
/// <param name="X">Left edge as a fraction of the texture; the others likewise.</param>
/// <param name="Turns">Quarter turns clockwise that make the crop upright.</param>
public sealed record TextureCrop(int Part, double X, double Y, double W, double H, int Turns = 0);

/// <summary>Finds where one side of the vertical tail is painted, from the shape of the aircraft itself.</summary>
public static class TailFinder
{
    // A vertex is position, normal, tangent (3 floats each), texture u v and, in the 48 byte form, a sign.
    private const int Grid = 256;

    private readonly record struct Tri(int Texture, double Area, double Height, double Side, float U0, float V0, float U1, float V1, float U2, float V2, double Du, double Dv, bool Mirrored, double Low, double High, double Aft, double Fore);

    /// <returns>The crop, or null when the model has no recognisable tail.</returns>
    public static TextureCrop? Find(ModelFolder m) => FindTail(m)?.Crop;

    /// <returns>The tail with its shape, or null when the model has no recognisable one.</returns>
    public static Tail? FindTail(ModelFolder m)
    {
        // Far LODs share the texture layout and are quicker to read, but the farthest have markings cut in half.
        var lods = m.Lods.Select((l, i) => (Lod: l, Size: ModelFolder.BmlSize(l.BmlPath), Last: i > 0 && i == m.Lods.Count - 1)).OrderBy(l => l.Size).ToList();
        var good = lods.Where(l => l.Size >= 7_000_000 && !l.Last).ToList();
        foreach (var (lod, _, _) in good.Concat(lods.Except(good).Reverse()).Take(2))
            // On a few aircraft the fin itself is stored as a moving part, so look among everything second.
            if ((Find(m, lod, false) ?? Find(m, lod, true)) is { } hit) return hit;
        return null;
    }

    private static Tail? Find(ModelFolder m, Lod lod, bool moving)
    {
        var body = ModelFolder.BmlHead(lod.BmlPath, int.MaxValue);
        int U(int o) => BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(o));
        int p = 4, names = U(p); p += 4;
        for (int i = 0; i < names; i++) p += 4 + U(p);
        int wide = U(p) == 2 ? 4 : 2, indices = U(p + 4); p += 16;
        int nodes = p, indexBytes = indices * wide, vertices = -1;
        for (; p + 8 + (long)indexBytes < body.Length; p++)
            if (U(p) == indexBytes && p + 8 + indexBytes + (long)U(p + 4 + indexBytes) == body.Length) { vertices = p + 8 + indexBytes; break; }
        if (vertices < 0) return null;
        int nodesEnd = p;

        // Which paint texture each material uses, leaving out glass, pilots, lights and the like.
        var textures = m.TexturesOf(0);
        var paint = new Dictionary<int, int>();
        for (int i = 0; i < lod.Sets[0].Length; i++)
        {
            var file = ModelFolder.TexturesIn(m.FindMaterial(lod.Sets[0][i])).FirstOrDefault(t => t.Slot == 0).File;
            int at = file == null ? -1 : textures.ToList().FindIndex(t => string.Equals(t.File, file, StringComparison.OrdinalIgnoreCase));
            if (at >= 0 && ModelFolder.IsPaint(lod.Sets[0][i])) paint[i] = at;
        }

        var parts = new List<(int Start, int Count, int Stride, int Texture, bool Moves)>();
        // The parts sit in a list of nodes: moving parts with their own position, and switches that show one of several.
        const int Primitive = 1, Move = 2, MoveEnd = 3, Switch = 4, SwitchEnd = 5;
        static int Size(int type) => type switch { 1 => 60, 2 => 96, 4 => 21, 6 => 64, 8 => 48, 3 or 5 or 7 => 12, _ => 0 };
        var first = new Dictionary<int, int>();
        for (p = nodes; p + 12 <= nodesEnd;)
        {
            int type = U(p), size = Size(type); if (size == 0 || p + size > nodesEnd) return null;
            if (type == Switch) first[U(p + 12)] = Math.Min(first.GetValueOrDefault(U(p + 12), int.MaxValue), U(p + 16));
            p += size;
        }
        var moves = new Stack<(int At, float[] M)>(); var shown = new Stack<bool>();
        for (p = nodes; p + 12 <= nodesEnd; p += Size(U(p)))
        {
            switch (U(p))
            {
                case Move:
                    var w = new float[12]; for (int i = 0; i < 12; i++) w[i < 3 ? i : 3 + (i - 3) % 3 * 3 + (i - 3) / 3] = BinaryPrimitives.ReadSingleLittleEndian(body.AsSpan(p + 48 + i * 4)); // shift, then rotation, stored by columns
                    moves.Push((p, moves.Count == 0 ? w : Join(moves.Peek().M, w))); break;
                case MoveEnd: if (moves.Count > 0) moves.Pop(); break;
                case Switch: shown.Push((shown.Count == 0 || shown.Peek()) && U(p + 16) == first[U(p + 12)]); break;
                case SwitchEnd: if (shown.Count > 0) shown.Pop(); break;
                case Primitive:
                    if (U(p + 12) != 4 || U(p + 40) is not (44 or 48) || shown.Count > 0 && !shown.Peek()) break;
                    int stride = U(p + 40), count = U(p + 36), start = U(p + 32), mat = U(p + 56) >> 16;
                    if (count < 3 || start < 0 || vertices + start + (long)count * stride > body.Length || !paint.TryGetValue(mat, out var tex)) break;
                    parts.Add((vertices + start, count, stride, tex, moves.Count > 0));
                    if (moves.Count > 0) for (int i = 0; i < count; i++) { Place(vertices + start + i * stride, moves.Peek().M, true); Place(vertices + start + i * stride + 12, moves.Peek().M, false); }
                    break;
            }
        }

        static float[] Join(float[] a, float[] b)
        {
            var o = new float[12];
            for (int i = 0; i < 3; i++)
            {
                o[i] = a[i] + a[3 + i * 3] * b[0] + a[4 + i * 3] * b[1] + a[5 + i * 3] * b[2];
                for (int j = 0; j < 3; j++) o[3 + i * 3 + j] = a[3 + i * 3] * b[3 + j] + a[4 + i * 3] * b[6 + j] + a[5 + i * 3] * b[9 + j];
            }
            return o;
        }
        void Place(int at, float[] m, bool shift)
        {
            float x = BinaryPrimitives.ReadSingleLittleEndian(body.AsSpan(at)), y = BinaryPrimitives.ReadSingleLittleEndian(body.AsSpan(at + 4)), z = BinaryPrimitives.ReadSingleLittleEndian(body.AsSpan(at + 8));
            for (int i = 0; i < 3; i++) BinaryPrimitives.WriteSingleLittleEndian(body.AsSpan(at + i * 4), (shift ? m[i] : 0) + m[3 + i * 3] * x + m[4 + i * 3] * y + m[5 + i * 3] * z);
        }

        float F(int o) => BinaryPrimitives.ReadSingleLittleEndian(body.AsSpan(o));
        // Tail height is measured on the rear part of the aircraft. x is sideways, y up, z towards the nose.
        // Anything far to the side is wing, not tail.
        // Percentiles, because drag chutes and refuelling hoses trail far behind and would stretch a plain range.
        // Fins are fixed. Chutes and rotors move, and so do rudders, but those only matter once the fin is known.
        var still = moving ? parts : parts.Where(q => !q.Moves).ToList();
        var zs = still.SelectMany(q => Enumerable.Range(0, q.Count / 3).Select(i => F(q.Start + i * 3 * q.Stride + 8))).Order().ToList();
        if (zs.Count < 100) return null;
        double back = zs[zs.Count / 10], length = zs[zs.Count * 9 / 10] - back, rear = back + length * 0.4, side = length * 0.3;
        // Transports have their fin far behind most of the detail; fighters may have a chute there instead.
        foreach (var reach in new[] { 1.6, 1.0, 0.7, 0.5 })
        {
            double behind = back - length * reach, top = 0;
            foreach (var (s, n, w, _, _) in still) for (int i = 0; i < n; i++) if (F(s + i * w + 8) is var z && z < rear && z > behind && Math.Abs(F(s + i * w)) < side) top = Math.Max(top, F(s + i * w + 4));

            (double Area, TextureCrop Crop, List<Tri> Fin, int Face)? best = null;
            foreach (int face in new[] { 1, -1 })
            {
                var found = new List<Tri>();
                foreach (var (s, n, stride, tex, _) in still)
                    for (int i = 0; i + 2 < n; i += 3)
                    {
                        int a = s + i * stride, b = a + stride, c = b + stride;
                        double x0 = F(a), y0 = F(a + 4), z0 = F(a + 8), x1 = F(b), y1 = F(b + 4), z1 = F(b + 8), x2 = F(c), y2 = F(c + 4), z2 = F(c + 8);
                        double cy = (y0 + y1 + y2) / 3;
                        if ((z0 + z1 + z2) / 3 > rear || (z0 + z1 + z2) / 3 < behind || cy < top * 0.42) continue;
                        // One side at a time, seen from outside: face says which way it points.
                        double cx = (x0 + x1 + x2) / 3 * face; if (cx < -0.05 || cx > side) continue;
                        if ((F(a + 12) + F(b + 12) + F(c + 12)) / 3 * face < 0.75) continue;
                        double nx = (y1 - y0) * (z2 - z0) - (z1 - z0) * (y2 - y0), ny = (z1 - z0) * (x2 - x0) - (x1 - x0) * (z2 - z0), nz = (x1 - x0) * (y2 - y0) - (y1 - y0) * (x2 - x0);
                        double area = Math.Sqrt(nx * nx + ny * ny + nz * nz) / 2;
                        float u0 = F(a + 36), v0 = F(a + 40), u1 = F(b + 36), v1 = F(b + 40), u2 = F(c + 36), v2 = F(c + 40);
                        if (!(area > 0) || !float.IsFinite(u0 + v0 + u1 + v1 + u2 + v2)) continue;
                        float bu = MathF.Floor((u0 + u1 + u2) / 3), bv = MathF.Floor((v0 + v1 + v2) / 3);
                        // How height changes across the texture, to know which way is up in the picture.
                        double det = (u1 - u0) * (v2 - v0) - (u2 - u0) * (v1 - v0), du = 0, dv = 0;
                        if (Math.Abs(det) > 1e-9) { du = ((y1 - y0) * (v2 - v0) - (y2 - y0) * (v1 - v0)) / det; dv = ((y2 - y0) * (u1 - u0) - (y1 - y0) * (u2 - u0)) / det; }
                        double len = Math.Sqrt(du * du + dv * dv); if (len > 0) { du /= len; dv /= len; }
                        found.Add(new Tri(tex, area, cy, cx, u0 - bu, v0 - bv, u1 - bu, v1 - bv, u2 - bu, v2 - bv, du, dv, det * nx * face < 0, Math.Min(y0, Math.Min(y1, y2)), Math.Max(y0, Math.Max(y1, y2)), Math.Min(z0, Math.Min(z1, z2)), Math.Max(z0, Math.Max(z1, z2))));
                    }

                // Keep the patch of texture that covers the most tail: group triangles that touch on a coarse grid.
                foreach (var g in found.GroupBy(t => t.Texture))
                {
                    var cell = new int[Grid * Grid]; var list = g.ToList();
                    static int C(float f) => Math.Clamp((int)(f * Grid), 0, Grid - 1);
                    foreach (var t in list) Cover(t, (x, y) => cell[y * Grid + x] = -1);
                    int groups = 0;
                    for (int i = 0; i < cell.Length; i++)
                    {
                        if (cell[i] != -1) continue;
                        groups++; var todo = new Stack<int>(); todo.Push(i); cell[i] = groups;
                        while (todo.Count > 0)
                        {
                            int k = todo.Pop(), kx = k % Grid, ky = k / Grid;
                            for (int y = Math.Max(0, ky - 1); y <= Math.Min(Grid - 1, ky + 1); y++)
                                for (int x = Math.Max(0, kx - 1); x <= Math.Min(Grid - 1, kx + 1); x++)
                                    if (cell[y * Grid + x] == -1) { cell[y * Grid + x] = groups; todo.Push(y * Grid + x); }
                        }
                    }
                    foreach (var patch in list.GroupBy(t => cell[C((t.V0 + t.V1 + t.V2) / 3) * Grid + C((t.U0 + t.U1 + t.U2) / 3)]))
                    {
                        double area = patch.Sum(t => t.Area);
                        // A fin is thin from side to side; a drag chute or a fuselage is not.
                        if (patch.Max(t => t.Side) - patch.Min(t => t.Side) > 0.5 * (patch.Max(t => t.Height) - patch.Min(t => t.Height))) continue;
                        // Lettering reads backwards on a mirrored side, so the other one wins if there is one.
                        if (patch.Sum(t => t.Mirrored ? t.Area : -t.Area) > 0) area *= 0.5;
                        if (face < 0) area *= 0.6; // same side for every aircraft unless it is clearly worse
                        if (best != null && area <= best.Value.Area) continue;
                        double x0 = patch.Min(t => Math.Min(t.U0, Math.Min(t.U1, t.U2))), x1 = patch.Max(t => Math.Max(t.U0, Math.Max(t.U1, t.U2)));
                        double y0 = patch.Min(t => Math.Min(t.V0, Math.Min(t.V1, t.V2))), y1 = patch.Max(t => Math.Max(t.V0, Math.Max(t.V1, t.V2)));
                        double pad = Math.Max(x1 - x0, y1 - y0) * 0.04;
                        x0 = Math.Clamp(x0 - pad, 0, 1); x1 = Math.Clamp(x1 + pad, 0, 1); y0 = Math.Clamp(y0 - pad, 0, 1); y1 = Math.Clamp(y1 + pad, 0, 1);
                        if (Math.Min(x1 - x0, y1 - y0) < 0.15 * Math.Max(x1 - x0, y1 - y0) || x1 - x0 < 0.01) continue; // a sliver, not a tail
                        double up = patch.Sum(t => t.Area * t.Du), vp = patch.Sum(t => t.Area * t.Dv);
                        int turns = Math.Abs(vp) >= Math.Abs(up) ? (vp <= 0 ? 0 : 2) : (up > 0 ? 3 : 1);
                        if (m.PartOf(0, textures[g.Key].File) is not { } part) continue;
                        best = (area, new TextureCrop(part, x0, y0, x1 - x0, y1 - y0, turns), patch.ToList(), face);
                    }
                }
            }
            if (best != null) return Shape(best.Value.Crop, best.Value.Fin, best.Value.Face);
        }
        return null;

        Tail Shape(TextureCrop crop, List<Tri> fin, int face)
        {
            double top = fin.Max(t => t.High), low = fin.Min(t => t.Low), aft = fin.Min(t => t.Aft), fore = fin.Max(t => t.Fore), tall = top - low, chord = fore - aft;
            double middle = fin.Sum(t => t.Side * t.Area) / fin.Sum(t => t.Area), thick = tall * 0.1;
            IEnumerable<int> All() { foreach (var (s, n, stride, _, _) in parts) for (int i = 0; i + 2 < n; i += 3) yield return s + i * stride | (stride == 48 ? 1 << 30 : 0); }
            // The fin may be painted in several patches; widen to everything flat and upright beside the one that was found.
            double from = aft - chord * 0.5, to = fore + chord * 0.5;
            foreach (int k in All())
            {
                int at = k & ~(1 << 30), step = (k >> 30) != 0 ? 48 : 44; double cy = (F(at + 4) + F(at + step + 4) + F(at + 2 * step + 4)) / 3, cx = (F(at) + F(at + step) + F(at + 2 * step)) / 3 * face;
                if (cy < low + tall * 0.45 || cy > top || cx < middle - thick || cx > fin.Max(t => t.Side) + thick * 0.5 || (F(at + 12) + F(at + step + 12) + F(at + 2 * step + 12)) / 3 * face < 0.75) continue;
                double z0 = Math.Min(F(at + 8), Math.Min(F(at + step + 8), F(at + 2 * step + 8))), z1 = Math.Max(F(at + 8), Math.Max(F(at + step + 8), F(at + 2 * step + 8)));
                if (z0 > from && z1 < to) { aft = Math.Min(aft, z0); fore = Math.Max(fore, z1); }
            }
            chord = fore - aft;
            // Follow the fin down through its root. The root is narrow; the fuselage below it is suddenly wide.
            var near = All().Select(k => (At: k & ~(1 << 30), Step: (k >> 30) != 0 ? 48 : 44)).Where(t => { double z = F(t.At + 8); return z > aft - chord && z < fore + chord; }).ToList();
            double bottom = low, floor = low - tall * 0.6;
            for (double y = low + tall * 0.3; y > floor; y -= tall / 80)
            {
                double wide = 0;
                foreach (var (at, step) in near)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = at + e * step, b = at + (e + 1) % 3 * step; double ya = F(a + 4), yb = F(b + 4);
                        if (ya > y == yb > y) continue;
                        double k = (y - ya) / (yb - ya), z = F(a + 8) + k * (F(b + 8) - F(a + 8)), x = (F(a) + k * (F(b) - F(a))) * face;
                        if (z > aft + chord * 0.2 && z < fore - chord * 0.2 && x > middle && x < side) wide = Math.Max(wide, x - middle);
                    }
                if (wide > thick) break;
                bottom = Math.Min(bottom, y);
            }
            double left = aft - chord * 0.03, right = fore + chord * 0.06, outer = fin.Max(t => t.Side) + thick * 1.5, inner = fin.Min(t => t.Side) - thick * 3;
            var tris = new List<TailTri>();
            foreach (var (s, n, stride, tex, _) in parts)
            {
                if (m.PartOf(0, textures[tex].File) is not { } part) continue;
                for (int i = 0; i + 2 < n; i += 3)
                {
                    int a = s + i * stride, b = a + stride, c = b + stride;
                    double xa = F(a) * face, xb = F(b) * face, xc = F(c) * face;
                    if (Math.Max(xa, Math.Max(xb, xc)) > outer || Math.Min(xa, Math.Min(xb, xc)) < inner || (F(a + 12) + F(b + 12) + F(c + 12)) * face <= 0) continue;
                    if (Math.Max(F(a + 4), Math.Max(F(b + 4), F(c + 4))) < bottom || Math.Max(F(a + 8), Math.Max(F(b + 8), F(c + 8))) < left || Math.Min(F(a + 8), Math.Min(F(b + 8), F(c + 8))) > right) continue;
                    tris.Add(new TailTri(part, F(a + 8) * face, F(a + 4), (float)xa, F(a + 36), F(a + 40), F(b + 8) * face, F(b + 4), (float)xb, F(b + 36), F(b + 40), F(c + 8) * face, F(c + 4), (float)xc, F(c + 36), F(c + 40)));
                }
            }
            double edge = tall * 0.02;
            return new Tail(crop, tris.ToArray(), (float)(face > 0 ? left : -right), (float)bottom, (float)(right - left), (float)(top + edge - bottom));
        }

        static void Cover(Tri t, Action<int, int> mark)
        {
            // Dense samples across the triangle; exact coverage is not needed for grouping.
            float size = Math.Max(Math.Max(Math.Abs(t.U0 - t.U1), Math.Abs(t.U0 - t.U2)), Math.Max(Math.Abs(t.V0 - t.V1), Math.Abs(t.V0 - t.V2)));
            int n = Math.Clamp((int)(size * Grid * 2) + 1, 1, 200);
            for (int i = 0; i <= n; i++)
                for (int j = 0; j <= n - i; j++)
                {
                    float a = (float)i / n, b = (float)j / n, c = 1 - a - b;
                    mark(Math.Clamp((int)((a * t.U0 + b * t.U1 + c * t.U2) * Grid), 0, Grid - 1), Math.Clamp((int)((a * t.V0 + b * t.V1 + c * t.V2) * Grid), 0, Grid - 1));
                }
        }
    }
}
