using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
namespace DotGrep;

/// Lazily determinised automaton. A match is reported on the transition *after* its last byte, which lets
/// look-arounds ($, \b) see one byte ahead; every buffer ends in '\n', so that byte always exists.
sealed unsafe class Dfa
{
    public const int Unknown = -1, Dead = -2, DeadMatch = -3, Quit = -4;
    const int MatchBase = int.MinValue;   // match transitions are MatchBase + nextState
    const int MatchLimit = -(1 << 30);
    const int MaxCells = 1 << 22;

    sealed class Cmp : IEqualityComparer<int[]>
    {
        public bool Equals(int[]? a, int[]? b) => a.AsSpan().SequenceEqual(b);
        public int GetHashCode(int[] a) { ulong h = 14695981039346656037; foreach (int x in a) h = (h ^ (uint)x) * 1099511628211; return (int)(h ^ h >> 32); }
    }

    readonly Nfa nfa;
    readonly bool ordered, anchored;
    readonly int shift;
    readonly byte* cls;
    int* trans;
    int cap;
    readonly List<int[]> states = new();        // [0] = prevKind | stopped << 2, rest = NFA kernel
    readonly Dictionary<int[], int> index = new(new Cmp());
    readonly int[] starts = [-1, -1, -1];
    readonly int[] seen, seenNext;
    int gen, flushes;
    readonly int[] live, kernel, stack;
    int nLive, nKernel;

    /// ordered: leftmost-first semantics (needed for exact spans). Otherwise states are plain sets, which stay smaller.
    public Dfa(Nfa nfa, bool ordered, bool anchored)
    {
        this.nfa = nfa; this.ordered = ordered; this.anchored = anchored;
        while (1 << shift < nfa.Rep.Length) shift++;
        cls = (byte*)NativeMemory.Alloc(256);
        nfa.ClassOf.CopyTo(new Span<byte>(cls, 256));
        int n = nfa.S.Count, alts = 0;
        foreach (var s in nfa.S) alts += s.Alts.Length;
        seen = new int[n]; seenNext = new int[n];
        live = new int[n]; kernel = new int[n + 1]; stack = new int[n + alts + 8];
        cap = 64;
        trans = (int*)NativeMemory.Alloc((nuint)(cap << shift), 4);
    }

    int Kind(byte b) => !nfa.HasLook ? 1 : b == '\n' ? 0 : nfa.HasWord && (char.IsAsciiLetterOrDigit((char)b) || b == '_') ? 2 : 1;

    int Intern(int[] key)
    {
        if (index.TryGetValue(key, out int id)) return id;
        if (states.Count << shift >= MaxCells) { states.Clear(); index.Clear(); starts.AsSpan().Fill(-1); flushes++; }
        if (states.Count == cap)
        {
            cap *= 2;
            trans = (int*)NativeMemory.Realloc(trans, (nuint)(cap << shift) * 4);
        }
        id = states.Count << shift;
        states.Add(key);
        index[key] = id;
        new Span<int>(trans + id, 1 << shift).Fill(Unknown);
        return id;
    }

    int StartState(byte prev)
    {
        int k = Kind(prev);
        return starts[k] >= 0 ? starts[k] : starts[k] = Intern(anchored ? [k, nfa.Start] : [k]);
    }

    /// Follows epsilon edges in priority order. Returns true if a match is reached and lower priorities must be cut.
    bool Close(int root, int before, int after, ref bool matched)
    {
        int sp = 0;
        stack[sp++] = root;
        while (sp > 0)
        {
            int id = stack[--sp];
            if (seen[id] == gen) continue;
            seen[id] = gen;
            var s = nfa.S[id];
            switch (s.Kind)
            {
                case K.Match: matched = true; if (ordered) return true; break;
                case K.Ranges: live[nLive++] = id; break;
                case K.Look: if (Nfa.Holds(s.Look, before, after)) stack[sp++] = s.Next; break;
                case K.Split: for (int k = s.Alts.Length - 1; k >= 0; k--) stack[sp++] = s.Alts[k]; break;
            }
        }
        return false;
    }

    int Compute(ref int state, byte b)
    {
        if (b >= 0x80 && nfa.HasWord) return trans[state + cls[b]] = Quit;
        var st = states[state >> shift];
        int prev = st[0] & 3, kind = Kind(b);
        bool stopped = (st[0] & 4) != 0, matched = false, cut = false;
        int before = nfa.Reverse ? kind : prev, after = nfa.Reverse ? prev : kind;
        gen++; nLive = 0; nKernel = 0;
        for (int i = 1; i < st.Length && !cut; i++) cut = Close(st[i], before, after, ref matched);
        if (!cut && !stopped && !anchored) cut = Close(nfa.Start, before, after, ref matched);
        if (cut) stopped = true;
        for (int i = 0; i < nLive; i++)
            foreach (ref readonly var t in nfa.S[live[i]].T.AsSpan())
                if (b >= t.Lo && b <= t.Hi && seenNext[t.Next] != gen) { seenNext[t.Next] = gen; kernel[nKernel++] = t.Next; }

        if (nKernel == 0 && (anchored || stopped)) return trans[state + cls[b]] = matched ? DeadMatch : Dead;
        if (!ordered) Array.Sort(kernel, 0, nKernel);
        var key = new int[nKernel + 1];
        key[0] = kind | (stopped ? 4 : 0);
        Array.Copy(kernel, 0, key, 1, nKernel);
        int f0 = flushes;
        int next = Intern(key);
        if (f0 != flushes) state = Intern(st);   // cache was flushed: re-home the current state
        return trans[state + cls[b]] = matched ? MatchBase + next : next;
    }

    /// Earliest point in [p,end) at which some match is known to have ended, or null. Sets quit if a non-ASCII
    /// byte made Unicode \b undecidable; the result then points at that byte.
    public byte* Earliest(byte* p, byte* end, out bool quit)
    {
        quit = false;
        int s = StartState((byte)'\n');
        int* t = trans;
        byte* c = cls;
        while (true)
        {
            int n = 0;
            while (end - p >= 4)
            {
                if ((n = t[s + c[p[0]]]) < 0) goto special;
                s = n;
                if ((n = t[s + c[p[1]]]) < 0) { p += 1; goto special; }
                s = n;
                if ((n = t[s + c[p[2]]]) < 0) { p += 2; goto special; }
                s = n;
                if ((n = t[s + c[p[3]]]) < 0) { p += 3; goto special; }
                s = n;
                p += 4;
            }
            if (p >= end) return null;
            if ((n = t[s + c[*p]]) >= 0) { s = n; p++; continue; }
        special:
            if (n == Unknown) { int x = s; n = Compute(ref x, *p); t = trans; }    // a copy, so that s can stay in a register
            if (n >= 0) { s = n; p++; continue; }
            if (n == Quit) { quit = true; return p; }
            if (n == Dead) return null;
            return p;
        }
    }

    /// Slow path of NoneMatch4: advances each state by one byte, computing missing transitions. False if a stream
    /// may match or the cache was flushed. Kept out of line so that the loop has enough registers.
    [MethodImpl(MethodImplOptions.NoInlining)]
    bool Step4(ref int s0, ref int s1, ref int s2, ref int s3, byte a, byte b, byte c, byte d)
    {
        int f = flushes;
        int n0 = trans[s0 + cls[a]], n1 = trans[s1 + cls[b]], n2 = trans[s2 + cls[c]], n3 = trans[s3 + cls[d]];
        if (n0 == Unknown) n0 = Compute(ref s0, a);
        if (n1 == Unknown) { if (f != flushes) return false; n1 = Compute(ref s1, b); }   // a flush makes s1 meaningless
        if (n2 == Unknown) { if (f != flushes) return false; n2 = Compute(ref s2, c); }
        if (n3 == Unknown) { if (f != flushes) return false; n3 = Compute(ref s3, d); }
        if (f != flushes || (n0 | n1 | n2 | n3) < 0) return false;
        s0 = n0; s1 = n1; s2 = n2; s3 = n3;
        return true;
    }

    /// Runs over several independent streams at once. A table-driven DFA is limited by load latency, not
    /// throughput, so interleaving streams keeps the core busy. Returns true if no stream can contain a match.
    public bool NoneMatch4(byte* a, byte* b, byte* c4, byte* d, nint n)
    {
        int s0 = StartState((byte)'\n'), s1 = s0, s2 = s0, s3 = s0;
        int* t = trans;
        byte* c = cls;
        for (nint i = 0; i < n; i++)
        {
            int n0 = t[s0 + c[a[i]]], n1 = t[s1 + c[b[i]]], n2 = t[s2 + c[c4[i]]], n3 = t[s3 + c[d[i]]];
            if ((n0 | n1 | n2 | n3) < 0)
            {
                // Copies, because taking the address of s0..s3 would force them out of registers for the whole loop.
                int x0 = s0, x1 = s1, x2 = s2, x3 = s3;
                if (!Step4(ref x0, ref x1, ref x2, ref x3, a[i], b[i], c4[i], d[i])) return false;
                n0 = x0; n1 = x1; n2 = x2; n3 = x3;
                t = trans;
            }
            s0 = n0; s1 = n1; s2 = n2; s3 = n3;
        }
        return true;
    }

    /// End of the preferred match starting the scan at p (forward, ordered), or null.
    public byte* MatchEnd(byte* p, byte* end, byte prev)
    {
        int s = StartState(prev);
        byte* last = null;
        for (; p < end; p++)
        {
            int n = trans[s + cls[*p]];
            if (n == Unknown) n = Compute(ref s, *p);
            if (n >= 0) { s = n; continue; }
            if (n == Dead) break;
            last = p;
            if (n == DeadMatch) break;
            s = n - MatchBase;
        }
        return last;
    }

    /// Leftmost start of a match ending at e, scanning backwards no further than lo (reverse, anchored).
    public byte* MatchStart(byte* lo, byte* e, byte beforeLo)
    {
        int s = StartState(*e);
        byte* best = null;
        for (byte* p = e - 1; ; p--)
        {
            byte b = p >= lo ? *p : beforeLo;
            int n = trans[s + cls[b]];
            if (n == Unknown) n = Compute(ref s, b);
            if (n < 0)
            {
                if (n == Dead) break;
                best = p + 1;
                if (n == DeadMatch) break;
                n -= MatchBase;
            }
            if (p < lo) break;
            s = n;
        }
        return best;
    }
}

/// Direct NFA simulation with full Unicode word-boundary support. Slow; only used for lines where the DFA quits.
sealed unsafe class PikeVm(Nfa nfa)
{
    readonly int[] seen = new int[nfa.S.Count];
    int gen;
    List<(int S, nint St)> cur = new(), next = new();
    readonly Stack<int> stack = new();

    static int Before(byte* ls, byte* p)
    {
        if (p == ls) return 0;
        var ok = System.Text.Rune.DecodeLastFromUtf8(new ReadOnlySpan<byte>(p - Math.Min(4, p - ls), (int)Math.Min(4, p - ls)), out var r, out _);
        if (ok != System.Buffers.OperationStatus.Done) return 3;
        return Unicode.IsWord(r.Value) ? 2 : 1;
    }
    static int After(byte* p, byte* le)
    {
        if (p == le) return 0;
        var ok = System.Text.Rune.DecodeFromUtf8(new ReadOnlySpan<byte>(p, (int)Math.Min(4, le - p)), out var r, out _);
        if (ok != System.Buffers.OperationStatus.Done) return 3;
        return Unicode.IsWord(r.Value) ? 2 : 1;
    }

    public bool Find(byte* ls, byte* le, byte* from, out byte* ms, out byte* me)
    {
        ms = me = null;
        cur.Clear();
        for (byte* p = from; p <= le; p++)
        {
            int before = Before(ls, p), after = After(p, le);
            gen++;
            next.Clear();
            bool cut = false;
            // Threads are closed over epsilon edges here, where both neighbours of p are known.
            foreach (var (s0, st) in cur) if (cut = Close(s0, st, p, le, before, after, ref ms, ref me)) break;
            if (!cut && ms == null) Close(nfa.Start, (nint)p, p, le, before, after, ref ms, ref me);
            (cur, next) = (next, cur);
            if (cur.Count == 0 && ms != null) return true;
        }
        return ms != null;
    }

    bool Close(int root, nint st, byte* p, byte* le, int before, int after, ref byte* ms, ref byte* me)
    {
        stack.Clear();
        stack.Push(root);
        while (stack.TryPop(out int id))
        {
            if (seen[id] == gen) continue;
            seen[id] = gen;
            var s = nfa.S[id];
            switch (s.Kind)
            {
                case K.Match: ms = (byte*)st; me = p; return true;
                case K.Look: if (Nfa.Holds(s.Look, before, after)) stack.Push(s.Next); break;
                case K.Split: for (int k = s.Alts.Length - 1; k >= 0; k--) stack.Push(s.Alts[k]); break;
                case K.Ranges:
                    if (p < le) foreach (var t in s.T) if (*p >= t.Lo && *p <= t.Hi) next.Add((t.Next, st));
                    break;
            }
        }
        return false;
    }
}
