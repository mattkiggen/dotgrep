using System.Globalization;
using System.Text;
namespace DotGrep;

static class Unicode
{
    static CharSet From(ReadOnlySpan<int> t)
    {
        var s = new CharSet();
        for (int i = 0; i < t.Length; i += 2) s.Add(t[i], t[i + 1]);
        return s;
    }
    public static CharSet Word() => From(UnicodeTables.Word);
    public static CharSet Digit() => From(UnicodeTables.Digit);
    public static CharSet Space() => From([9, 13, 32, 32, 0x85, 0x85, 0xA0, 0xA0, 0x1680, 0x1680, 0x2000, 0x200A,
        0x2028, 0x2029, 0x202F, 0x202F, 0x205F, 0x205F, 0x3000, 0x3000]);

    public static bool IsWord(int cp)
    {
        if (cp < 128) return char.IsAsciiLetterOrDigit((char)cp) || cp == '_';
        var t = UnicodeTables.Word;
        int lo = 0, hi = t.Length / 2 - 1;
        while (lo <= hi)
        {
            int m = (lo + hi) >> 1;
            if (cp < t[m * 2]) hi = m - 1; else if (cp > t[m * 2 + 1]) lo = m + 1; else return true;
        }
        return false;
    }

    // Case orbits for non-ASCII characters, only built when a pattern needs them.
    static Dictionary<int, List<int>>? orbits;
    static int Key(int c) => Rune.IsValid(c) ? Rune.ToLowerInvariant(Rune.ToUpperInvariant(new Rune(c))).Value : c;
    static Dictionary<int, List<int>> Orbits()
    {
        if (orbits != null) return orbits;
        var d = new Dictionary<int, List<int>>();
        for (int c = 0x41; c < 0x1EA00; c++)
        {
            if (c == 0x3400) c = 0xA000;
            if (c == 0xAC00) c = 0xE000;
            int k = Key(c);
            if (c == 0x130 || c == 0x131) continue; // dotted/dotless i do not fold simply
            if (c == 0x1E9E) k = 0xDF;              // capital sharp s
            if (c == 0x212A) k = 'k';
            if (c == 0x212B) k = 0xE5;
            if (c == 0x2126) k = 0x3C9;
            if (k == c) continue;
            if (!d.TryGetValue(k, out var l)) d[k] = l = [k];
            l.Add(c);
        }
        var o = new Dictionary<int, List<int>>();
        foreach (var l in d.Values) foreach (int c in l) o[c] = l;
        return orbits = o;
    }

    public static IEnumerable<(int, int)> Orbit(int c)
    {
        if (c < 128)
        {
            if (char.IsAsciiLetter((char)c))
            {
                int l = c | 0x20;
                yield return (l, l);
                yield return (l - 32, l - 32);
                if (l == 'k') yield return (0x212A, 0x212A);
                if (l == 's') yield return (0x17F, 0x17F);
            }
            else yield return (c, c);
        }
        else if (Orbits().TryGetValue(c, out var l)) foreach (int x in l) yield return (x, x);
        else yield return (c, c);
    }

    public static void FoldRange(int lo, int hi, CharSet into)
    {
        foreach (var (c, l) in Orbits())
            if (c >= lo && c <= hi) foreach (int x in l) into.Add(x, x);
    }

    public static CharSet Property(string name)
    {
        string n = name.Replace("_", "").Replace(" ", "").Replace("-", "").ToLowerInvariant();
        if (n.StartsWith("gc=")) n = n[3..];
        if (n is "any") { var a = new CharSet(); a.Add(0, 0x10FFFF); return a; }
        if (n is "ascii") { var a = new CharSet(); a.Add(0, 0x7F); return a; }
        if (n is "whitespace") return Space();
        n = n switch
        {
            "letter" => "l", "uppercaseletter" or "uppercase" or "upper" => "lu", "lowercaseletter" or "lowercase" or "lower" => "ll",
            "titlecaseletter" => "lt", "modifierletter" => "lm", "otherletter" => "lo", "mark" => "m", "number" => "n",
            "decimalnumber" or "digit" => "nd", "punctuation" or "punct" => "p", "symbol" => "s", "separator" => "z",
            "other" => "c", "control" or "cntrl" => "cc", "currencysymbol" => "sc", "mathsymbol" => "sm", _ => n
        };
        // Same order as the UnicodeCategory enum.
        string[] codes = ["lu", "ll", "lt", "lm", "lo", "mn", "mc", "me", "nd", "nl", "no", "zs", "zl", "zp", "cc", "cf",
            "cs", "co", "pc", "pd", "ps", "pe", "pi", "pf", "po", "sm", "sc", "sk", "so", "cn"];
        uint want = 0;
        for (int i = 0; i < codes.Length; i++) if (codes[i] == n || (n.Length == 1 && codes[i][0] == n[0])) want |= 1u << i;
        if (want == 0) throw new RegexError($"unsupported Unicode property: {name}");
        var s = new CharSet();
        int start = -1;
        for (int c = 0; c <= 0x110000; c++)
        {
            bool ok = c < 0x110000 && (want >> (int)CharUnicodeInfo.GetUnicodeCategory(c) & 1) != 0;
            if (ok && start < 0) start = c;
            else if (!ok && start >= 0) { s.Add(start, c - 1); start = -1; }
        }
        return s;
    }
}
