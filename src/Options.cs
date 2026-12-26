using System.Text;
namespace DotGrep;

sealed class UsageError(string m) : Exception(m);
enum Mode { Lines, Count, FilesWith, FilesWithout, Files, Quiet, Json }

sealed class Options
{
    public readonly List<string> Patterns = new(), Paths = new();
    public Mode Mode = Mode.Lines;
    public bool Fixed, Invert, Word, LineRe, Only, Hidden, NoIgnore, Text, Binary, NoMessages, TypeList, Quiet;
    public char Case = 's';
    public bool? LineNumbers, Heading, WithName;
    public bool Color;
    public int Before, After, Threads, Walkers, MaxDepth = int.MaxValue;
    public long Max = long.MaxValue;
    public RuleSet? Globs, Types, TypesNot;
    bool hasPattern;

    public const string Help = """
        dg: recursive, .gitignore-aware regex search (a ripgrep alternative in C#)

        USAGE: dg [OPTIONS] PATTERN [PATH...]

        MATCHING
          -e, --regexp PATTERN     Pattern to search for (repeatable)
          -F, --fixed-strings      Treat patterns as literals
          -i, --ignore-case        Case-insensitive search
          -S, --smart-case         Case-insensitive unless the pattern has uppercase
          -s, --case-sensitive     Case-sensitive search (default)
          -w, --word-regexp        Only match whole words
          -x, --line-regexp        Only match whole lines
          -v, --invert-match       Print lines that do not match
              --binary             Search binary files, but only report that they match
          -m, --max-count N        Stop after N matching lines per file
          -a, --text               Search binary files as if they were text

        OUTPUT
          -n / -N                  Show / hide line numbers
          -H / -I                  Show / hide file names
          -c, --count              Print matching line counts per file
          -l, --files-with-matches Print only names of matching files
              --files-without-match
          -o, --only-matching      Print only the matched text
          -q, --quiet              Print nothing, exit 0 on first match
              --json               Print results as JSON Lines, in ripgrep's format
          -A / -B / -C N           Lines of context after / before / around
              --heading, --no-heading
              --color WHEN         auto, always, never
              --no-messages        Suppress file error messages

        FILES
          -g, --glob GLOB          Include (or with a leading !, exclude) paths
          -t / -T TYPE             Only / never search files of TYPE (--type-list)
          -., --hidden             Search hidden files
              --no-ignore          Do not respect ignore files
          -u                       --no-ignore; -uu adds --hidden; -uuu adds --binary
          -d, --max-depth N        Limit directory depth
              --files              List files that would be searched
          -j, --threads N          Worker threads

        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        var pos = new List<string>();
        bool tty = Native.isatty(1) != 0, raw = false;
        string color = "auto";
        int u = 0;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (raw || a == "-" || !a.StartsWith('-')) { pos.Add(a); continue; }
            if (a == "--") { raw = true; continue; }
            if (a.StartsWith("--"))
            {
                int eq = a.IndexOf('=');
                string name = eq < 0 ? a[2..] : a[2..eq];
                bool used = false;
                string Val() { used = true; return eq >= 0 ? a[(eq + 1)..] : ++i < args.Length ? args[i] : throw new UsageError($"missing value for --{name}"); }
                o.Apply(name, Val, ref color, ref u);
                if (eq >= 0 && !used) throw new UsageError($"--{name} does not take a value");
                continue;
            }
            for (int k = 1; k < a.Length; k++)
            {
                string name = a[k] switch
                {
                    'e' => "regexp", 'F' => "fixed-strings", 'i' => "ignore-case", 'S' => "smart-case", 's' => "case-sensitive",
                    'w' => "word-regexp", 'x' => "line-regexp", 'v' => "invert-match", 'm' => "max-count", 'a' => "text", 'n' => "line-number",
                    'N' => "no-line-number", 'H' => "with-filename", 'I' => "no-filename", 'c' => "count", 'l' => "files-with-matches",
                    'o' => "only-matching", 'q' => "quiet", 'A' => "after-context", 'B' => "before-context", 'C' => "context", 'g' => "glob",
                    't' => "type", 'T' => "type-not", '.' => "hidden", 'u' => "unrestricted", 'd' => "max-depth", 'j' => "threads",
                    'h' => "help", 'V' => "version", _ => throw new UsageError($"unrecognized flag -{a[k]}")
                };
                string Val()
                {
                    string v = k + 1 < a.Length ? a[(k + 1)..].TrimStart('=') : ++i < args.Length ? args[i] : throw new UsageError($"missing value for -{a[k]}");
                    k = a.Length;
                    return v;
                }
                o.Apply(name, Val, ref color, ref u);
            }
        }
        if (o.TypeList) return o;
        if (o.Mode != Mode.Files && !o.hasPattern)
        {
            if (pos.Count == 0) throw new UsageError("a pattern is required (see --help)");
            o.Patterns.Add(pos[0]);
            pos.RemoveAt(0);
        }
        o.Paths.AddRange(pos);
        o.Color = color switch { "always" or "ansi" => true, "never" => false, "auto" => tty && Environment.GetEnvironmentVariable("NO_COLOR") is null or "", _ => throw new UsageError($"invalid --color value: {color}") };
        o.Heading ??= tty;
        o.LineNumbers ??= o.Mode == Mode.Json || tty && !(o.Paths is ["-"]);
        // Opening files is serialised in the macOS kernel: beyond the performance cores, more walkers only add contention.
        o.Walkers = o.Threads > 0 ? o.Threads : Native.PerformanceCores() is > 0 and var pc ? Math.Clamp(pc, 2, 12) : Math.Min(Environment.ProcessorCount, 12);
        if (o.Threads == 0) o.Threads = Math.Min(Environment.ProcessorCount, 12);
        return o;
    }

    void Apply(string name, Func<string> val, ref string color, ref int u)
    {
        int Int() { string s = val(); return int.TryParse(s, out int n) && n >= 0 ? n : throw new UsageError($"--{name} expects a non-negative number, got '{s}'"); }
        switch (name)
        {
            case "regexp": Patterns.Add(val()); hasPattern = true; break;
            case "fixed-strings": Fixed = true; break;
            case "ignore-case": Case = 'i'; break;
            case "smart-case": Case = 'S'; break;
            case "case-sensitive": Case = 's'; break;
            case "word-regexp": Word = true; LineRe = false; break;
            case "line-regexp": LineRe = true; Word = false; break;
            case "invert-match": Invert = true; break;
            case "max-count": Max = Int(); break;
            case "text": Text = true; break;
            case "binary": Binary = true; break;
            case "line-number": LineNumbers = true; break;
            case "no-line-number": LineNumbers = false; break;
            case "with-filename": WithName = true; break;
            case "no-filename": WithName = false; break;
            case "count": Mode = Mode.Count; break;
            case "files-with-matches": Mode = Mode.FilesWith; break;
            case "files-without-match": Mode = Mode.FilesWithout; break;
            case "files": Mode = Mode.Files; break;
            case "quiet": Quiet = true; if (Mode != Mode.Json) Mode = Mode.Quiet; break;
            case "json": if (Mode != Mode.Files) Mode = Mode.Json; break;
            case "no-json": if (Mode == Mode.Json) Mode = Quiet ? Mode.Quiet : Mode.Lines; break;
            case "only-matching": Only = true; break;
            case "after-context": After = Int(); break;
            case "before-context": Before = Int(); break;
            case "context": Before = After = Int(); break;
            case "heading": Heading = true; break;
            case "no-heading": Heading = false; break;
            case "color": color = val(); break;
            case "no-messages": NoMessages = true; break;
            case "glob": (Globs ??= new()).Add(val()); break;
            case "type": FileTypes.Add(Types ??= new(), val()); break;
            case "type-not": FileTypes.Add(TypesNot ??= new(), val()); break;
            case "type-list": TypeList = true; break;
            case "hidden": Hidden = true; break;
            case "no-ignore": NoIgnore = true; break;
            case "unrestricted": u++; NoIgnore = true; Hidden |= u > 1; Binary |= u > 2; break;
            case "max-depth": MaxDepth = Int(); break;
            case "threads": Threads = Int(); break;
            case "help": Native.WriteAll(1, Encoding.UTF8.GetBytes(Help)); Native._exit(0); break;
            case "version": Native.WriteAll(1, "dg 0.1.0\n"u8); Native._exit(0); break;
            default: throw new UsageError($"unrecognized flag --{name}");
        }
    }

    public Pattern Compile()
    {
        bool fold = Case == 'i' || (Case == 'S' && !Patterns.Exists(HasUpper));
        var alts = new List<Node>();
        // A pattern may itself hold several newline-separated patterns, like grep.
        foreach (var p in Patterns) foreach (var q in p.Split('\n')) alts.Add(Fixed ? Parser.Literal(q, fold) : Parser.Parse(q, fold));
        Node n = alts.Count == 1 ? alts[0] : new AltNode(alts);
        if (Word) n = new CatNode([new LookNode(Look.StartHalf), n, new LookNode(Look.EndHalf)]);
        if (LineRe) n = new CatNode([new LookNode(Look.StartLine), n, new LookNode(Look.EndLine)]);
        var pat = new Pattern(n);
        if (pat.Finder == null) Walkers = Threads; // every byte goes through the DFA, so CPU matters more than contention
        return pat;
    }

    // Smart case follows ripgrep: insensitive only if there is some literal text and none of it is uppercase.
    bool HasUpper(string p)
    {
        if (Fixed) return p.Any(char.IsUpper);
        bool literal = false;
        for (int i = 0; i < p.Length; i++)
        {
            char c = p[i];
            int close;
            if (c == '\\')
            {
                if (++i >= p.Length) break;
                if (p[i] is 'p' or 'P' && i + 1 < p.Length) i = p[i + 1] == '{' && (close = p.IndexOf('}', i)) > 0 ? close : i + 1;
                else if (!char.IsAsciiLetterOrDigit(p[i]) || p[i] is 'x' or 'u' or 'U') literal = true;
            }
            else if (c == '{' && (close = p.IndexOf('}', i)) > 0) i = close;
            else if (c == '[' && i + 1 < p.Length && p[i + 1] == ':' && (close = p.IndexOf(":]", i)) > 0) i = close + 1;
            else if (char.IsUpper(c)) return true;
            else if (!".^$|()[]*+?".Contains(c)) literal = true;
        }
        return !literal;
    }
}
