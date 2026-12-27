using System.Buffers.Binary;
using System.Text;

namespace BmsSkins.Core;

public enum DdsFormat { Unknown, Bc1, Bc3, Bc4, Bc5, Bc7, Bgra32, Rgba32 }

public sealed record DdsInfo(int Width, int Height, int Mips, DdsFormat Format, int DataOffset, string FormatName);

/// <param name="Bgra">Opaque or straight-alpha pixels, 4 bytes each, top row first.</param>
public sealed record DecodedImage(int Width, int Height, byte[] Bgra);

/// <summary>Reads the DDS formats BMS skins use.</summary>
public static class Dds
{
    public static DdsInfo ReadInfo(string path)
    {
        using var s = File.OpenRead(path);
        return ReadInfo(s, path);
    }

    private static DdsInfo ReadInfo(Stream s, string path)
    {
        var h = new byte[148];
        int got = s.ReadAtLeast(h, 148, false);
        if (got < 128 || !h.AsSpan(0, 4).SequenceEqual("DDS "u8)) throw new InvalidDataException($"{Path.GetFileName(path)} is not a DDS texture.");
        int I(int o) => BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(o));
        int height = I(12), width = I(16), mips = Math.Max(1, I(28)), offset = 128;
        if (width is < 1 or > 32768 || height is < 1 or > 32768) throw new InvalidDataException($"{Path.GetFileName(path)} has an invalid size.");
        var cc = Encoding.ASCII.GetString(h, 84, 4);
        DdsFormat f; string name = cc;
        if ((I(80) & 4) == 0)
        {
            f = I(88) != 32 ? DdsFormat.Unknown : I(92) == 0xFF0000 ? DdsFormat.Bgra32 : I(92) == 0xFF ? DdsFormat.Rgba32 : DdsFormat.Unknown;
            name = I(88) + "-bit";
        }
        else if (cc == "DX10")
        {
            offset = 148; int d = I(128);
            f = d switch { 70 or 71 or 72 => DdsFormat.Bc1, 76 or 77 or 78 => DdsFormat.Bc3, 79 or 80 => DdsFormat.Bc4, 82 or 83 => DdsFormat.Bc5,
                97 or 98 or 99 => DdsFormat.Bc7, 87 or 91 => DdsFormat.Bgra32, 28 or 29 => DdsFormat.Rgba32, _ => DdsFormat.Unknown };
            name = f == DdsFormat.Unknown ? "DXGI " + d : f.ToString().ToUpperInvariant();
        }
        else f = cc switch { "DXT1" => DdsFormat.Bc1, "DXT5" => DdsFormat.Bc3, "BC4U" or "ATI1" => DdsFormat.Bc4, "BC5U" or "ATI2" => DdsFormat.Bc5, _ => DdsFormat.Unknown };
        return new DdsInfo(width, height, mips, f, offset, name);
    }

    private static int BlockBytes(DdsFormat f) => f is DdsFormat.Bc1 or DdsFormat.Bc4 ? 8 : 16;
    private static bool IsBlock(DdsFormat f) => f is not (DdsFormat.Bgra32 or DdsFormat.Rgba32);
    private static long LevelSize(DdsFormat f, int w, int h) => IsBlock(f) ? (long)((w + 3) / 4) * ((h + 3) / 4) * BlockBytes(f) : (long)w * h * 4;

    /// <summary>Decodes the largest stored level that fits in <paramref name="maxSize"/>.</summary>
    public static DecodedImage Load(string path, int maxSize)
    {
        using var s = File.OpenRead(path);
        var i = ReadInfo(s, path);
        if (i.Format == DdsFormat.Unknown) throw new NotSupportedException($"{Path.GetFileName(path)} uses {i.FormatName}, which is not supported.");
        int w = i.Width, h = i.Height; long at = i.DataOffset;
        for (int m = 1; m < i.Mips && Math.Max(w, h) > maxSize; m++)
        {
            at += LevelSize(i.Format, w, h);
            w = Math.Max(1, w / 2); h = Math.Max(1, h / 2);
        }
        var data = new byte[LevelSize(i.Format, w, h)];
        s.Position = at;
        if (s.ReadAtLeast(data, data.Length, false) < data.Length) throw new InvalidDataException($"{Path.GetFileName(path)} is incomplete.");
        var px = Decode(i.Format, data, w, h);
        while (Math.Max(w, h) > maxSize) (px, w, h) = Halve(px, w, h);
        return new DecodedImage(w, h, px);
    }

    private static (byte[], int, int) Halve(byte[] p, int w, int h)
    {
        int nw = Math.Max(1, w / 2), nh = Math.Max(1, h / 2); var o = new byte[nw * nh * 4];
        for (int y = 0; y < nh; y++)
            for (int x = 0; x < nw; x++)
                for (int c = 0; c < 4; c++)
                {
                    int x1 = Math.Min(x * 2 + 1, w - 1), y1 = Math.Min(y * 2 + 1, h - 1), x0 = Math.Min(x * 2, w - 1), y0 = Math.Min(y * 2, h - 1);
                    o[(y * nw + x) * 4 + c] = (byte)((p[(y0 * w + x0) * 4 + c] + p[(y0 * w + x1) * 4 + c] + p[(y1 * w + x0) * 4 + c] + p[(y1 * w + x1) * 4 + c] + 2) / 4);
                }
        return (o, nw, nh);
    }

    private static byte[] Decode(DdsFormat f, byte[] d, int w, int h)
    {
        if (f == DdsFormat.Bgra32) return d;
        if (f == DdsFormat.Rgba32)
        {
            for (int i = 0; i < d.Length; i += 4) (d[i], d[i + 2]) = (d[i + 2], d[i]);
            return d;
        }
        var o = new byte[w * h * 4];
        int bw = (w + 3) / 4, bytes = BlockBytes(f);
        Parallel.For(0, (h + 3) / 4, by =>
        {
            Span<byte> t = stackalloc byte[64];
            for (int bx = 0; bx < bw; bx++)
            {
                var b = d.AsSpan((by * bw + bx) * bytes, bytes);
                switch (f)
                {
                    case DdsFormat.Bc1: Color(b, t, true); break;
                    case DdsFormat.Bc3: Color(b[8..], t, false); Ramp(b, t, 3); break;
                    case DdsFormat.Bc4: Ramp(b, t, 2); for (int i = 0; i < 64; i += 4) { t[i] = t[i + 1] = t[i + 2]; t[i + 3] = 255; } break;
                    case DdsFormat.Bc5: Ramp(b, t, 2); Ramp(b[8..], t, 1); for (int i = 0; i < 64; i += 4) { t[i] = 0; t[i + 3] = 255; } break;
                    default: Bc7.Block(b, t); break;
                }
                for (int y = 0; y < 4 && by * 4 + y < h; y++)
                    t.Slice(y * 16, Math.Min(4, w - bx * 4) * 4).CopyTo(o.AsSpan(((by * 4 + y) * w + bx * 4) * 4));
            }
        });
        return o;
    }

    private static void Color(ReadOnlySpan<byte> b, Span<byte> t, bool bc1)
    {
        int c0 = b[0] | b[1] << 8, c1 = b[2] | b[3] << 8; uint idx = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        Span<int> p = stackalloc int[16];
        void Set(Span<int> q, int i, int c) { int r = c >> 11, g = c >> 5 & 63, l = c & 31; q[i * 4] = l << 3 | l >> 2; q[i * 4 + 1] = g << 2 | g >> 4; q[i * 4 + 2] = r << 3 | r >> 2; q[i * 4 + 3] = 255; }
        Set(p, 0, c0); Set(p, 1, c1);
        bool four = !bc1 || c0 > c1;
        for (int k = 0; k < 3; k++)
        {
            p[8 + k] = four ? (2 * p[k] + p[4 + k] + 1) / 3 : (p[k] + p[4 + k]) / 2;
            p[12 + k] = four ? (p[k] + 2 * p[4 + k] + 1) / 3 : 0;
        }
        p[11] = 255; p[15] = four ? 255 : 0;
        for (int i = 0; i < 16; i++, idx >>= 2) for (int k = 0; k < 4; k++) t[i * 4 + k] = (byte)p[(int)(idx & 3) * 4 + k];
    }

    private static void Ramp(ReadOnlySpan<byte> b, Span<byte> t, int channel)
    {
        int a = b[0], z = b[1]; ulong idx = BinaryPrimitives.ReadUInt64LittleEndian(b) >> 16;
        for (int i = 0; i < 16; i++, idx >>= 3)
        {
            int k = (int)(idx & 7);
            t[i * 4 + channel] = (byte)(k == 0 ? a : k == 1 ? z : a > z ? ((8 - k) * a + (k - 1) * z + 3) / 7 : k == 6 ? 0 : k == 7 ? 255 : ((6 - k) * a + (k - 1) * z + 2) / 5);
        }
    }
}

internal static class Bc7
{
    private static readonly uint[] P2 =
    {
        0x50505050,0x40404040,0x54545454,0x54505040,0x50404000,0x55545450,0x55545040,0x54504000,0x50400000,0x55555450,0x55544000,0x54400000,0x55555440,0x55550000,0x55555500,0x55000000,
        0x55150100,0x00004054,0x15010000,0x00405054,0x00004050,0x15050100,0x05010000,0x40505054,0x00404050,0x05010100,0x14141414,0x05141450,0x01155440,0x00555500,0x15014054,0x05414150,
        0x44444444,0x55005500,0x11441144,0x05055050,0x05500550,0x11114444,0x41144114,0x44111144,0x15055054,0x01055040,0x05041050,0x05455150,0x14414114,0x50050550,0x41411414,0x00141400,
        0x00041504,0x00105410,0x10541000,0x04150400,0x50410514,0x41051450,0x05415014,0x14054150,0x41050514,0x41505014,0x40011554,0x54150140,0x50505500,0x00555050,0x15151010,0x54540404,
    };
    private static readonly uint[] P3 =
    {
        0xAA685050,0x6A5A5040,0x5A5A4200,0x5450A0A8,0xA5A50000,0xA0A05050,0x5555A0A0,0x5A5A5050,0xAA550000,0xAA555500,0xAAAA5500,0x90909090,0x94949494,0xA4A4A4A4,0xA9A59450,0x2A0A4250,
        0xA5945040,0x0A425054,0xA5A5A500,0x55A0A0A0,0xA8A85454,0x6A6A4040,0xA4A45000,0x1A1A0500,0x0050A4A4,0xAAA59090,0x14696914,0x69691400,0xA08585A0,0xAA821414,0x50A4A450,0x6A5A0200,
        0xA9A58000,0x5090A0A8,0xA8A09050,0x24242424,0x00AA5500,0x24924924,0x24499224,0x50A50A50,0x500AA550,0xAAAA4444,0x66660000,0xA5A0A5A0,0x50A050A0,0x69286928,0x44AAAA44,0x66666600,
        0xAA444444,0x54A854A8,0x95809580,0x96969600,0xA85454A8,0x80959580,0xAA141414,0x96960000,0xAAAA1414,0xA05050A0,0xA0A5A5A0,0x96000000,0x40804080,0xA9A8A9A8,0xAAAAAA44,0x2A4A5254,
    };
    private static readonly byte[] A2 =
    {
        15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,15,2,8,2,2,8,8,15,2,8,2,2,8,8,2,2,
        15,15,6,8,2,8,15,15,2,8,2,2,2,15,15,6,6,2,6,8,15,15,2,2,15,15,15,15,15,2,2,15,
    };
    private static readonly byte[] A3a =
    {
        3,3,15,15,8,3,15,15,8,8,6,6,6,5,3,3,3,3,8,15,3,3,6,10,5,8,8,6,8,5,15,15,
        8,15,3,5,6,10,8,15,15,3,15,5,15,15,15,15,3,15,5,5,5,8,5,10,5,10,8,13,15,12,3,3,
    };
    private static readonly byte[] A3b =
    {
        15,8,8,3,15,15,3,8,15,15,15,15,15,15,15,8,15,8,15,3,15,8,15,8,3,15,6,10,15,15,10,8,
        15,3,15,10,10,8,9,10,6,15,8,15,3,6,6,8,15,3,15,15,15,15,15,15,15,15,15,15,3,15,15,8,
    };
    private static readonly byte[][] Weights = { Array.Empty<byte>(), Array.Empty<byte>(), new byte[] { 0, 21, 43, 64 }, new byte[] { 0, 9, 18, 27, 37, 46, 55, 64 },
        new byte[] { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 } };
    // subsets, partition bits, rotation, index selector, colour bits, alpha bits, p-bit kind (1 per endpoint, 2 per subset), index bits, second index bits
    private static readonly byte[][] Modes =
    {
        new byte[] { 3,4,0,0,4,0,1,3,0 }, new byte[] { 2,6,0,0,6,0,2,3,0 }, new byte[] { 3,6,0,0,5,0,0,2,0 }, new byte[] { 2,6,0,0,7,0,1,2,0 },
        new byte[] { 1,0,2,1,5,6,0,2,3 }, new byte[] { 1,0,2,0,7,8,0,2,2 }, new byte[] { 1,0,0,0,7,7,1,4,0 }, new byte[] { 2,6,0,0,5,5,1,2,0 },
    };

    public static void Block(ReadOnlySpan<byte> b, Span<byte> t)
    {
        ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(b), hi = BinaryPrimitives.ReadUInt64LittleEndian(b[8..]);
        int pos = 0;
        int Take(int n)
        {
            if (n == 0) return 0;
            ulong v = pos >= 64 ? hi >> (pos - 64) : pos == 0 ? lo : lo >> pos | hi << (64 - pos);
            pos += n; return (int)(v & (1ul << n) - 1);
        }
        int mode = 0;
        while (mode < 8 && Take(1) == 0) mode++;
        if (mode == 8) { t.Clear(); return; }
        var m = Modes[mode];
        int ns = m[0], part = Take(m[1]), rot = Take(m[2]), sel = Take(m[3]), cb = m[4], ab = m[5], ib = m[7], ib2 = m[8];
        Span<int> e = stackalloc int[24]; // [endpoint * 4 + channel], r g b a
        for (int c = 0; c < 3; c++) for (int i = 0; i < ns * 2; i++) e[i * 4 + c] = Take(cb);
        for (int i = 0; i < ns * 2; i++) e[i * 4 + 3] = ab > 0 ? Take(ab) : 255;
        int cp = cb, ap = ab;
        if (m[6] != 0)
        {
            Span<int> pb = stackalloc int[6];
            if (m[6] == 1) for (int i = 0; i < ns * 2; i++) pb[i] = Take(1);
            else for (int i = 0; i < ns; i++) pb[i * 2] = pb[i * 2 + 1] = Take(1);
            for (int i = 0; i < ns * 2; i++) for (int c = 0; c < (ab > 0 ? 4 : 3); c++) e[i * 4 + c] = e[i * 4 + c] << 1 | pb[i];
            cp++; if (ab > 0) ap++;
        }
        for (int i = 0; i < ns * 2; i++)
        {
            for (int c = 0; c < 3; c++) { int v = e[i * 4 + c] << 8 - cp; e[i * 4 + c] = v | v >> cp; }
            if (ab > 0) { int v = e[i * 4 + 3] << 8 - ap; e[i * 4 + 3] = v | v >> ap; }
        }
        uint map = ns == 2 ? P2[part] : ns == 3 ? P3[part] : 0;
        int a1 = ns == 2 ? A2[part] : ns == 3 ? A3a[part] : 0, a2 = ns == 3 ? A3b[part] : 0;
        Span<int> i1 = stackalloc int[16], i2 = stackalloc int[16];
        for (int i = 0; i < 16; i++) i1[i] = Take(i == 0 || ns > 1 && i == a1 || ns > 2 && i == a2 ? ib - 1 : ib);
        if (ib2 > 0) for (int i = 0; i < 16; i++) i2[i] = Take(i == 0 ? ib2 - 1 : ib2);
        for (int i = 0; i < 16; i++)
        {
            int s = (int)(map >> i * 2 & 3) * 8;
            int wc = Weights[ib][i1[i]], wa = wc;
            if (ib2 > 0) { wa = Weights[ib2][i2[i]]; if (sel == 1) (wc, wa) = (wa, wc); }
            int r = Mix(e[s], e[s + 4], wc), g = Mix(e[s + 1], e[s + 5], wc), l = Mix(e[s + 2], e[s + 6], wc), a = Mix(e[s + 3], e[s + 7], wa);
            if (rot == 1) (r, a) = (a, r); else if (rot == 2) (g, a) = (a, g); else if (rot == 3) (l, a) = (a, l);
            t[i * 4] = (byte)l; t[i * 4 + 1] = (byte)g; t[i * 4 + 2] = (byte)r; t[i * 4 + 3] = (byte)a;
        }
    }

    private static int Mix(int a, int b, int w) => ((64 - w) * a + w * b + 32) >> 6;
}
