using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
namespace DotGrep;

sealed class OutBuf
{
    byte[] a = new byte[1 << 16];
    public int Len;
    public void Add(ReadOnlySpan<byte> s)
    {
        if (a.Length - Len < s.Length) Array.Resize(ref a, (int)Math.Min(Array.MaxLength, Math.Max(a.Length * 2L, Len + (long)s.Length)));
        s.CopyTo(a.AsSpan(Len));
        Len += s.Length;
    }
    public void Add(byte b) => Add([b]);
    public void Num(long n)
    {
        Span<byte> t = stackalloc byte[20];
        Utf8Formatter.TryFormat(n, t, out int k);
        Add(t[..k]);
    }
    public ReadOnlySpan<byte> Span => a.AsSpan(0, Len);
}

/// Process-wide output and result state.
sealed class Sink(Options o)
{
    public volatile bool Matched, Errored, Stop;
    readonly Lock gate = new();
    bool any;
    readonly bool blocks = o.Mode == Mode.Lines && (o.Heading == true || o.Before + o.After > 0);

    /// Files shown as blocks (headings or context) need a separator, so they are written one at a time.
    public bool Batch => !blocks && !tty;
    readonly bool tty = Native.isatty(1) != 0;

    public void Flush(OutBuf b)
    {
        if (b.Len == 0) return;
        lock (gate)
        {
            if (blocks && any) Native.WriteAll(1, o.Heading == true ? "\n"u8 : o.Color ? "\x1b[0m--\x1b[0m\n"u8 : "--\n"u8);
            any = true;
            Native.WriteAll(1, b.Span);
        }
        b.Len = 0;
    }

    /// Between these calls only the calling thread can write.
    public void Hold() => gate.Enter();
    public void Release() => gate.Exit();

    public Stats Total;
    public void Count(in Stats s) { lock (gate) Total.Add(s); }

    public void Error(string m) { Errored = true; if (!o.NoMessages) lock (gate) Native.Error(m); }
}

/// Searches one file at a time; each worker thread owns one.
sealed unsafe partial class Searcher
{
    const int Pad = 64, First = 1 << 17;
    const long MapAt = 1L << 26;
    readonly Options o;
    readonly Matcher? m;
    readonly Sink sink;
    public readonly OutBuf Out = new();
    byte* buf;
    nint cap;
    readonly bool nums, showName;

    public Searcher(Options o, Pattern? pat, Sink sink, bool showName)
    {
        this.o = o; this.sink = sink; this.showName = showName;
        m = pat != null ? new Matcher(pat) : null;
        nums = o.LineNumbers == true;
        cap = First;
        buf = (byte*)NativeMemory.Alloc((nuint)(cap + Pad));
    }

    void Grow(nint want)
    {
        cap = Math.Max(want, cap * 2);
        buf = (byte*)NativeMemory.Realloc(buf, (nuint)(cap + Pad));
    }

    /// Reads until EOF or n bytes; -1 on error.
    static nint Fill(int fd, byte* p, nint n, bool stream)
    {
        nint got = 0;
        while (got < n)
        {
            nint r = Native.read(fd, p + got, n - got);
            if (r < 0) { if (Marshal.GetLastSystemError() == 4) continue; return -1; }
            got += r;
            if (r == 0 || (!stream && got < n)) break; // a short read on a regular file is EOF
        }
        return got;
    }

    /// Consumes fd. `walked` files (found by recursion) stop at the first NUL; named files report a binary match.
    public void File(int fd, ReadOnlySpan<byte> name, bool walked, bool stream = false)
    {
        nint len = Fill(fd, buf, cap, stream);
        if (len < 0) { Fail(fd, name); return; }
        byte* data = buf;
        nint mapped = 0;
        if (len == cap)
        {
            if (o.Mode is Mode.FilesWith or Mode.Quiet && HeadMatches(len)) { Native.close(fd); sink.Matched = true; if (o.Mode == Mode.Quiet) sink.Stop = true; else { NameLine(name); Flush(); } return; }
            Native.Stat(fd, out int type, out long size);
            bool binary = walked && !o.Text && new ReadOnlySpan<byte>(buf, (int)Math.Min(len, First)).IndexOf((byte)0) >= 0;
            if (binary) { }
            else if (type == Native.S_IFREG && size > (o.Mode is Mode.FilesWith or Mode.Quiet ? First : MapAt) && size > cap)
            {
                // Reserve one page beyond the file so there is always room for a sentinel and SIMD overreads.
                mapped = (nint)((size + 2 * 16384 - 1) & ~16383L);
                byte* r = (byte*)Native.mmap(null, mapped, 3, Native.MAP_PRIVATE | Native.MAP_ANON, -1, 0);
                if ((nint)r == -1 || (nint)Native.mmap(r, (nint)size, 3, Native.MAP_PRIVATE | Native.MAP_FIXED, fd, 0) == -1) { Fail(fd, name); return; }
                data = r; len = (nint)size;
            }
            else
            {
                if (type == Native.S_IFREG && size >= cap) Grow((nint)size + 1);
                while (true)
                {
                    nint n = Fill(fd, buf + len, cap - len, stream);
                    if (n < 0) { Fail(fd, name); return; }
                    len += n;
                    if (len < cap) break;
                    Grow(cap * 2);
                }
                data = buf;
            }
        }
        Native.close(fd);
        Search(data, len, name, walked);
        if (mapped != 0) Native.munmap(data, mapped);
        if (cap > 1 << 25) { NativeMemory.Free(buf); cap = First; buf = (byte*)NativeMemory.Alloc((nuint)(cap + Pad)); }
    }

    /// Lets -l and -q finish without looking past the first buffer of a large file. Only ever a shortcut:
    /// files with a byte order mark or NULs take the normal path.
    bool HeadMatches(nint len)
    {
        var head = new ReadOnlySpan<byte>(buf, (int)Math.Min(len, First));
        int nl = head.LastIndexOf((byte)'\n');
        if (nl < 0 || o.Max == 0 || head[0] >= 0xEF) return false;
        m!.Reset();
        hitValid = false;
        return Next(buf, buf + nl + 1, out _, out _) && head.IndexOf((byte)0) < 0;
    }

    void Flush() { if (Out.Len > 0 && (!sink.Batch || Out.Len > 1 << 16)) sink.Flush(Out); }

    void Fail(int fd, ReadOnlySpan<byte> name)
    {
        string e = Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError());
        Native.close(fd);
        sink.Error($"{Encoding.UTF8.GetString(name)}: {e}");
    }

    void Search(byte* p, nint len, ReadOnlySpan<byte> name, bool walked)
    {
        if (len >= 2 && (p[0] == 0xFF && p[1] == 0xFE || p[0] == 0xFE && p[1] == 0xFF) && len < int.MaxValue)
        {
            var s = (p[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(p + 2, (int)len - 2);
            byte[] u = new byte[Encoding.UTF8.GetMaxByteCount(s.Length) + Pad];
            int n = Encoding.UTF8.GetBytes(s, u);
            fixed (byte* q = u) Lines(q, n, name, walked);
            return;
        }
        if (len >= 3 && p[0] == 0xEF && p[1] == 0xBB && p[2] == 0xBF) { p += 3; len -= 3; }
        Lines(p, len, name, walked);
    }

    // Invert support: the next matching line, so the ones before it can be emitted.
    byte* hitS, hitE;
    bool hitValid;

    bool Next(byte* p, byte* end, out byte* ls, out byte* le)
    {
        if (!o.Invert) return m!.Next(p, end, out ls, out le);
        ls = le = null;
        while (p < end)
        {
            if (!hitValid || hitS < p) { if (!m!.Next(p, end, out hitS, out hitE)) hitS = hitE = end; hitValid = true; }
            if (p < hitS) { ls = p; le = Matcher.Eol(p, end); return true; }
            p = hitE + 1;
        }
        return false;
    }

    static nint IndexOfNul(byte* p, byte* end)
    {
        for (byte* q = p; q < end;)
        {
            int n = (int)Math.Min(end - q, 1 << 30), k = new ReadOnlySpan<byte>(q, n).IndexOf((byte)0);
            if (k >= 0) return (nint)(q - p) + k;
            q += n;
        }
        return -1;
    }

    /// ripgrep reads through a 64 KiB rolling buffer and drops the whole buffer in which the first NUL shows up.
    /// Returns how many bytes it would have searched before that point.
    static nint Clean(byte* p, nint nul)
    {
        nint at = 0, size = 1 << 16;
        while (nul >= at + size)
        {
            int k = new ReadOnlySpan<byte>(p + at, (int)size).LastIndexOf((byte)'\n');
            if (k < 0) size *= 2; else { at += k + 1; size = Math.Max(size, 1 << 16); }
        }
        return at;
    }

    static long CountLines(byte* p, byte* end)
    {
        return CountLines(p, end, out _);
    }

    /// Counts newlines and notices NUL bytes in one pass, using per-lane counters instead of a popcount per vector.
    static long CountLines(byte* p, byte* end, out bool nul)
    {
        long c = 0;
        var nl = Vector128.Create((byte)'\n');
        var low = Vector128<byte>.AllBitsSet;
        while (end - p >= 64)
        {
            var n0 = Vector128<byte>.Zero; var n1 = n0; var n2 = n0; var n3 = n0;
            for (int k = (int)Math.Min((end - p) / 64, 255); k > 0; k--, p += 64)
            {
                var a = Vector128.Load(p); var b = Vector128.Load(p + 16); var d = Vector128.Load(p + 32); var e = Vector128.Load(p + 48);
                n0 -= Vector128.Equals(a, nl); n1 -= Vector128.Equals(b, nl); n2 -= Vector128.Equals(d, nl); n3 -= Vector128.Equals(e, nl);
                low = Vector128.Min(low, Vector128.Min(Vector128.Min(a, b), Vector128.Min(d, e)));
            }
            c += Sum(n0) + Sum(n1) + Sum(n2) + Sum(n3);
        }
        nul = Vector128.EqualsAny(low, Vector128<byte>.Zero);
        for (; p < end; p++) { if (*p == '\n') c++; nul |= *p == 0; }
        return c;
    }

    static long Sum(Vector128<byte> v)
    {
        var (a, b) = Vector128.Widen(v);
        return Vector128.Sum(a) + Vector128.Sum(b);
    }

    void Lines(byte* p, nint len, ReadOnlySpan<byte> name, bool walked)
    {
        m!.Reset();
        hitValid = false;
        if (o.Mode == Mode.Json) { SearchJson(p, len, name, walked); return; }
        nint nul = -1;
        // Cheap look at the head up front so large binaries are skipped; the rest is only checked if something matches.
        if (!o.Text && walked && (nul = IndexOfNul(p, p + Math.Min(len, First))) >= 0) len = Clean(p, nul);
        if (len > 0 && p[len - 1] != '\n') p[len++] = (byte)'\n';
        byte* end = p + len, cur = p;
        long hits = 0;

        if (len > 0 && o.Max > 0 && Next(p, end, out byte* ls, out byte* le))
        {
            if (!o.Text && nul < 0 && (nul = IndexOfNul(p, NulHorizon(p, end, le))) >= 0 && walked)
            {
                end = p + Clean(p, nul);
                if (ls >= end) goto done;
            }
            if (nul >= 0 && walked && o.Mode is Mode.Count) goto done;    // same as ripgrep: binary files are not counted
            if (o.Mode == Mode.Quiet) { sink.Matched = sink.Stop = true; return; }
            if (o.Mode is Mode.FilesWith or Mode.FilesWithout) hits = 1;
            else if (o.Mode == Mode.Count)
                do { hits++; cur = le + 1; } while (hits < o.Max && Next(cur, end, out ls, out le));
            else hits = Print(p, end, ls, le, name, nul, walked);
        }
    done:
        if (o.Mode == Mode.FilesWithout && hits == 0 && walked && !o.Text && nul < 0) nul = IndexOfNul(p, end);
        if (o.Mode == Mode.FilesWithout) { if (hits == 0) { if (!walked || nul < 0) NameLine(name); sink.Matched = true; } }
        else if (hits > 0)
        {
            sink.Matched = true;
            if (o.Mode == Mode.FilesWith) NameLine(name);
            else if (o.Mode == Mode.Count) CountLine(name, hits);
        }
        Flush();
    }

    /// How far a NUL can still affect the output. Modes that stop early need not scan the rest of the file.
    byte* NulHorizon(byte* p, byte* end, byte* le)
    {
        if (o.Mode is Mode.Count || (o.Mode is Mode.Lines && (o.Max == long.MaxValue || o.After > 0))) return end;
        if (o.Mode is Mode.Lines)
            for (long k = 1; k < o.Max; k++) if (!Next(le + 1, end, out _, out le)) return end;
        hitValid = false;
        // Clean() works in buffers of at most 64 KiB or twice the longest line seen.
        nint reach = 2 * (nint)(le - p) + (1 << 16);
        return end - le <= reach ? end : le + reach;
    }

    void CountLine(ReadOnlySpan<byte> name, long hits)
    {
        if (showName) { Name(Out, name); Out.Add((byte)':'); }
        Out.Num(hits);
        Out.Add((byte)'\n');
    }

    long Print(byte* p, byte* end, byte* ls, byte* le, ReadOnlySpan<byte> name, nint nul, bool walked)
    {
        long hits = 0, line = 1;
        byte* counted = p, printed = p;     // everything before `printed` has been emitted or passed over
        bool ctx = o.Before + o.After > 0, first = true, heading = showName && o.Heading == true;
        int afterLeft = 0;
        byte* noteFrom = nul >= 0 && !walked ? p + Clean(p, nul) : end;
        bool more = true;
        while (more)
        {
            if (ls >= noteFrom) break;
            if (first && heading) { Name(Out, name); Out.Add((byte)'\n'); }
            if (ctx)
            {
                After(ref printed, ls, ref afterLeft, ref counted, ref line, name);
                byte* b = ls;
                for (int k = 0; k < o.Before && b > printed; k++) b = Bol(printed, b - 1);
                if (!first && b > printed) Out.Add(o.Color ? "\x1b[0m--\x1b[0m\n"u8 : "--\n"u8);
                while (b < ls) { byte* e = Matcher.Eol(b, end); Emit(Out, b, e, false, name, ref counted, ref line); b = e + 1; }
            }
            first = false;
            Emit(Out, ls, le, true, name, ref counted, ref line);
            printed = le + 1;
            afterLeft = o.After;
            if (++hits >= o.Max) break;
            if (Out.Len > 1 << 20 && sink.Batch) sink.Flush(Out);
            more = Next(le + 1, end, out ls, out le);
        }
        if (ctx && hits > 0) After(ref printed, end, ref afterLeft, ref counted, ref line, name, hits >= o.Max);
        if (nul >= 0 && (!walked || (hits > 0 && hits < o.Max))) BinaryNote(Out, name, nul, walked);
        return !walked && nul >= 0 ? Math.Max(1, hits) : hits;
    }

    void BinaryNote(OutBuf to, ReadOnlySpan<byte> name, long nul, bool walked)
    {
        if (showName) { Name(to, name); to.Add(": "u8); }
        to.Add(walked ? "WARNING: stopped searching binary file after match (found \"\\0\" byte around offset "u8 : "binary file matches (found \"\\0\" byte around offset "u8);
        to.Num(nul);
        to.Add(")\n"u8);
    }

    static byte* Bol(byte* lo, byte* p) => lo + new ReadOnlySpan<byte>(lo, (int)(p - lo)).LastIndexOf((byte)'\n') + 1;

    void After(ref byte* printed, byte* upTo, ref int left, ref byte* counted, ref long line, ReadOnlySpan<byte> name, bool limit = false)
    {
        while (left > 0 && printed < upTo)
        {
            byte* e = Matcher.Eol(printed, upTo);
            Emit(Out, printed, e, limit && m!.IsMatch(printed, e) != o.Invert, name, ref counted, ref line);
            printed = e + 1;
            left--;
        }
    }

    void Name(OutBuf to, ReadOnlySpan<byte> name)
    {
        if (o.Color) { to.Add("\x1b[0m\x1b[35m"u8); to.Add(name); to.Add("\x1b[0m"u8); }
        else to.Add(name);
    }
    public void NameLine(ReadOnlySpan<byte> name) { Name(Out, name); Out.Add((byte)'\n'); }

    void Prefix(OutBuf to, ReadOnlySpan<byte> name, long line, byte sep)
    {
        if (showName && o.Heading != true) { Name(to, name); to.Add(sep); }
        if (nums)
        {
            if (o.Color) to.Add("\x1b[0m\x1b[32m"u8);
            to.Num(line);
            if (o.Color) to.Add("\x1b[0m"u8);
            to.Add(sep);
        }
    }

    void Emit(OutBuf to, byte* ls, byte* le, bool match, ReadOnlySpan<byte> name, ref byte* counted, ref long line)
    {
        if (nums) { line += CountLines(counted, ls); counted = ls; }
        byte sep = (byte)(match ? ':' : '-');
        int len = (int)(le - ls);
        if (match && !o.Invert && (o.Only || o.Color))
        {
            if (!o.Only) Prefix(to, name, line, sep);
            byte* at = ls, shown = ls;
            byte* lastEnd = null;
            bool open = false;      // a highlight is active; adjacent matches share one
            while (m!.Span(ls, le, at, out byte* s, out byte* e))
            {
                if (s == e)
                {
                    // Empty matches count only when not adjacent to the previous match.
                    if (o.Only && s != lastEnd) { Prefix(to, name, line, sep); to.Add((byte)'\n'); }
                    at = e + 1;
                    continue;
                }
                if (o.Only) Prefix(to, name, line, sep);
                else if (s != lastEnd)
                {
                    if (open) to.Add("\x1b[0m"u8);
                    to.Add(new ReadOnlySpan<byte>(shown, (int)(s - shown)));
                    open = false;
                }
                if (o.Color && !open) { to.Add("\x1b[0m\x1b[1m\x1b[31m"u8); open = true; }
                to.Add(new ReadOnlySpan<byte>(s, (int)(e - s)));
                if (o.Only)
                {
                    if (open) to.Add("\x1b[0m"u8);
                    open = false;
                    to.Add((byte)'\n');
                }
                at = shown = lastEnd = e;
            }
            if (open) to.Add("\x1b[0m"u8);
            if (!o.Only) { to.Add(new ReadOnlySpan<byte>(shown, (int)(le - shown))); to.Add((byte)'\n'); }
            return;
        }
        if (o.Only && !match) { Prefix(to, name, line, sep); to.Add(new ReadOnlySpan<byte>(ls, len + 1)); return; }
        Prefix(to, name, line, sep);
        to.Add(new ReadOnlySpan<byte>(ls, len + 1));
    }

    // ---- One large file, many threads -------------------------------------------------------------------

    const int Chunk = 1 << 20;

    public static bool CanSplit(Options o, long size) => size >= 4 * Chunk && o.Before + o.After == 0
        && o.Max == long.MaxValue && o.Mode is Mode.Lines or Mode.Count or Mode.Json;

    sealed class Shared(int fd, long size)
    {
        public readonly int Fd = fd;
        public readonly long Size = size;
        public long NextChunk = -1;
        public long LineTurn, Line = 1, WriteTurn, Hits;
        public long Nul = -1;
        public int Bom;         // bytes to skip at the start; --json offsets do not count them
        public Stats Stats;     // --json only
        public volatile bool Stop;
    }

    /// Splits the file into chunks at line starts. Chunks are searched in any order but numbered and written in sequence.
    public static void Split(Options o, Pattern pat, Sink sink, bool showName, int fd, long size, byte[] name)
    {
        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        var sh = new Shared(fd, size);
        byte* head = stackalloc byte[3];
        if (Native.pread(fd, head, 3, 0) == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) sh.Bom = 3;
        int n = (int)Math.Min(o.Threads, (size + Chunk - 1) / Chunk);
        var ts = new Thread[n - 1];
        for (int i = 0; i < ts.Length; i++)
        {
            ts[i] = new Thread(() => new Searcher(o, pat, sink, showName).Chunks(sh, name), 1 << 20) { IsBackground = true };
            ts[i].Start();
        }
        var self = new Searcher(o, pat, sink, showName);
        self.Chunks(sh, name);
        foreach (var t in ts) t.Join();
        if (sh.Hits > 0) sink.Matched = true;
        if (o.Mode == Mode.Json) self.EndSplit(sh, name, System.Diagnostics.Stopwatch.GetTimestamp() - began);
        if (o.Mode == Mode.Count && sh.Hits > 0) { self.CountLine(name, sh.Hits); sink.Flush(self.Out); }
    }

    static void Await(ref long turn, long mine)
    {
        for (int spin = 0; Volatile.Read(ref turn) != mine; spin++)
            if (spin < 200) Thread.SpinWait(20); else Thread.Sleep(0);
    }

    void Chunks(Shared sh, byte[] name)
    {
        var hits = new List<(nint S, nint E)>();
        long chunks = (sh.Size + Chunk - 1) / Chunk;
        if (cap < Chunk + (1 << 16)) Grow(Chunk + (1 << 16));
        while (!sh.Stop)
        {
            long k = Interlocked.Increment(ref sh.NextChunk);
            if (k >= chunks) return;
            // A chunk owns the lines that start inside it; read one byte earlier to see whether its first byte is one.
            long lo = k * Chunk, from = k == 0 ? 0 : lo - 1, hi = Math.Min(sh.Size, lo + Chunk);
            nint need = (nint)(hi - from), len = 0;
            nint target = Math.Min(cap, (nint)Math.Min(sh.Size - from, need + 4096));
            byte* start, end;
            while (true)
            {
                while (len < target)
                {
                    nint r = Native.pread(sh.Fd, buf + len, target - len, from + len);
                    if (r <= 0) { sink.Error($"{Encoding.UTF8.GetString(name)}: read failed or file changed while searching"); Native._exit(2); }
                    len += r;
                }
                start = k == 0 ? buf : null;
                if (k > 0)
                {
                    int nl = new ReadOnlySpan<byte>(buf, (int)need - 1).IndexOf((byte)'\n');
                    start = nl < 0 ? buf + need : buf + nl + 1;
                    if (nl < 0) { end = start; break; }
                }
                if (from + len == sh.Size && buf[len - 1] != '\n') { buf[len] = (byte)'\n'; end = buf + len + 1; if (hi == sh.Size) break; }
                int tail = new ReadOnlySpan<byte>(buf + need - 1, (int)(len - need) + 1).IndexOf((byte)'\n');
                if (tail >= 0) { end = buf + need + tail; break; }
                if (from + len == sh.Size) { end = buf + len + 1; break; }
                target = (nint)Math.Min(sh.Size - from, len * 2L);
                if (target > cap) Grow(target);
            }
            if (k == 0) start += sh.Bom;

            hits.Clear();
            m!.Reset(); hitValid = false;
            bool anyNul = true;
            long lines = nums ? CountLines(start, end, out anyNul) : 0;
            nint nul = o.Text || !anyNul ? -1 : IndexOfNul(start, end);
            if (o.Mode == Mode.Json)
            {
                last = end > buf + len ? end - 1 : end;
                if (nul >= 0)
                {
                    NulsToNewlines(start + nul, last);
                    if (last < end && last[-1] == '\n') end = last;     // the file's final NUL already ends its last line
                    if (nums) lines = CountLines(start, end);
                }
            }
            byte* p = start;
            while (p < end && Next(p, end, out byte* ls, out byte* le)) { hits.Add(((nint)(ls - buf), (nint)(le - buf))); p = le + 1; }

            Await(ref sh.LineTurn, k);
            long line = sh.Line;
            sh.Line += lines;
            if (nul >= 0 && sh.Nul < 0) sh.Nul = from + (start - buf) + nul;
            long nulAt = sh.Nul;
            Volatile.Write(ref sh.LineTurn, k + 1);

            int show = hits.Count;
            if (nulAt >= 0 && o.Mode == Mode.Lines) { show = 0; while (show < hits.Count && from + hits[show].E <= nulAt) show++; }
            if (o.Mode == Mode.Lines)
            {
                byte* counted = start;
                for (int i = 0; i < show; i++) Emit(Out, buf + hits[i].S, buf + hits[i].E, true, name, ref counted, ref line);
            }
            if (o.Mode == Mode.Json) FormatChunk(hits, start, buf - from + sh.Bom, line, name);
            Await(ref sh.WriteTurn, k);
            if (!sh.Stop)
            {
                if (sh.Hits == 0 && hits.Count > 0 && o.Mode == Mode.Lines && showName && o.Heading == true && show > 0)
                { var h = new OutBuf(); Name(h, name); h.Add((byte)'\n'); Native.WriteAll(1, h.Span); }
                if (o.Mode == Mode.Json) AddChunk(sh, hits.Count, name);
                sh.Hits += hits.Count;
                if (show < hits.Count) { BinaryNote(Out, name, nulAt, false); sh.Stop = true; }
                Native.WriteAll(1, Out.Span);
            }
            Out.Len = 0;
            Volatile.Write(ref sh.WriteTurn, k + 1);
        }
    }
}
