using System.Text;
namespace DotGrep;

enum K : byte { Ranges, Split, Look, Match }
struct Trans { public byte Lo, Hi; public int Next; }
sealed class NState { public K Kind; public Look Look; public int Next; public int[] Alts = []; public Trans[] T = []; }

/// Thompson NFA over UTF-8 bytes. '\n' never appears in a transition, so matches cannot span lines.
sealed class Nfa
{
    public readonly List<NState> S = new();
    public readonly bool Reverse;
    public int Start;
    public bool HasLook, HasWord;
    public readonly byte[] ClassOf = new byte[256];
    public byte[] Rep = [];

    public Nfa(Node root, bool reverse)
    {
        Reverse = reverse;
        int m = New(new NState { Kind = K.Match });
        Start = C(root, m);
        BuildClasses();
    }

    int New(NState s)
    {
        if (S.Count > 300_000) throw new RegexError("compiled regex is too big");
        S.Add(s);
        return S.Count - 1;
    }

    int C(Node n, int next)
    {
        switch (n)
        {
            case CharNode c:
                if (c.Fold)
                {
                    var set = new CharSet();
                    foreach (var (l, h) in Unicode.Orbit(c.Cp)) set.Add(l, h);
                    return Class(set.Normalize(), next);
                }
                Span<byte> u = stackalloc byte[4];
                int len = new Rune(c.Cp).EncodeToUtf8(u);
                for (int k = 0; k < len; k++)
                {
                    byte b = Reverse ? u[k] : u[len - 1 - k];
                    next = New(new NState { T = [new Trans { Lo = b, Hi = b, Next = next }] });
                }
                return next;
            case ClassNode c: return Class(c.Set, next);
            case CatNode c:
                if (Reverse) foreach (var x in c.Items) next = C(x, next);
                else for (int k = c.Items.Count - 1; k >= 0; k--) next = C(c.Items[k], next);
                return next;
            case AltNode a:
                var alts = new int[a.Items.Count];
                for (int k = 0; k < alts.Length; k++) alts[k] = C(a.Items[k], next);
                return New(new NState { Kind = K.Split, Alts = alts });
            case LookNode l:
                HasLook = true;
                if (l.Kind > Look.EndLine) HasWord = true;
                return New(new NState { Kind = K.Look, Look = l.Kind, Next = next });
            case RepeatNode r:
                if (r.Max < 0)
                {
                    int loop = New(new NState { Kind = K.Split });
                    int body = C(r.Child, loop);
                    S[loop].Alts = r.Greedy ? [body, next] : [next, body];
                    next = loop;
                }
                else
                {
                    int exit = next;
                    for (int k = r.Min; k < r.Max; k++)
                    {
                        int body = C(r.Child, next);
                        next = New(new NState { Kind = K.Split, Alts = r.Greedy ? [body, exit] : [exit, body] });
                    }
                }
                for (int k = 0; k < r.Min; k++) next = C(r.Child, next);
                return next;
        }
        throw new InvalidOperationException();
    }

    int Class(CharSet set, int next)
    {
        var seqs = new List<(byte Lo, byte Hi)[]>();
        foreach (var (lo, hi) in set.R) Utf8Ranges(lo, hi, seqs);
        if (Reverse) foreach (var q in seqs) Array.Reverse(q);
        return Trie(seqs, 0, seqs.Count, 0, next, new Dictionary<string, int>());
    }

    // Shares suffixes so \w compiles to a few hundred states rather than thousands.
    int Trie(List<(byte Lo, byte Hi)[]> q, int from, int to, int depth, int next, Dictionary<string, int> memo)
    {
        if (Reverse && depth == 0) q.Sort((a, b) => { int k = 0; while (k < a.Length && k < b.Length) { int c = a[k].CompareTo(b[k]); if (c != 0) return c; k++; } return a.Length - b.Length; });
        var ts = new List<Trans>();
        for (int k = from; k < to;)
        {
            var key = q[k][depth];
            int e = k;
            while (e < to && q[e][depth] == key && q[e].Length > depth + 1 == q[k].Length > depth + 1) e++;
            int target = q[k].Length == depth + 1 ? next : Trie(q, k, e, depth + 1, next, memo);
            if (ts.Count > 0 && ts[^1].Next == target && ts[^1].Hi + 1 == key.Lo) ts[^1] = new Trans { Lo = ts[^1].Lo, Hi = key.Hi, Next = target };
            else ts.Add(new Trans { Lo = key.Lo, Hi = key.Hi, Next = target });
            k = e;
        }
        var sb = new StringBuilder();
        foreach (var t in ts) sb.Append((char)(t.Lo << 8 | t.Hi)).Append((char)(t.Next >> 16)).Append((char)(t.Next & 0xFFFF));
        string ks = sb.ToString();
        if (!memo.TryGetValue(ks, out int id)) memo[ks] = id = New(new NState { T = ts.ToArray() });
        return id;
    }

    static void Utf8Ranges(int lo, int hi, List<(byte, byte)[]> o)
    {
        if (lo > hi) return;
        if (lo <= 0xDFFF && hi >= 0xD800) { Utf8Ranges(lo, 0xD7FF, o); Utf8Ranges(0xE000, hi, o); return; }
        foreach (int m in (ReadOnlySpan<int>)[0x7F, 0x7FF, 0xFFFF])
            if (lo <= m && m < hi) { Utf8Ranges(lo, m, o); Utf8Ranges(m + 1, hi, o); return; }
        if (hi <= 0x7F) { o.Add([((byte)lo, (byte)hi)]); return; }
        for (int i = 1; i < 4; i++)
        {
            int m = (1 << (6 * i)) - 1;
            if ((lo & ~m) != (hi & ~m))
            {
                if ((lo & m) != 0) { Utf8Ranges(lo, lo | m, o); Utf8Ranges((lo | m) + 1, hi, o); return; }
                if ((hi & m) != m) { Utf8Ranges(lo, (hi & ~m) - 1, o); Utf8Ranges(hi & ~m, hi, o); return; }
            }
        }
        Span<byte> a = stackalloc byte[4], b = stackalloc byte[4];
        int n = new Rune(lo).EncodeToUtf8(a);
        new Rune(hi).EncodeToUtf8(b);
        var r = new (byte, byte)[n];
        for (int i = 0; i < n; i++) r[i] = (a[i], b[i]);
        o.Add(r);
    }

    // Bytes no transition can tell apart share a DFA column.
    void BuildClasses()
    {
        var cut = new bool[257];
        void Mark(int lo, int hi) { cut[lo] = true; cut[hi + 1] = true; }
        Mark('\n', '\n');
        foreach (var s in S) foreach (var t in s.T) Mark(t.Lo, t.Hi);
        if (HasWord) { Mark('0', '9'); Mark('A', 'Z'); Mark('_', '_'); Mark('a', 'z'); cut[128] = true; }
        var rep = new List<byte>();
        for (int b = 0; b < 256; b++)
        {
            if (b == 0 || cut[b]) rep.Add((byte)b);
            ClassOf[b] = (byte)(rep.Count - 1);
        }
        Rep = rep.ToArray();
    }

    // 0 = line boundary, 1 = non-word, 2 = word, 3 = invalid UTF-8 (where negated assertions never hold)
    public static bool Holds(Look k, int before, int after) => k switch
    {
        Look.StartLine => before == 0,
        Look.EndLine => after == 0,
        Look.WordB => (before == 2) != (after == 2),
        Look.NotWordB => (before == 2) == (after == 2) && before != 3 && after != 3,
        Look.StartHalf => before < 2,
        Look.EndHalf => after < 2,
        Look.StartWord => before != 2 && after == 2,
        _ => before == 2 && after != 2,
    };
}
