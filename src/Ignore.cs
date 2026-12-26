using System.Diagnostics.CodeAnalysis;
using System.Text;
namespace DotGrep;

static class Glob
{
    /// Matches with gitignore semantics: '*' and '?' stop at '/', '**' as a whole component does not.
    public static bool Match(ReadOnlySpan<byte> p, ReadOnlySpan<byte> s)
    {
        while (p.Length > 0)
        {
            byte c = p[0];
            if (c == '*')
            {
                if (p.Length >= 2 && p[1] == '*')
                {
                    if (p.Length == 2) return true;
                    if (p[2] == '/')
                    {
                        p = p[3..];
                        while (true)
                        {
                            if (Match(p, s)) return true;
                            int k = s.IndexOf((byte)'/');
                            if (k < 0) return false;
                            s = s[(k + 1)..];
                        }
                    }
                }
                while (p.Length > 0 && p[0] == '*') p = p[1..];
                if (p.Length == 0) return s.IndexOf((byte)'/') < 0;
                for (int k = 0; ; k++)
                {
                    if (Match(p, s[k..])) return true;
                    if (k >= s.Length || s[k] == '/') return false;
                }
            }
            if (s.Length == 0) return false;
            if (c == '?')
            {
                if (s[0] == '/') return false;
                int k = 1;
                if (s[0] >= 0xC0) while (k < s.Length && (s[k] & 0xC0) == 0x80) k++;
                s = s[k..]; p = p[1..];
                continue;
            }
            if (c == '[')
            {
                int e = Class(p, s[0], out bool ok);
                if (e > 0)
                {
                    if (!ok || s[0] == '/') return false;
                    p = p[e..]; s = s[1..];
                    continue;
                }
            }
            if (c == '\\' && p.Length > 1) { p = p[1..]; c = p[0]; }
            if (c != s[0]) return false;
            p = p[1..]; s = s[1..];
        }
        return s.Length == 0;
    }

    static int Class(ReadOnlySpan<byte> p, byte b, out bool ok)
    {
        ok = false;
        int i = 1;
        bool neg = i < p.Length && p[i] is (byte)'!' or (byte)'^';
        if (neg) i++;
        bool first = true;
        for (; i < p.Length; first = false)
        {
            if (p[i] == ']' && !first) { ok ^= neg; return i + 1; }
            if (p[i] == '\\' && i + 1 < p.Length) i++;
            byte lo = p[i++], hi = lo;
            if (i + 1 < p.Length && p[i] == '-' && p[i + 1] != ']') { hi = p[i + 1]; i += 2; }
            if (b >= lo && b <= hi) ok = true;
        }
        return 0;
    }

    public static IEnumerable<string> Braces(string g)
    {
        int open = -1, depth = 0;
        for (int i = 0; i < g.Length; i++)
        {
            if (g[i] == '\\') { i++; continue; }
            if (g[i] == '{') { if (depth++ == 0) open = i; }
            else if (g[i] == '}' && depth > 0 && --depth == 0)
            {
                int st = open + 1, d = 0;
                var parts = new List<string>();
                for (int k = open + 1; k <= i; k++)
                {
                    if (g[k] == '{') d++;
                    if ((g[k] == ',' && d == 0) || k == i) { parts.Add(g[st..k]); st = k + 1; }
                    if (g[k] == '}') d--;
                }
                foreach (var x in parts) foreach (var y in Braces(g[..open] + x + g[(i + 1)..])) yield return y;
                yield break;
            }
        }
        yield return g;
    }
}

sealed class Bytes : IEqualityComparer<byte[]>, IAlternateEqualityComparer<ReadOnlySpan<byte>, byte[]>
{
    public static readonly Bytes Cmp = new();
    public bool Equals(byte[]? a, byte[]? b) => a.AsSpan().SequenceEqual(b);
    public int GetHashCode(byte[] a) => GetHashCode((ReadOnlySpan<byte>)a);
    public byte[] Create(ReadOnlySpan<byte> a) => a.ToArray();
    public bool Equals(ReadOnlySpan<byte> a, byte[] b) => a.SequenceEqual(b);
    public int GetHashCode(ReadOnlySpan<byte> a) { uint h = 2166136261; foreach (byte b in a) h = (h ^ b) * 16777619; return (int)h; }
}

/// One set of gitignore-style rules. The last matching rule wins.
sealed class RuleSet
{
    struct Rule { public byte[] Pat; public bool Neg, DirOnly, Base; }
    readonly List<Rule> rules = new();
    readonly Dictionary<byte[], List<int>> names = new(Bytes.Cmp), exts = new(Bytes.Cmp);
    readonly List<int> rest = new();     // needs a real glob match, ascending
    public bool HasPositive;
    public bool Empty => rules.Count == 0;

    public static RuleSet? Parse(byte[]? data)
    {
        if (data == null) return null;
        var r = new RuleSet();
        foreach (var line in Encoding.UTF8.GetString(data).TrimStart('\uFEFF').Split('\n')) r.Add(line);
        return r.Empty ? null : r;
    }

    public void Add(string line)
    {
        line = line.TrimEnd('\r');
        if (line.StartsWith('#')) return;
        while (line.EndsWith(' ') && !line.EndsWith("\\ ")) line = line[..^1];
        bool neg = line.StartsWith('!');
        if (neg) line = line[1..];
        if (line.Length == 0 || line == "/") return;
        bool dir = line.EndsWith('/');
        if (dir) line = line[..^1];
        bool anchored = line.Contains('/');
        if (line.StartsWith('/')) line = line[1..];
        if (line.StartsWith("**/") && !line[3..].Contains('/')) { line = line[3..]; anchored = false; }
        if (!neg) HasPositive = true;
        foreach (var g in Glob.Braces(line))
        {
            int id = rules.Count;
            rules.Add(new Rule { Pat = Encoding.UTF8.GetBytes(g), Neg = neg, DirOnly = dir, Base = !anchored });
            bool Plain(string x) => x.AsSpan().IndexOfAny("*?[\\") < 0;
            if (!anchored && Plain(g)) Put(names, g, id);
            else if (!anchored && g.StartsWith("*.") && Plain(g[2..]) && !g[2..].Contains('.')) Put(exts, g[2..], id);
            else rest.Add(id);
        }
    }

    static void Put(Dictionary<byte[], List<int>> d, string k, int id)
    {
        var b = Encoding.UTF8.GetBytes(k);
        if (!d.TryGetValue(b, out var l)) d[b] = l = new();
        l.Add(id);
    }

    /// 0 = no rule applies, 1 = ignore, 2 = whitelisted
    public int Match(ReadOnlySpan<byte> rel, ReadOnlySpan<byte> name, bool dir)
    {
        int best = -1;
        if (names.Count > 0 && names.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(name, out var l)) best = Last(l, dir, best);
        if (exts.Count > 0)
        {
            int dot = name.LastIndexOf((byte)'.');
            if (dot >= 0 && exts.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue(name[(dot + 1)..], out l)) best = Last(l, dir, best);
        }
        for (int i = rest.Count - 1; i >= 0 && rest[i] > best; i--)
        {
            var r = rules[rest[i]];
            if (r.DirOnly && !dir) continue;
            if (Glob.Match(r.Pat, r.Base ? name : rel)) { best = rest[i]; break; }
        }
        return best < 0 ? 0 : rules[best].Neg ? 2 : 1;
    }

    int Last(List<int> l, bool dir, int best)
    {
        for (int i = l.Count - 1; i >= 0 && l[i] > best; i--) if (dir || !rules[l[i]].DirOnly) return l[i];
        return best;
    }
}

/// Ignore files found in one directory, chained to those of its ancestors.
sealed class IgnoreFrame
{
    public IgnoreFrame? Parent;
    public int BaseLen;             // length of this directory's absolute path, including the trailing '/'
    public bool GitRoot, InGit;
    public RuleSet? Rg, Ig, Gi, Exclude;

    public static RuleSet? Global;

    public static int Match(IgnoreFrame? f, ReadOnlySpan<byte> abs, ReadOnlySpan<byte> name, bool dir)
    {
        if (f == null) return 0;
        int rg = 0, ig = 0, gi = 0, ex = 0;
        bool git = f.InGit, stop = false;
        for (var x = f; x != null; x = x.Parent)
        {
            var rel = abs[x.BaseLen..];
            if (rg == 0 && x.Rg != null) rg = x.Rg.Match(rel, name, dir);
            if (ig == 0 && x.Ig != null) ig = x.Ig.Match(rel, name, dir);
            if (!stop && git)
            {
                if (gi == 0 && x.Gi != null) gi = x.Gi.Match(rel, name, dir);
                if (ex == 0 && x.Exclude != null) ex = x.Exclude.Match(rel, name, dir);
            }
            stop |= x.GitRoot;
        }
        if (rg != 0) return rg;
        if (ig != 0) return ig;
        if (gi != 0) return gi;
        if (ex != 0) return ex;
        return git && Global != null ? Global.Match(abs[1..], name, dir) : 0;
    }

    public static IgnoreFrame? Load(IgnoreFrame? parent, ReadOnlySpan<byte> dirAbs, bool rg, bool ig, bool gi, bool git)
    {
        bool inGit = git || (parent?.InGit ?? false);
        byte[] P(ReadOnlySpan<byte> d, string n) => [.. d, .. Encoding.UTF8.GetBytes(n)];
        var f = new IgnoreFrame { Parent = parent, BaseLen = dirAbs.Length, GitRoot = git, InGit = inGit };
        if (rg) f.Rg = RuleSet.Parse(Native.ReadAll(P(dirAbs, ".rgignore")));
        if (ig) f.Ig = RuleSet.Parse(Native.ReadAll(P(dirAbs, ".ignore")));
        if (gi && inGit) f.Gi = RuleSet.Parse(Native.ReadAll(P(dirAbs, ".gitignore")));
        if (git) f.Exclude = RuleSet.Parse(Native.ReadAll(P(dirAbs, ".git/info/exclude")));
        return !git && f.Rg == null && f.Ig == null && f.Gi == null ? parent : f;
    }

    public static void LoadGlobal()
    {
        string home = Environment.GetEnvironmentVariable("HOME") ?? "";
        string xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : home + "/.config";
        string path = xdg + "/git/ignore";
        foreach (var cfg in (string[])[xdg + "/git/config", home + "/.gitconfig"])
        {
            var d = Native.ReadAll(Encoding.UTF8.GetBytes(cfg));
            if (d == null) continue;
            foreach (var line in Encoding.UTF8.GetString(d).Split('\n'))
            {
                var t = line.Trim();
                int eq = t.IndexOf('=');
                if (eq > 0 && t[..eq].Trim().Equals("excludesfile", StringComparison.OrdinalIgnoreCase)) path = t[(eq + 1)..].Trim().Trim('"');
            }
        }
        if (path.StartsWith("~/")) path = home + path[1..];
        Global = RuleSet.Parse(Native.ReadAll(Encoding.UTF8.GetBytes(path)));
    }
}

static class FileTypes
{
    public static readonly SortedDictionary<string, string> Map = new(StringComparer.Ordinal)
    {
        ["asm"] = "*.asm *.s *.S", ["c"] = "*.[chH] *.[chH].in *.cats", ["cmake"] = "*.cmake CMakeLists.txt",
        ["cpp"] = "*.[ChH] *.cc *.cpp *.cxx *.hh *.hpp *.hxx *.inl *.[ChH].in *.cc.in *.cpp.in *.cxx.in *.hh.in *.hpp.in *.hxx.in",
        ["cs"] = "*.cs", ["csproj"] = "*.csproj", ["css"] = "*.css *.scss", ["dart"] = "*.dart", ["docker"] = "*Dockerfile*",
        ["elixir"] = "*.ex *.eex *.exs *.heex *.leex *.livemd", ["fsharp"] = "*.fs *.fsx *.fsi", ["go"] = "*.go",
        ["h"] = "*.h *.hh *.hpp", ["haskell"] = "*.hs *.lhs *.cpphs *.c2hs *.hsc", ["html"] = "*.htm *.html *.ejs",
        ["java"] = "*.java *.jsp *.jspx *.properties", ["js"] = "*.js *.jsx *.vue *.cjs *.mjs", ["json"] = "*.json composer.lock *.sarif",
        ["kotlin"] = "*.kt *.kts", ["lua"] = "*.lua", ["make"] = "[Gg][Nn][Uu]makefile [Mm]akefile *.mk *.mak",
        ["md"] = "*.markdown *.md *.mdown *.mdwn *.mdx *.mkd *.mkdn", ["objc"] = "*.h *.m", ["objcpp"] = "*.h *.mm",
        ["perl"] = "*.perl *.pl *.PL *.plh *.plx *.pm *.t", ["php"] = "*.php *.php3 *.php4 *.php5 *.php7 *.php8 *.pht *.phtml",
        ["protobuf"] = "*.proto", ["py"] = "*.py *.pyi", ["ruby"] = "*.gemspec *.rb *.rbw config.ru Gemfile .irbrc Rakefile",
        ["rust"] = "*.rs", ["sh"] = "*.bash *.bashrc *.csh *.cshrc *.ksh *.kshrc *.sh *.tcsh *.zsh .bashrc .zshrc .profile",
        ["sql"] = "*.sql *.psql", ["swift"] = "*.swift", ["toml"] = "*.toml Cargo.lock", ["ts"] = "*.ts *.tsx *.cts *.mts",
        ["txt"] = "*.txt", ["xml"] = "*.xml *.xml.dist *.dtd *.xsl *.xslt *.xsd *.xjb *.rng *.sch *.xhtml",
        ["yaml"] = "*.yaml *.yml", ["zig"] = "*.zig",
    };
    static string Alias(string n) => n switch { "python" => "py", "markdown" => "md", "typescript" => "ts", "javascript" => "js", "csharp" => "cs", _ => n };

    public static void Add(RuleSet r, string name)
    {
        if (!Map.TryGetValue(Alias(name), out var g)) throw new UsageError($"unrecognized file type: {name}");
        foreach (var x in g.Split(' ')) r.Add(x);
    }
}
