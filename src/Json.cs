using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Text;
using System.Text.Unicode;
namespace DotGrep;

/// Totals in the shape ripgrep reports them, per file and for the whole run.
struct Stats
{
    public long Ticks, Searches, WithMatch, Searched, Printed, Lines, Matches;

    public void Add(in Stats s)
    {
        Ticks += s.Ticks; Searches += s.Searches; WithMatch += s.WithMatch; Searched += s.Searched;
        Printed += s.Printed; Lines += s.Lines; Matches += s.Matches;
    }
}

/// Writes JSON Lines messages in ripgrep's --json format.
static class Json
{
    static readonly SearchValues<byte> Special = SearchValues.Create([.. Enumerable.Range(0, 32).Select(i => (byte)i), (byte)'"', (byte)'\\']);

    /// {"text":"..."}, or {"bytes":"<base64>"} when the data is not valid UTF-8.
    public static void Data(OutBuf to, ReadOnlySpan<byte> s)
    {
        if (!Utf8.IsValid(s))
        {
            to.Add("{\"bytes\":\""u8);
            Span<byte> t = stackalloc byte[4096];
            while (s.Length > 0)
            {
                var part = s[..Math.Min(s.Length, 3072)]; // a multiple of 3, so only the last part is padded
                Base64.EncodeToUtf8(part, t, out _, out int n);
                to.Add(t[..n]);
                s = s[part.Length..];
            }
            to.Add("\"}"u8);
            return;
        }
        to.Add("{\"text\":\""u8);
        for (int k; (k = s.IndexOfAny(Special)) >= 0; s = s[(k + 1)..])
        {
            to.Add(s[..k]);
            byte c = s[k];
            switch (c)
            {
                case (byte)'"': to.Add("\\\""u8); break;
                case (byte)'\\': to.Add("\\\\"u8); break;
                case (byte)'\n': to.Add("\\n"u8); break;
                case (byte)'\r': to.Add("\\r"u8); break;
                case (byte)'\t': to.Add("\\t"u8); break;
                case (byte)'\b': to.Add("\\b"u8); break;
                case (byte)'\f': to.Add("\\f"u8); break;
                default: to.Add("\\u00"u8); to.Add("0123456789abcdef"u8[c >> 4]); to.Add("0123456789abcdef"u8[c & 15]); break;
            }
        }
        to.Add(s);
        to.Add("\"}"u8);
    }

    static string Elapsed(long ticks)
    {
        long ns = (long)Stopwatch.GetElapsedTime(0, ticks).TotalNanoseconds;
        return $"{{\"secs\":{ns / 1_000_000_000},\"nanos\":{ns % 1_000_000_000},\"human\":\"{ns / 1e9:F6}s\"}}";
    }

    static string Text(in Stats s) =>
        $"{{\"elapsed\":{Elapsed(s.Ticks)},\"searches\":{s.Searches},\"searches_with_match\":{s.WithMatch},\"bytes_searched\":{s.Searched}," +
        $"\"bytes_printed\":{s.Printed},\"matched_lines\":{s.Lines},\"matches\":{s.Matches}}}";

    public static void Begin(OutBuf to, ReadOnlySpan<byte> name)
    {
        to.Add("{\"type\":\"begin\",\"data\":{\"path\":"u8);
        Data(to, name);
        to.Add("}}\n"u8);
    }

    public static void End(OutBuf to, ReadOnlySpan<byte> name, long nul, in Stats s)
    {
        to.Add("{\"type\":\"end\",\"data\":{\"path\":"u8);
        Data(to, name);
        to.Add(",\"binary_offset\":"u8);
        if (nul < 0) to.Add("null"u8); else to.Num(nul);
        to.Add(Encoding.UTF8.GetBytes($",\"stats\":{Text(s)}}}}}\n"));
    }

    public static void Summary(in Stats s, long total) => Native.WriteAll(1, Encoding.UTF8.GetBytes(
        $"{{\"data\":{{\"elapsed_total\":{Elapsed(total)},\"stats\":{Text(s)}}},\"type\":\"summary\"}}\n"));
}

sealed unsafe partial class Searcher
{
    // State of the file being reported.
    byte* origin, last, counted;    // start of data, end of data without any newline we added, position `line` refers to
    long line;
    Stats stats;

    void SearchJson(byte* p, nint len, ReadOnlySpan<byte> name, bool walked)
    {
        long began = Stopwatch.GetTimestamp();
        nint nul = o.Text ? -1 : IndexOfNul(p, p + len), dirty = nul < 0 ? len : Clean(p, nul);
        if (nul >= 0)
        {
            // Like ripgrep: files found by recursion end at the NUL, in named files NULs become line breaks.
            if (walked) len = dirty;
            else NulsToNewlines(p + nul, p + len);
        }
        origin = counted = p; last = p + len; line = 1;
        stats = new Stats { Searches = 1, Searched = len };
        if (len > 0 && p[len - 1] != '\n') p[len++] = (byte)'\n';
        byte* end = p + len, cur = p, printed = p;
        int left = 0, mark = Out.Len;
        bool held = false;

        while (stats.Lines < o.Max && Next(cur, end, out byte* ls, out byte* le))
        {
            if (stats.Lines == 0) Json.Begin(Out, name);
            for (; left > 0 && printed < ls; left--) printed = JsonLine(printed, Matcher.Eol(printed, end), false, name);
            byte* b = ls;
            for (int k = 0; k < o.Before && b > printed; k++) b = Bol(printed, b - 1);
            while (b < ls) b = JsonLine(b, Matcher.Eol(b, end), false, name);
            cur = printed = JsonLine(ls, le, true, name);
            left = o.After;
            stats.Lines++;
            if (o.Quiet) Out.Len = mark;
            else if (Out.Len > (walked ? 1 << 25 : 1 << 20))
            {
                // Too big to buffer whole: keep other files out until this one is finished.
                if (!held) { sink.Hold(); held = true; }
                stats.Printed += Out.Len - mark;
                sink.Flush(Out);
                mark = 0;
            }
        }
        if (stats.Lines > 0)
        {
            bool limit = stats.Lines >= o.Max;
            if (limit)
            {
                stats.Searched = (cur < last ? cur : last) - p;
                if (dirty >= cur - p) nul = -1; // stopped before reading that far
            }
            for (; left > 0 && printed < end; left--)
            {
                byte* e = Matcher.Eol(printed, end);
                bool match = limit && m!.IsMatch(printed, e) != o.Invert;   // ripgrep still labels matches past the -m limit
                printed = JsonLine(printed, e, match, name);
                if (match) stats.Lines++;
            }
            stats.WithMatch = 1;
            stats.Printed += Out.Len - mark;
            sink.Matched = true;
        }
        stats.Ticks = Stopwatch.GetTimestamp() - began;
        if (o.Quiet) { Out.Len = mark; stats.Printed = 0; }
        else if (stats.Lines > 0) Json.End(Out, name, nul, stats);
        sink.Count(stats);
        if (held) { sink.Flush(Out); sink.Release(); }
        Flush();
    }

    static void NulsToNewlines(byte* p, byte* end)
    {
        while (p < end)
        {
            int n = (int)Math.Min(end - p, 1 << 30);
            new Span<byte>(p, n).Replace((byte)0, (byte)'\n');
            p += n;
        }
    }

    // ---- Large files split across threads: see Chunks --------------------------------------------------

    /// Formats a chunk's matches into Out. Runs in parallel, once the chunk's first line number is known.
    void FormatChunk(List<(nint S, nint E)> hits, byte* start, byte* fileStart, long firstLine, ReadOnlySpan<byte> name)
    {
        origin = fileStart; counted = start; line = firstLine;
        stats = default;
        foreach (var (s, e) in hits)
        {
            JsonLine(buf + s, buf + e, true, name);
            if (o.Quiet) Out.Len = 0;
        }
    }

    /// Called in chunk order, just before the chunk's output is written.
    void AddChunk(Shared sh, int hits, ReadOnlySpan<byte> name)
    {
        if (sh.Hits == 0 && hits > 0 && !o.Quiet)
        {
            var b = new OutBuf();
            Json.Begin(b, name);
            Native.WriteAll(1, b.Span);
            stats.Printed = b.Len;
        }
        stats.Printed += Out.Len;
        stats.Lines = hits;
        sh.Stats.Add(stats);
    }

    void EndSplit(Shared sh, ReadOnlySpan<byte> name, long ticks)
    {
        sh.Stats.Add(new Stats { Ticks = ticks, Searches = 1, WithMatch = sh.Hits > 0 ? 1 : 0, Searched = sh.Size - sh.Bom });
        if (sh.Hits > 0 && !o.Quiet) { Json.End(Out, name, sh.Nul < 0 ? -1 : sh.Nul - sh.Bom, sh.Stats); sink.Flush(Out); }
        sink.Count(sh.Stats);
    }

    /// Returns the start of the next line.
    byte* JsonLine(byte* ls, byte* le, bool match, ReadOnlySpan<byte> name)
    {
        byte* stop = le < last ? le + 1 : last; // the final newline may be ours
        Out.Add(match ? "{\"type\":\"match\",\"data\":{\"path\":"u8 : "{\"type\":\"context\",\"data\":{\"path\":"u8);
        Json.Data(Out, name);
        Out.Add(",\"lines\":"u8);
        Json.Data(Out, new ReadOnlySpan<byte>(ls, (int)(stop - ls)));
        Out.Add(",\"line_number\":"u8);
        if (nums) { line += CountLines(counted, ls); counted = ls; Out.Num(line); }
        else Out.Add("null"u8);
        Out.Add(",\"absolute_offset\":"u8);
        Out.Num(ls - origin);
        Out.Add(",\"submatches\":["u8);
        if (match != o.Invert)
        {
            byte* at = ls, prev = null;
            bool any = false;
            while (m!.Span(ls, le, at, out byte* s, out byte* e) && s < stop)
            {
                at = s == e ? e + 1 : e;
                if (s == e && s == prev) continue; // an empty match touching the previous one does not count
                prev = e;
                if (any) Out.Add((byte)',');
                any = true;
                Out.Add("{\"match\":"u8);
                Json.Data(Out, new ReadOnlySpan<byte>(s, (int)(e - s)));
                Out.Add(",\"start\":"u8);
                Out.Num(s - ls);
                Out.Add(",\"end\":"u8);
                Out.Num(e - ls);
                Out.Add((byte)'}');
                if (match) stats.Matches++;
            }
        }
        else if (match && o.Quiet) stats.Matches++;  // ripgrep counts inverted lines as matches only with -q
        Out.Add("]}}\n"u8);
        return le + 1;
    }
}
