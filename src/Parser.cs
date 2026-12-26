namespace DotGrep;

/// Recursive-descent parser for the Rust-regex dialect ripgrep uses (minus captures, which are parsed but not tracked).
sealed class Parser
{
    readonly int[] s;
    int i;
    bool fold, dotAll;
    int depth;

    Parser(string p, bool fold)
    {
        var l = new List<int>();
        foreach (var r in p.EnumerateRunes()) l.Add(r.Value);
        s = l.ToArray();
        this.fold = fold;
    }

    public static Node Parse(string p, bool fold)
    {
        var ps = new Parser(p, fold);
        var n = ps.Alt();
        if (ps.i < ps.s.Length) throw new RegexError("unopened group: unexpected ')'");
        return n;
    }

    public static Node Literal(string p, bool fold)
    {
        var l = new List<Node>();
        foreach (var r in p.EnumerateRunes()) l.Add(MakeChar(r.Value, fold));
        return new CatNode(l);
    }

    static Node MakeChar(int c, bool fold)
    {
        if (c == '\n') throw new RegexError("the literal \"\\n\" is not allowed in a regex (multiline search is not supported)");
        return new CharNode(c, fold);
    }

    bool More => i < s.Length;
    bool Eat(char c) { if (More && s[i] == c) { i++; return true; } return false; }
    int Take(string err) => More ? s[i++] : throw new RegexError(err);

    Node Alt()
    {
        if (++depth > 200) throw new RegexError("pattern nested too deeply");
        bool sf = fold, sd = dotAll;
        var alts = new List<Node> { Cat() };
        while (Eat('|')) alts.Add(Cat());
        fold = sf; dotAll = sd;
        depth--;
        return alts.Count == 1 ? alts[0] : new AltNode(alts);
    }

    Node Cat()
    {
        var items = new List<Node>();
        while (More && s[i] != '|' && s[i] != ')')
        {
            var a = Atom();
            if (a == null) continue; // bare flag group
            while (More && s[i] is '*' or '+' or '?' or '{')
            {
                int min, max;
                switch (s[i++])
                {
                    case '*': (min, max) = (0, -1); break;
                    case '+': (min, max) = (1, -1); break;
                    case '?': (min, max) = (0, 1); break;
                    default: Counts(out min, out max); break;
                }
                a = new RepeatNode(a, min, max, !Eat('?'));
            }
            items.Add(a);
        }
        return items.Count == 1 ? items[0] : new CatNode(items);
    }

    void Counts(out int min, out int max)
    {
        const string err = "invalid repetition: expected {n}, {n,} or {n,m}";
        int Num()
        {
            int st = i; long v = 0;
            while (More && s[i] is >= '0' and <= '9') { v = v * 10 + s[i++] - '0'; if (v > 1000) throw new RegexError("repetition count too large (max 1000)"); }
            return i == st ? -1 : (int)v;
        }
        min = Num(); max = min;
        if (Eat(',')) max = Num();
        if (min < 0 && max >= 0) min = 0;
        if (min < 0 || !Eat('}') || (max >= 0 && max < min)) throw new RegexError(err);
    }

    Node? Atom()
    {
        int c = s[i++];
        switch (c)
        {
            case '(': return Group();
            case '[': return new ClassNode(Class());
            case '.':
                var any = new CharSet(); any.Add(0, 0x10FFFF); return new ClassNode(any.Without('\n'));
            case '^': return new LookNode(Look.StartLine);
            case '$': return new LookNode(Look.EndLine);
            case '*' or '+' or '?' or '{': throw new RegexError("repetition operator missing expression");
            case '\\': return Escape();
            default: return MakeChar(c, fold);
        }
    }

    Node? Group()
    {
        Node n;
        if (Eat('?'))
        {
            if (Eat('P') || (More && s[i] == '<'))
            {
                if (!Eat('<')) throw new RegexError("invalid group syntax");
                if (More && s[i] is '=' or '!') throw new RegexError("look-around is not supported");
                while (Take("unclosed group name") != '>') { }
            }
            else
            {
                if (More && s[i] is '=' or '!') throw new RegexError("look-around is not supported");
                bool on = true, of = fold, od = dotAll;
                while (true)
                {
                    int f = Take("unclosed group");
                    if (f == '-') on = false;
                    else if (f == 'i') fold = on;
                    else if (f == 's') dotAll = on;
                    else if (f is 'm' or 'u' && on) { }
                    else if (f == ')') return null; // applies to the rest of the enclosing group
                    else if (f == ':') break;
                    else throw new RegexError($"unsupported flag '{(char)f}'");
                }
                n = Alt();
                (fold, dotAll) = (of, od);
                if (!Eat(')')) throw new RegexError("unclosed group");
                return n;
            }
        }
        n = Alt();
        if (!Eat(')')) throw new RegexError("unclosed group");
        return n;
    }

    Node Escape()
    {
        int c = Take("incomplete escape sequence");
        switch (c)
        {
            case 'b':
                if (More && s[i] == '{')
                {
                    int e = Array.IndexOf(s, '}', i);
                    if (e > 0)
                    {
                        string name = string.Concat(s[(i + 1)..e].Select(x => (char)x));
                        Look? k = name switch { "start" => Look.StartWord, "end" => Look.EndWord, "start-half" => Look.StartHalf, "end-half" => Look.EndHalf, _ => null };
                        if (k is Look kk) { i = e + 1; return new LookNode(kk); }
                    }
                }
                return new LookNode(Look.WordB);
            case 'B': return new LookNode(Look.NotWordB);
            case '<': return new LookNode(Look.StartWord);
            case '>': return new LookNode(Look.EndWord);
            case 'A' or 'z': throw new RegexError($"\\{(char)c} is not supported; use ^ or $");
        }
        var cls = ClassEscape(c);
        return cls != null ? new ClassNode(cls.Normalize().Without('\n')) : MakeChar(CharEscape(c), fold);
    }

    CharSet? ClassEscape(int c)
    {
        switch (c)
        {
            case 'd': return Unicode.Digit();
            case 'D': return Unicode.Digit().Negate();
            case 'w': return Unicode.Word();
            case 'W': return Unicode.Word().Negate();
            case 's': return Unicode.Space();
            case 'S': return Unicode.Space().Negate();
            case 'p' or 'P':
                string name;
                if (Eat('{')) { int st = i; while (Take("unclosed property") != '}') { } name = string.Concat(s[st..(i - 1)].Select(x => (char)x)); }
                else name = ((char)Take("incomplete property")).ToString();
                bool neg = c == 'P';
                if (name.StartsWith('^')) { neg = !neg; name = name[1..]; }
                var p = Unicode.Property(name);
                if (fold) p = p.Folded();
                return neg ? p.Negate() : p;
        }
        return null;
    }

    int CharEscape(int c)
    {
        switch (c)
        {
            case 'n': return '\n';
            case 't': return '\t';
            case 'r': return '\r';
            case 'f': return '\f';
            case 'v': return '\v';
            case 'a': return 7;
            case 'x' or 'u' or 'U':
                int len = c == 'x' ? 2 : c == 'u' ? 4 : 8;
                bool br = Eat('{');
                long v = 0; int n = 0;
                while (br ? !Eat('}') : n < len)
                {
                    int d = Take("incomplete hex escape");
                    if (d > 127 || !char.IsAsciiHexDigit((char)d)) throw new RegexError("invalid hex escape");
                    v = v * 16 + Convert.ToInt32(((char)d).ToString(), 16); n++;
                    if (v > 0x10FFFF) throw new RegexError("hex escape out of range");
                }
                if (n == 0 || v is >= 0xD800 and <= 0xDFFF) throw new RegexError("invalid hex escape");
                return (int)v;
        }
        if (c < 128 && !char.IsAsciiLetterOrDigit((char)c)) return c;
        throw new RegexError($"unrecognized escape sequence \\{char.ConvertFromUtf32(c)}");
    }

    CharSet Class()
    {
        if (++depth > 200) throw new RegexError("pattern nested too deeply");
        const string open = "unclosed character class";
        bool neg = Eat('^');
        var set = new CharSet();
        bool first = true;
        while (true)
        {
            int c = Take(open);
            if (c == ']' && !first) break;
            first = false;
            if (c == '[')
            {
                if (More && s[i] == ':' && Posix(set)) continue;
                set.Add(Class());
                continue;
            }
            if (More && s[i] == c && c is '&' or '-' or '~' && i + 1 < s.Length && s[i + 1] != ']')
                if (More && s[i] == c) throw new RegexError("class set operations (&&, --, ~~) are not supported");
            if (c == '\\')
            {
                c = Take(open);
                var e = ClassEscape(c);
                if (e != null) { set.Add(e); continue; }
                c = CharEscape(c);
            }
            int hi = c;
            if (i + 1 < s.Length && s[i] == '-' && s[i + 1] != ']')
            {
                i++;
                hi = Take(open);
                if (hi == '\\') hi = CharEscape(Take(open));
                if (hi < c) throw new RegexError("invalid character class range");
            }
            set.Add(c, hi);
        }
        depth--;
        set.Normalize();
        if (fold) set = set.Folded();
        if (neg) set = set.Negate();
        return set.Without('\n');
    }

    bool Posix(CharSet set)
    {
        int e = i + 1;
        while (e < s.Length && s[e] != ':') e++;
        if (e + 1 >= s.Length || s[e + 1] != ']') return false;
        string name = string.Concat(s[(i + 1)..e].Select(x => (char)x));
        bool neg = name.StartsWith('^');
        if (neg) name = name[1..];
        Func<char, bool>? f = name switch
        {
            "alpha" => char.IsAsciiLetter, "digit" => char.IsAsciiDigit, "alnum" => char.IsAsciiLetterOrDigit,
            "upper" => char.IsAsciiLetterUpper, "lower" => char.IsAsciiLetterLower, "xdigit" => char.IsAsciiHexDigit,
            "space" => x => x is ' ' or (>= '\t' and <= '\r'), "blank" => x => x is ' ' or '\t',
            "punct" => x => x is > ' ' and < (char)127 && !char.IsAsciiLetterOrDigit(x),
            "word" => x => char.IsAsciiLetterOrDigit(x) || x == '_', "cntrl" => x => x < 32 || x == 127,
            "print" => x => x is >= ' ' and < (char)127, "graph" => x => x is > ' ' and < (char)127, "ascii" => x => x < 128,
            _ => null
        };
        if (f == null) throw new RegexError($"unknown POSIX class [:{name}:]");
        var p = new CharSet();
        for (int c = 0; c < 128; c++) if (f((char)c)) p.Add(c, c);
        set.Add(neg ? p.Negate() : p);
        i = e + 2;
        return true;
    }
}
