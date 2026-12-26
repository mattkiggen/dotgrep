namespace DotGrep;

enum Look : byte { StartLine, EndLine, WordB, NotWordB, StartHalf, EndHalf, StartWord, EndWord }

abstract class Node { }
sealed class CharNode(int cp, bool fold) : Node { public readonly int Cp = cp; public readonly bool Fold = fold; }
sealed class ClassNode(CharSet set) : Node { public readonly CharSet Set = set; }
sealed class CatNode(List<Node> items) : Node { public readonly List<Node> Items = items; }
sealed class AltNode(List<Node> items) : Node { public readonly List<Node> Items = items; }
sealed class RepeatNode(Node child, int min, int max, bool greedy) : Node
{ public readonly Node Child = child; public readonly int Min = min, Max = max; public readonly bool Greedy = greedy; }
sealed class LookNode(Look kind) : Node { public readonly Look Kind = kind; }

sealed class RegexError(string m) : Exception(m);

/// Sorted, non-overlapping code point ranges.
sealed class CharSet
{
    public List<(int Lo, int Hi)> R = new();
    public void Add(int lo, int hi) => R.Add((lo, hi));
    public void Add(CharSet o) => R.AddRange(o.R);

    public CharSet Normalize()
    {
        R.Sort();
        var o = new List<(int Lo, int Hi)>(R.Count);
        foreach (var r in R)
        {
            if (o.Count > 0 && r.Lo <= o[^1].Hi + 1) { if (r.Hi > o[^1].Hi) o[^1] = (o[^1].Lo, r.Hi); }
            else o.Add(r);
        }
        R = o;
        return this;
    }

    public CharSet Negate()
    {
        Normalize();
        var o = new CharSet();
        int next = 0;
        foreach (var (lo, hi) in R) { if (lo > next) o.Add(next, lo - 1); next = hi + 1; }
        if (next <= 0x10FFFF) o.Add(next, 0x10FFFF);
        return o;
    }

    public CharSet Without(int cp)
    {
        var o = new CharSet();
        foreach (var (lo, hi) in R)
        {
            if (cp < lo || cp > hi) { o.Add(lo, hi); continue; }
            if (lo < cp) o.Add(lo, cp - 1);
            if (cp < hi) o.Add(cp + 1, hi);
        }
        return o;
    }

    public CharSet Folded()
    {
        var o = new CharSet();
        o.Add(this);
        foreach (var (lo, hi) in R)
        {
            for (int c = lo; c <= Math.Min(hi, 0x7F); c++) o.R.AddRange(Unicode.Orbit(c));
            if (hi > 0x7F) Unicode.FoldRange(Math.Max(lo, 0x80), hi, o);
        }
        return o.Normalize();
    }

    public long Count { get { long n = 0; foreach (var (l, h) in R) n += h - l + 1; return n; } }
}
