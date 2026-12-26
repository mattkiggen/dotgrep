namespace DotGrep;

/// The immutable compiled pattern, shared by all threads.
sealed class Pattern
{
    public readonly Node Root;
    public readonly Nfa Nfa;
    public readonly LiteralPlan Plan;
    Nfa? reverse;
    public Nfa Reverse { get { lock (this) return reverse ??= new Nfa(Root, true); } }
    public readonly LiteralFinder? Finder;   // immutable, so threads share it
    public Pattern(Node root) { Root = root; Nfa = new Nfa(root, false); Plan = LiteralPlan.Build(root); if (Plan.Lits != null) Finder = LiteralFinder.Create(Plan); }
}

/// Per-thread matching state. Every buffer passed in starts at a line start and ends with '\n'.
sealed unsafe class Matcher(Pattern pat)
{
    readonly LiteralFinder? lits = pat.Finder;
    readonly bool pure = pat.Plan.Pure;
    Dfa? line, fwd, rev;
    PikeVm? pike;
    long candidates, scanned;
    bool useless;       // prefilter hits so often that the plain DFA is faster

    public static byte* Eol(byte* p, byte* end)
    {
        while (end - p > int.MaxValue)
        {
            int k = new ReadOnlySpan<byte>(p, 1 << 30).IndexOf((byte)'\n');
            if (k >= 0) return p + k;
            p += 1 << 30;
        }
        return p + new ReadOnlySpan<byte>(p, (int)(end - p)).IndexOf((byte)'\n');
    }

    static byte* Bol(byte* lo, byte* p)
    {
        while (p - lo > 1 << 30)
        {
            int k = new ReadOnlySpan<byte>(p - (1 << 30), 1 << 30).LastIndexOf((byte)'\n');
            if (k >= 0) return p - (1 << 30) + k + 1;
            p -= 1 << 30;
        }
        return lo + new ReadOnlySpan<byte>(lo, (int)(p - lo)).LastIndexOf((byte)'\n') + 1;
    }

    /// Next matching line at or after p. [ls, le) excludes the newline.
    public bool Next(byte* p, byte* end, out byte* ls, out byte* le)
    {
        ls = le = null;
        if (lits != null && !useless)
        {
            while (p < end)
            {
                byte* h = lits.Find(p, end);
                if (h == null) return false;
                ls = Bol(p, h); le = Eol(h, end);
                if (pure) return true;
                if (IsMatch(ls, le)) return true;
                candidates++; scanned += le + 1 - p;
                p = le + 1;
                if (candidates > 256 && scanned / candidates < 96) { useless = true; break; }
            }
            if (!useless) return false;
        }
        var d = line ??= new Dfa(pat.Nfa, false, false);
        while (p < end)
        {
            byte* stop = Block(d, p, end, out bool clean);
            if (clean) { p = stop; continue; }
            byte* m = d.Earliest(p, stop, out bool quit);
            if (m == null) { p = stop; continue; }
            ls = Bol(p, m); le = Eol(m, end);
            if (!quit || Pike.Find(ls, le, ls, out _, out _)) return true;
            p = le + 1;
        }
        return false;
    }

    byte* dirtyEnd, dirtyStart;

    /// Must be called when the buffer contents change.
    public void Reset() => dirtyStart = dirtyEnd = null;

    // Picks the next run of lines to scan, first trying to prove up to 16 KiB match-free using four streams at once.
    byte* Block(Dfa d, byte* p, byte* end, out bool clean)
    {
        clean = false;
        if (p >= dirtyStart && p < dirtyEnd) return dirtyEnd;
        int Q = (int)Math.Min(1 << 12, (end - p) / 5);
        if (Q < 256) return end;
        byte* a = p, b = Eol(p + Q, end) + 1;
        if (b >= end) return end;
        byte* c = Eol(b + Q < end ? b + Q : end - 1, end) + 1;
        if (c >= end) return end;
        byte* e = Eol(c + Q < end ? c + Q : end - 1, end) + 1;
        if (e >= end) return end;
        byte* z = Eol(e + Q < end ? e + Q : end - 1, end) + 1;
        nint n = Math.Min(Math.Min((nint)(b - a), (nint)(c - b)), Math.Min((nint)(e - c), (nint)(z - e)));
        clean = d.NoneMatch4(a, b, c, e, n) && Tail(d, a, n, b) && Tail(d, b, n, c) && Tail(d, c, n, e) && Tail(d, e, n, z);
        if (!clean) { dirtyStart = p; dirtyEnd = z; }
        return z;
    }

    // The streams differ in length; finish one from the start of the line the interleaved scan stopped in.
    static bool Tail(Dfa d, byte* s, nint n, byte* e)
    {
        byte* q = Bol(s, s + n);
        return q >= e || d.Earliest(q, e, out _) == null;
    }

    PikeVm Pike => pike ??= new PikeVm(pat.Nfa);

    public bool IsMatch(byte* ls, byte* le)
    {
        var d = line ??= new Dfa(pat.Nfa, false, false);
        byte* m = d.Earliest(ls, le + 1, out bool quit);
        return quit ? Pike.Find(ls, le, ls, out _, out _) : m != null;
    }

    /// Exact bounds of the next match within a line. *le must be '\n'.
    public bool Span(byte* ls, byte* le, byte* from, out byte* ms, out byte* me)
    {
        ms = me = null;
        if (from > le) return false;
        if (pat.Nfa.HasWord && !System.Text.Ascii.IsValid(new ReadOnlySpan<byte>(ls, (int)(le - ls)))) return Pike.Find(ls, le, from, out ms, out me);
        fwd ??= new Dfa(pat.Nfa, true, false);
        rev ??= new Dfa(pat.Reverse, false, true);
        byte prev = from == ls ? (byte)'\n' : from[-1];
        me = fwd.MatchEnd(from, le + 1, prev);
        if (me == null) return false;
        ms = rev.MatchStart(from, me, prev);
        return ms != null;
    }
}
