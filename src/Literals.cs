using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Text;
namespace DotGrep;

/// Finds a small set of literals, one of which must appear in any matching line.
sealed class LiteralPlan
{
    const int MaxLits = 1000;
    public List<byte[]>? Lits;
    public bool Ci;     // literals are lower-case, compare ASCII case-insensitively
    public bool Pure;   // a literal hit *is* a match, no regex verification needed

    bool impure, sawFold, sawExactLetter;

    public static LiteralPlan Build(Node root)
    {
        var p = new LiteralPlan();
        p.Scan(root);
        p.Ci = p.sawFold;
        if (p.sawFold && p.sawExactLetter) p.impure = true;
        var (exact, best) = p.Extract(root);
        if (exact != null && exact.TrueForAll(x => x.Length > 0) && !p.impure) { p.Lits = exact; p.Pure = true; }
        else
        {
            p.Lits = Better(exact, best);
            if (p.Lits != null && p.Lits.Exists(x => x.Length < 2)) p.Lits = null;
        }
        if (p.Lits != null)
        {
            // A literal containing another one is redundant for "does this line match".
            var l = p.Lits.OrderBy(x => x.Length).ToList();
            var keep = new List<byte[]>();
            if (l.Count > 100) keep = l; // quadratic, and only an optimisation
            else foreach (var x in l) if (!keep.Exists(k => x.AsSpan().IndexOf(k) >= 0)) keep.Add(x);
            p.Lits = keep;
            if (keep.Count > 1 && (keep.Count > MaxLits || keep[0].Length < 2)) { p.Lits = null; p.Pure = false; }
        }
        return p;
    }

    void Scan(Node n)
    {
        switch (n)
        {
            case CharNode c when c.Cp < 128 && char.IsAsciiLetter((char)c.Cp): if (c.Fold) sawFold = true; else sawExactLetter = true; break;
            case ClassNode: sawExactLetter = true; break;
            case LookNode: impure = true; break;
            case CatNode c: c.Items.ForEach(Scan); break;
            case AltNode a: a.Items.ForEach(Scan); break;
            case RepeatNode r: Scan(r.Child); break;
        }
    }

    static int Score(List<byte[]>? s)
    {
        if (s == null || s.Count == 0) return int.MinValue;
        int min = s.Min(x => x.Length);
        return min == 0 ? int.MinValue : Math.Min(min, 8) * 10 - 8 * BitOperations.Log2((uint)s.Count) - (min == 1 ? 100 : 0);
    }
    static List<byte[]>? Better(List<byte[]>? a, List<byte[]>? b)
    {
        int sa = Score(a), sb = Score(b);
        return sa == int.MinValue && sb == int.MinValue ? null : sa >= sb ? a : b;
    }

    byte[] Enc(int cp)
    {
        if (Ci && cp < 128) cp = char.ToLowerInvariant((char)cp);
        Span<byte> b = stackalloc byte[4];
        return b[..new Rune(cp).EncodeToUtf8(b)].ToArray();
    }

    (List<byte[]>? Exact, List<byte[]>? Best) Extract(Node n)
    {
        switch (n)
        {
            case CharNode c:
                // 'k' and 's' also fold to multi-byte characters (Kelvin sign, long s): treat as a break.
                if (c.Fold && (c.Cp | 0x20) is 'k' or 's' && c.Cp < 128) return (null, null);
                if (c.Fold && c.Cp >= 128) return (Unicode.Orbit(c.Cp).Select(x => Enc(x.Item1)).ToList(), null);
                return ([Enc(c.Cp)], null);
            case ClassNode c:
                if (c.Set.Count is 0 or > 10) return (null, null);
                var l = new List<byte[]>();
                foreach (var (lo, hi) in c.Set.R) for (int x = lo; x <= hi; x++)
                { var e = Enc(x); if (!l.Exists(y => y.AsSpan().SequenceEqual(e))) l.Add(e); }
                return (l, null);
            case LookNode: return ([[]], null);
            case AltNode a:
                List<byte[]>? ex = new(), req = new();
                foreach (var x in a.Items)
                {
                    var (e, b) = Extract(x);
                    if (e == null || (ex != null && ex.Count + e.Count > MaxLits)) ex = null; else ex?.AddRange(e);
                    var bb = Better(e, b);
                    if (bb == null || (req != null && req.Count + bb.Count > MaxLits)) req = null; else req?.AddRange(bb);
                }
                return (ex, req);
            case RepeatNode r:
                if (r.Min == 0) return (null, null);
                var (re, rb) = Extract(r.Child);
                if (r.Min == r.Max && r.Min <= 16) return Cat(Enumerable.Repeat(r.Child, r.Min));
                return (null, Better(re, rb));
            case CatNode c: return Cat(c.Items);
        }
        return (null, null);
    }

    (List<byte[]>?, List<byte[]>?) Cat(IEnumerable<Node> items)
    {
        List<byte[]> cur = [[]];
        List<byte[]>? best = null;
        bool lost = false;
        foreach (var x in items)
        {
            var (e, b) = Extract(x);
            if (e != null && cur.Count * e.Count <= 64)
            {
                var o = new List<byte[]>(cur.Count * e.Count);
                foreach (var l in cur) foreach (var r in e) o.Add([.. l, .. r]);
                cur = o;
                continue;
            }
            best = Better(best, cur);
            lost = true;
            if (e != null) cur = e;
            else { best = Better(best, b); cur = [[]]; }
        }
        return lost ? (null, Better(best, cur)) : (cur, null);
    }
}

interface IFlag { static abstract bool On { get; } }
readonly struct Yes : IFlag { public static bool On => true; }
readonly struct No : IFlag { public static bool On => false; }

/// SIMD literal search. Callers guarantee at least 64 readable bytes past `end`.
sealed unsafe class LiteralFinder
{
    readonly byte[][] lits;
    readonly bool ci;
    readonly int len, i1, i2;
    readonly byte* needle;
    readonly bool teddy;
    readonly Vector128<byte>[] lo = new Vector128<byte>[3], hi = new Vector128<byte>[3];
    readonly int fp;                         // fingerprint length
    readonly byte[][][] buckets = new byte[8][][];

    // Most common bytes in prose and source code first; anything absent is considered rare.
    const string Common = " etaoinsrlcdupmhfg_\t\n.,()-=;*/bTESvyCAIONRLwDP\"k0x1:>PMUFBGH2><'#{}3Vj4685z[]97&|KWqXY+";
    static int Rarity(byte b) { int k = Common.IndexOf((char)b); return k < 0 ? 200 : k; }

    static bool Letter(byte b) => b is >= (byte)'a' and <= (byte)'z';

    public LiteralFinder(List<byte[]> l, bool ci)
    {
        lits = l.ToArray();
        this.ci = ci;
        if (lits.Length == 1)
        {
            var n = lits[0];
            len = n.Length;
            needle = (byte*)NativeMemory.Alloc((nuint)len + 16);
            n.CopyTo(new Span<byte>(needle, len));
            for (int k = 1; k < len; k++) if (Rarity(n[k]) > Rarity(n[i1])) i1 = k;
            i2 = i1 == 0 ? len - 1 : 0;
            for (int k = 0; k < len; k++) if (k != i1 && n[k] != n[i1] && Rarity(n[k]) > Rarity(n[i2])) i2 = k;
            return;
        }
        teddy = true;
        fp = Math.Min(3, lits.Min(x => x.Length));
        var order = lits.OrderBy(x => Encoding.Latin1.GetString(x), StringComparer.Ordinal).ToArray();
        var g = new List<byte[]>[8];
        for (int b = 0; b < 8; b++) g[b] = new();
        for (int k = 0; k < order.Length; k++) g[order.Length <= 8 ? k : k * 8 / order.Length].Add(order[k]);
        Span<byte> tl = stackalloc byte[16], th = stackalloc byte[16];
        for (int p = 0; p < fp; p++)
        {
            tl.Clear(); th.Clear();
            for (int b = 0; b < 8; b++) foreach (var x in g[b])
            {
                byte c = x[p];
                tl[c & 15] |= (byte)(1 << b); th[c >> 4] |= (byte)(1 << b);
                if (ci && Letter(c)) th[(c - 32) >> 4] |= (byte)(1 << b);
            }
            lo[p] = Vector128.Create<byte>(tl); hi[p] = Vector128.Create<byte>(th);
        }
        for (int b = 0; b < 8; b++) buckets[b] = g[b].ToArray();
    }

    /// Null if no available strategy beats running the DFA over everything.
    public static LiteralFinder? Create(LiteralPlan p)
    {
        // A shared, unusual prefix is cheaper to look for than the whole set; the regex then confirms each hit.
        if (p.Lits!.Count > 8)
        {
            var a = p.Lits[0];
            int n = p.Lits.Min(x => x.AsSpan().CommonPrefixLength(a));
            if (n >= 2 && a.Take(n).Max(Rarity) >= 50) { p.Pure = false; return new LiteralFinder([a[..n]], p.Ci); }
        }
        var f = new LiteralFinder(p.Lits!, p.Ci);
        if (!f.teddy || f.FalseHits() < 0.02) return f;
        int min = p.Lits!.Min(x => x.Length);
        if (min >= 4) { f.BuildSampler(min); return f; }
        return p.Lits!.Count <= 64 ? f : null;
    }

    /// Rough chance that a position in ordinary text passes the Teddy masks without being a match.
    double FalseHits()
    {
        double norm = 0, total = 0;
        double W(int b) => 1.0 / (Rarity((byte)b) + 8);
        for (int b = 0; b < 256; b++) norm += W(b);
        for (int k = 0; k < 8; k++)
        {
            if (buckets[k].Length == 0) continue;
            double all = 1;
            for (int p = 0; p < fp; p++)
            {
                double s = 0;
                for (int b = 0; b < 256; b++) if ((lo[p].GetElement(b & 15) & hi[p].GetElement(b >> 4) & 1 << k) != 0) s += W(b);
                all *= s / norm;
            }
            total += all;
        }
        return total;
    }

    // ---- Block sampling, for large sets ----
    // Any occurrence of a literal of length >= min fully contains a 3-byte block starting at some multiple of
    // stride = min - 2. Checking only those positions needs one table lookup every few bytes, all independent.

    int stride;
    byte[]? sampled;                    // nonzero if some literal contains a block with this hash
    int[] first = [], entries = [];     // per hash: linked (literal, offset, next) triples

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Hash(uint x, uint fold) => ((x | fold) << 8) * 0x9E3779B1u >> 16;

    void BuildSampler(int min)
    {
        stride = min - 2;
        sampled = new byte[1 << 16];
        first = new int[1 << 16];
        first.AsSpan().Fill(-1);
        uint fold = ci ? 0x202020u : 0;
        var e = new List<int>();
        for (int l = 0; l < lits.Length; l++)
            for (int at = 0; at < stride; at++) // the sampled position nearest the start is always within one stride
            {
                var x = lits[l];
                uint h = Hash((uint)(x[at] | x[at + 1] << 8 | x[at + 2] << 16), fold);
                sampled[h] = 1;
                e.Add(l); e.Add(at); e.Add(first[h]);
                first[h] = e.Count - 3;
            }
        entries = e.ToArray();
    }

    byte* Sample(byte* p, byte* end)
    {
        uint fold = ci ? 0x202020u : 0;
        nint k = stride;
        fixed (byte* t = sampled)
        {
            byte* q = p;
            while (q < end)
            {
                if (end - q > 4 * k)
                {
                    if ((t[Hash(*(uint*)q, fold)] | t[Hash(*(uint*)(q + k), fold)] | t[Hash(*(uint*)(q + 2 * k), fold)] | t[Hash(*(uint*)(q + 3 * k), fold)]) == 0) { q += 4 * k; continue; }
                }
                for (int i = 0; i < 4 && q < end; i++, q += k)
                {
                    uint h = Hash(*(uint*)q, fold);
                    if (t[h] == 0) continue;
                    for (int e = first[h]; e >= 0; e = entries[e + 2])
                    {
                        var x = lits[entries[e]];
                        byte* s = q - entries[e + 1];
                        if (s >= p && x.Length <= end - s) fixed (byte* xp = x) if (Same(s, xp, x.Length, ci)) return s;
                    }
                }
            }
        }
        return null;
    }

    // One set bit per matching lane; Lane converts the bit position back to a byte index.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Mask(Vector128<byte> v) => AdvSimd.IsSupported
        ? AdvSimd.ShiftRightLogicalNarrowingLower(v.AsUInt16(), 4).AsUInt64().ToScalar() & 0x8888888888888888
        : v.ExtractMostSignificantBits();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Lane(ulong m) => AdvSimd.IsSupported ? BitOperations.TrailingZeroCount(m) >> 2 : BitOperations.TrailingZeroCount(m);

    public byte* Find(byte* p, byte* end) => sampled != null ? Sample(p, end) : teddy ? Teddy(p, end) : ci ? Pair<Yes>(p, end) : len == 1 ? One(p, end) : Pair<No>(p, end);

    byte* One(byte* p, byte* end)
    {
        while (p < end)
        {
            int n = (int)Math.Min(end - p, 1 << 30), k = new ReadOnlySpan<byte>(p, n).IndexOf(*needle);
            if (k >= 0) return p + k;
            p += n;
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool Same(byte* a, byte* lit, int n, bool fold)
    {
        if (!fold) return new ReadOnlySpan<byte>(a, n).SequenceEqual(new ReadOnlySpan<byte>(lit, n));
        for (int k = 0; k < n; k++)
        {
            byte c = a[k];
            if (c is >= (byte)'A' and <= (byte)'Z') c |= 0x20;
            if (c != lit[k]) return false;
        }
        return true;
    }

    byte* Pair<F>(byte* p, byte* end) where F : struct, IFlag
    {
        byte* last = end - len; // last valid start
        var n1 = Vector128.Create(needle[i1]); var n2 = Vector128.Create(needle[i2]);
        var f1 = Vector128.Create((byte)(Letter(needle[i1]) ? 0x20 : 0)); var f2 = Vector128.Create((byte)(Letter(needle[i2]) ? 0x20 : 0));
        int a = i1, b = i2;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector128<byte> At(byte* q)
        {
            var x = Vector128.Load(q + a); var y = Vector128.Load(q + b);
            if (F.On) { x |= f1; y |= f2; }
            return Vector128.Equals(x, n1) & Vector128.Equals(y, n2);
        }

        while (p <= last)
        {
            // Overreads stay within the 64 bytes of padding because each block starts at or before `last`.
            if (last - p >= 64)
            {
                var e0 = At(p); var e1 = At(p + 16); var e2 = At(p + 32); var e3 = At(p + 48);
                if (((e0 | e1) | (e2 | e3)) == Vector128<byte>.Zero) { p += 64; continue; }
                byte* r;
                if ((r = Check(e0, p, last, F.On)) != null || (r = Check(e1, p + 16, last, F.On)) != null ||
                    (r = Check(e2, p + 32, last, F.On)) != null || (r = Check(e3, p + 48, last, F.On)) != null) return r;
                p += 64;
            }
            else
            {
                byte* r = Check(At(p), p, last, F.On);
                if (r != null) return r;
                p += 16;
            }
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    byte* Check(Vector128<byte> e, byte* p, byte* last, bool fold)
    {
        for (ulong m = Mask(e); m != 0; m &= m - 1)
        {
            byte* q = p + Lane(m);
            if (q > last) return null;
            if (Same(q, needle, len, fold)) return q;
        }
        return null;
    }

    byte* Teddy(byte* p, byte* end)
    {
        var l0 = lo[0]; var h0 = hi[0]; var l1 = lo[1]; var h1 = hi[1]; var l2 = lo[2]; var h2 = hi[2];
        var nib = Vector128.Create((byte)15);
        bool three = fp == 3;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Vector128<byte> At(byte* q)
        {
            var a = Vector128.Load(q); var b = Vector128.Load(q + 1);
            var r = Vector128.ShuffleNative(l0, a & nib) & Vector128.ShuffleNative(h0, a >>> 4)
                  & Vector128.ShuffleNative(l1, b & nib) & Vector128.ShuffleNative(h1, b >>> 4);
            if (three) { var c = Vector128.Load(q + 2); r &= Vector128.ShuffleNative(l2, c & nib) & Vector128.ShuffleNative(h2, c >>> 4); }
            return r;
        }

        while (p < end)
        {
            if (end - p >= 32)
            {
                var r0 = At(p); var r1 = At(p + 16);
                if ((r0 | r1) == Vector128<byte>.Zero) { p += 32; continue; }
                byte* h = Hits(r0, p, end);
                if (h == null) h = Hits(r1, p + 16, end);
                if (h != null) return h;
                p += 32;
            }
            else
            {
                byte* h = Hits(At(p), p, end);
                if (h != null) return h;
                p += 16;
            }
        }
        return null;
    }

    byte* Hits(Vector128<byte> r, byte* p, byte* end)
    {
        for (ulong m = Mask(~Vector128.Equals(r, Vector128<byte>.Zero)); m != 0; m &= m - 1)
        {
            int k = Lane(m);
            byte* q = p + k;
            for (uint bits = r.GetElement(k); bits != 0; bits &= bits - 1)
                foreach (var x in buckets[BitOperations.TrailingZeroCount(bits)])
                    if (x.Length <= end - q) fixed (byte* xp = x) if (Same(q, xp, x.Length, ci)) return q;
        }
        return null;
    }
}
