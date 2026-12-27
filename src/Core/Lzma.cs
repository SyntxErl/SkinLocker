namespace BmsSkins.Core;

/// <summary>Decoder for the raw LZMA streams inside BMS model files. Can stop early to read just the header.</summary>
public static class Lzma
{
    public static byte[] Decode(ReadOnlySpan<byte> props, byte[] input, int start, int size)
    {
        int d = props[0];
        if (d >= 225) throw new InvalidDataException("Bad LZMA properties.");
        int lc = d % 9, lp = d / 9 % 5, pb = d / 45;
        var o = new byte[size];
        var rc = new Range(input, start);
        var lit = Probs(0x300 << (lc + lp));
        ushort[] isMatch = Probs(192), isRep = Probs(12), isRepG0 = Probs(12), isRepG1 = Probs(12), isRepG2 = Probs(12), isRep0Long = Probs(192);
        var posSlot = Probs(4 * 64); var posSpec = Probs(128); var align = Probs(16);
        Len len = new(), rep = new();
        int state = 0, r0 = 0, r1 = 0, r2 = 0, r3 = 0, n = 0;
        while (n < size)
        {
            int ps = n & ((1 << pb) - 1);
            if (rc.Bit(isMatch, state * 16 + ps) == 0)
            {
                int prev = n > 0 ? o[n - 1] : 0;
                int b = 0x300 * (((n & ((1 << lp) - 1)) << lc) + (prev >> (8 - lc))), sym = 1;
                if (state >= 7)
                {
                    int m = o[n - r0 - 1];
                    while (sym < 0x100)
                    {
                        int mb = m >> 7 & 1; m <<= 1;
                        int bit = rc.Bit(lit, b + ((1 + mb) << 8) + sym);
                        sym = sym << 1 | bit;
                        if (mb != bit) break;
                    }
                }
                while (sym < 0x100) sym = sym << 1 | rc.Bit(lit, b + sym);
                o[n++] = (byte)sym;
                state = state < 4 ? 0 : state < 10 ? state - 3 : state - 6;
                continue;
            }
            int l;
            if (rc.Bit(isRep, state) != 0)
            {
                if (rc.Bit(isRepG0, state) == 0)
                {
                    if (rc.Bit(isRep0Long, state * 16 + ps) == 0)
                    {
                        state = state < 7 ? 9 : 11;
                        Check(r0, n);
                        o[n] = o[n - r0 - 1]; n++;
                        continue;
                    }
                }
                else
                {
                    int dist;
                    if (rc.Bit(isRepG1, state) == 0) dist = r1;
                    else
                    {
                        if (rc.Bit(isRepG2, state) == 0) dist = r2;
                        else { dist = r3; r3 = r2; }
                        r2 = r1;
                    }
                    r1 = r0; r0 = dist;
                }
                l = rep.Decode(rc, ps);
                state = state < 7 ? 8 : 11;
            }
            else
            {
                r3 = r2; r2 = r1; r1 = r0;
                l = len.Decode(rc, ps);
                state = state < 7 ? 7 : 10;
                int slot = rc.Tree(posSlot, Math.Min(l, 3) * 64, 6);
                if (slot < 4) r0 = slot;
                else
                {
                    int direct = (slot >> 1) - 1;
                    uint dist = (uint)(2 | slot & 1) << direct;
                    if (slot < 14) dist += (uint)rc.Reverse(posSpec, (int)dist - slot, direct);
                    else dist += (rc.Direct(direct - 4) << 4) + (uint)rc.Reverse(align, 0, 4);
                    if (dist == 0xFFFFFFFF) break;
                    r0 = (int)dist;
                }
            }
            Check(r0, n);
            for (l += 2; l > 0 && n < size; l--, n++) o[n] = o[n - r0 - 1];
        }
        return o;
    }

    private static void Check(int dist, int n)
    {
        if (dist < 0 || dist >= n) throw new InvalidDataException("Damaged model file.");
    }

    private static ushort[] Probs(int n) { var p = new ushort[n]; Array.Fill(p, (ushort)1024); return p; }

    private sealed class Len
    {
        private readonly ushort[] _choice = Probs(2), _low = Probs(128), _mid = Probs(128), _high = Probs(256);
        public int Decode(Range rc, int ps) =>
            rc.Bit(_choice, 0) == 0 ? rc.Tree(_low, ps * 8, 3)
            : rc.Bit(_choice, 1) == 0 ? 8 + rc.Tree(_mid, ps * 8, 3)
            : 16 + rc.Tree(_high, 0, 8);
    }

    private sealed class Range
    {
        private readonly byte[] _in; private int _pos; private uint _range = 0xFFFFFFFF, _code;
        public Range(byte[] input, int start) { _in = input; _pos = start + 1; for (int i = 0; i < 4; i++) _code = _code << 8 | Next(); }
        private byte Next() => _pos < _in.Length ? _in[_pos++] : throw new InvalidDataException("Model file ends too early.");
        private void Normalize() { if (_range < 1u << 24) { _range <<= 8; _code = _code << 8 | Next(); } }
        public int Bit(ushort[] p, int i)
        {
            uint bound = (_range >> 11) * p[i]; int bit;
            if (_code < bound) { _range = bound; p[i] += (ushort)(2048 - p[i] >> 5); bit = 0; }
            else { _range -= bound; _code -= bound; p[i] -= (ushort)(p[i] >> 5); bit = 1; }
            Normalize(); return bit;
        }
        public uint Direct(int bits)
        {
            uint r = 0;
            while (bits-- > 0) { _range >>= 1; uint b = _code >= _range ? 1u : 0; if (b != 0) _code -= _range; Normalize(); r = r << 1 | b; }
            return r;
        }
        public int Tree(ushort[] p, int off, int bits) { int m = 1; for (int i = 0; i < bits; i++) m = m << 1 | Bit(p, off + m); return m - (1 << bits); }
        public int Reverse(ushort[] p, int off, int bits) { int m = 1, s = 0; for (int i = 0; i < bits; i++) { int b = Bit(p, off + m); m = m << 1 | b; s |= b << i; } return s; }
    }
}
