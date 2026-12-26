#!/usr/bin/env python3
"""Differential test: dotgrep must print what ripgrep prints (order of files aside) and exit with the same code.

usage: tests/compare.py [real-source-tree]
SHARD=1/3 runs only the first third of the cases, so that parts can run side by side."""
import itertools, json, os, random, subprocess, sys, tempfile
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
HERE = os.path.dirname(os.path.abspath(__file__))
RG = ["rg", "--no-config", "--no-mmap"]     # as on macOS: memory maps change how rg treats binary files
CG = os.path.join(HERE, "..", "dist", "dg")

def write(root, name, data):
    p = os.path.join(root, name); os.makedirs(os.path.dirname(p), exist_ok=True)
    open(p, "wb").write(data if isinstance(data, bytes) else data.encode())

def fixture(root):
    r = random.Random(7)
    words = ["foo", "bar", "Foo", "foobar", "foo_bar", "return", "Sherlock Holmes", "sherlock holmes", "the", "x", "é", "naïve", "Straße",
             "ſtraße", "\u212aelvin", "kelvin", "日本語", "σίγμας", "ΣΊΓΜΑΣ", "0x1F", "42", "٣", "a.b", "a+b", "(", ")", "[x]", "\t", "  ", "foo\r", "ERR_IO", "err_io", "--", ""]
    text = lambda n: "".join(" ".join(r.choice(words) for _ in range(r.randint(0, 9))) + "\n" for _ in range(n))
    for i in range(30): write(root, f"src/d{i%4}/f{i}.{r.choice(['c','h','txt','py','rs'])}", text(r.randint(0, 120)))
    write(root, "long.txt", ("x" * 300 + " foo bar ") * 3000 + "\nfoo\n")
    write(root, "bulk.txt", text(20000))                 # crosses read-buffer and DFA block boundaries
    write(root, "nonl.txt", "foo\nbar foo"); write(root, "empty.txt", ""); write(root, "nl.txt", "\n\n\nfoo\n\n")
    write(root, "crlf.txt", "foo\r\nbar\r\nfoo bar\r\n")
    write(root, "invalid.txt", b"foo \xff\xfe bar\nfoo\xc3 bar\n\xe9foo\n")
    write(root, "bom8.txt", b"\xef\xbb\xbffoo at start\nbar\n")
    write(root, "bom16.txt", b"\xff\xfe" + "foo sixteen\nbar é\n".encode("utf-16-le"))
    write(root, "bin/early.bin", b"foo\n\x00foo\nfoo\n"); write(root, "bin/late.bin", b"foo line\n" * 40000 + b"\x00\nfoo\n")
    write(root, "bin/nomatch.bin", b"zzz\x00zzz\n")
    os.makedirs(f"{root}/.git/info")
    write(root, ".git/config", ""); write(root, ".git/info/exclude", "excluded.txt\n")
    write(root, ".gitignore", "*.log\n!keep.log\n/anch.txt\nbuild/\ndeep/**/skip.txt\nd[0-9]x/\n# c\n\\#lit\ntrail  \nq?z.txt\nsub/only.txt\n*.{tmp,bak}\n")
    for f in ("a.log keep.log anch.txt sub/anch.txt build/x.txt sub/build/y.txt file/build deep/a/b/skip.txt deep/skip.txt deep/ok.txt d1x/a.txt dax/a.txt #lit "
              "trail q1z.txt qz.txt sub/only.txt sub/sub/only.txt a.tmp b.bak excluded.txt sub/excluded.txt .hidden .hid/x.txt vend/v.txt vend/w.txt nest/z.txt "
              "nest/in/a.log nest/in/b.txt ign.txt rgign.txt").split(): write(root, f, "foo\n")
    write(root, "vend/.gitignore", "*\n!v.txt\n"); write(root, "sub/.gitignore", "!a.log\n"); write(root, "sub/a.log", "foo\n")
    write(root, ".ignore", "ign.txt\n!.hidden\n"); write(root, ".rgignore", "rgign.txt\n")
    write(root, "nest/.git/config", ""); write(root, "nest/.gitignore", "z.txt\n")
    os.symlink("nonl.txt", f"{root}/link.txt")

PATS = ["foo", "o", "zzzz", "foo bar", "Sherlock Holmes", "foo|bar", "foo|return|ERR_", r"\bfoo\b", r"\Bbar", r"\w+", r"\w+\s+foo", r"[a-z]+_[a-z]+", r"^foo", r"foo$", r"^$", r"^", "$",
        r"\d+", r"\d{2}", r"[^a-z ]+", r"(foo|bar)+", r"fo{1,2}b?", r"(?i)FOO", r"(?i:s)traße", "é", r"[é-ï]", "σ", "k", "straße", r"\s\s", r"\S+$", "a.b", r"a\.b", r"a\+b", r"\p{Lu}\w*", r"\P{L}+", r"[[:upper:]]+",
        r"x*", r"(a|b|foo)*", r"foo.*bar", r"foo.*?bar", r"(foo|foobar)", r"(foobar|foo)", r"\W\W", r"[\w.]+\.b", r"o\b.", r"(?:foo)?bar", r"\x66oo", r"日本.", r"[A-Z]+_[A-Z]+", r"\r", r"\(|\)", r"-{2}", r"\bé", "err", "sk|ks"]
FLAGS = [[], ["-n"], ["-i"], ["-c"], ["-l"], ["-v", "-n"], ["-w", "-n"], ["-x", "-n"], ["-o", "-n"], ["-i", "-o"], ["-w", "-o", "-i"], ["-S", "-c"], ["-C1", "-n"], ["-A2"], ["-B3", "-n"], ["-m2", "-n"], ["-m1", "-A3"], ["-v", "-c"],
         ["-a", "-c"], ["-F", "-n"], ["-F", "-i", "-c"], ["--files-without-match"], ["-n", "-j1"], ["-I", "-n"], ["-v", "-C1", "-n"], ["--color=always", "-n"], ["--color=always", "-i"], ["-q"]]
WALK = [[], ["--hidden"], ["--no-ignore"], ["-u"], ["-uu"], ["-uuu"], ["-g", "*.txt"], ["-g", "!*.txt"], ["-g", "src/**"], ["-g", "/sub/*"], ["-g", "*.{c,h}"], ["-tc"], ["-tpy", "-trust"], ["-Tc"], ["-d1"], ["-d2"], ["-g", "!sub"], ["-g", "*.log"], ["-g", "d1/"]]

def run(cmd, cwd, stdin=None):
    p = subprocess.run(cmd, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=60, **({"input": stdin} if stdin is not None else {"stdin": subprocess.DEVNULL}))
    return p.returncode, p.stdout

def canon_json(out, ctx):
    """Messages grouped by file, with the timings (which must be present) removed. With context, ripgrep's buffer keeps old
    lines, which shifts where it stops in binary files, so bytes_searched is not compared."""
    groups = []
    for x in out.splitlines():
        x = json.loads(x)
        if x["type"] in ("begin", "summary"): groups.append([])
        if x["type"] in ("end", "summary"):
            del x["data"]["stats"]["elapsed"]
            if ctx: del x["data"]["stats"]["bytes_searched"]
        if x["type"] == "summary": del x["data"]["elapsed_total"]
        groups[-1].append(json.dumps(x, sort_keys=True).encode())
    return sorted(b"\n".join(g) for g in groups)

def canon(out, blocks):
    if blocks: return sorted(out.split(b"--\n"))
    return sorted(out.split(b"\n"))

def check(args):
    cwd, a, stdin, ordered = args
    # What rg prints for a binary file depends on the files its thread read before, as long lines leave it a bigger buffer.
    # With one thread that follows the directory order, which differs between systems, so fix the order.
    rg = RG + (["--sort=path"] if "-j1" in a else [])
    r, c = run(rg + a, cwd, stdin), run([CG] + a, cwd, stdin)
    ctx = any(x[:2] in ("-A", "-B", "-C") for x in a)
    js = "--json" in a and not {"-c", "--files", "--no-json"} & set(a)   # those override --json
    if js: r, c = [(x, b"\n".join(canon_json(y, ctx))) for x, y in (r, c)]; ordered = True
    same = r[0] == c[0] and (r[1] == c[1] if ordered else canon(r[1], ctx) == canon(c[1], ctx))
    # ripgrep's cut-off inside binary files depends on which files a thread searched before, so its output can vary.
    # Only rg is re-run: any instability in dotgrep must still show up as a failure.
    for _ in range(0 if same else 40):
        r2 = run(rg + a, cwd, stdin)
        if js: r2 = (r2[0], b"\n".join(canon_json(r2[1], ctx)))
        if r2 != r and r2[0] == c[0] and (r2[1] == c[1] if ordered else canon(r2[1], ctx) == canon(c[1], ctx)): return None
    if same: return None
    A, B = r[1].split(b"\n"), c[1].split(b"\n")
    if not ordered: sa, sb = Counter(A), Counter(B); A, B = list((sa - sb).elements()), list((sb - sa).elements())
    else: A, B = next((([x], [y]) for x, y in itertools.zip_longest(A, B) if x != y), ([], []))
    return f"{a} (exit rg={r[0]} dg={c[0]})\n    rg: {[x[:140] for x in A[:2] if x is not None]}\n    dg: {[x[:140] for x in B[:2] if x is not None]}"

def main():
    with tempfile.TemporaryDirectory() as t, tempfile.TemporaryDirectory() as large:
        t = os.path.realpath(t); fixture(t)
        big = b"".join(open(f"{t}/bulk.txt", "rb").read() for _ in range(12)); write(t, "big.txt.split", big)
        jobs = []
        for p in PATS:
            for f in FLAGS:
                jobs.append((t, f + ["-e", p, "-g", "!*.split"], None, False))
            for f in ([], ["-n"], ["-c"], ["-o", "-n"], ["-v", "-n"], ["-in"]): jobs.append((t, f + ["-e", p, "big.txt.split"], None, True))
            for f in ([], ["-n"], ["-o"], ["-C2"]): jobs.append((t, f + ["-e", p, "bulk.txt"], None, True))
            jobs.append((t, ["-n", "-e", p], open(f"{t}/crlf.txt", "rb").read(), True))
        r = random.Random(3)
        filler = ["".join(r.choice("abcdefghijklmnop_") for _ in range(r.randint(5, 9))) for _ in range(150)]
        lists = ["|".join(filler + ["return", "sherlock", "err_io"]), "|".join("zq" + x for x in filler) + "|foo_bar", "|".join(x[:4] for x in filler) + "|kelvin|foob", "|".join(x[:3] for x in filler) + "|bar"]
        for p in lists:
            for f in FLAGS: jobs.append((t, f + ["-e", p, "-g", "!*.split"], None, False))
            for f in ([], ["-in"], ["-o", "-n"], ["-c"], ["-j1", "-n"]): jobs.append((t, f + ["-e", p, "big.txt.split"], None, True))
        for a in (["-l", "foo"], ["-q", "foo"], ["-l", "zzz"], ["-l", "-v", "foo"], ["-l", "."], ["--files-without-match", "foo"], ["-m1", "foo"], ["-m1", "-n", "zzz"]):
            for path in ("bin/late.bin", "bin/early.bin", "bin/nomatch.bin", "big.txt.split", "long.txt"): jobs.append((t, a + [path], None, True))
            jobs.append((t, a + ["bin"], None, False))
        for p in PATS:
            for f in ([], ["-i"], ["-v"], ["-C1"], ["-v", "-C1"], ["-m2"], ["-m1", "-A3"], ["-N", "-w"], ["-a"], ["-q"], ["-uuu"]): jobs.append((t, ["--json"] + f + ["-e", p, "-g", "!*.split"], None, False))
            for path in ("bulk.txt", "nonl.txt", "crlf.txt", "invalid.txt", "bom8.txt", "bom16.txt", "bin/early.bin", "bin/late.bin", "empty.txt"): jobs.append((t, ["--json", "-e", p, path], None, True))
            jobs.append((t, ["--json", "-e", p], open(f"{t}/crlf.txt", "rb").read(), True))
        for a in (["foo", "big.txt.split"], ["-m1", "foo", "bin/late.bin"], ["-m1", "foo", "bin/early.bin"], ["-m0", "foo"], ["-c", "foo"], ["-q", "foo", "nope.txt", "nonl.txt"], ["foo", "nope.txt"], ["--no-json", "foo"], ["--files"], ["-o", "foo"], ["--color=always", "--heading", "foo"]):
            jobs.append((t, ["--json"] + a, None, False))
        # Enough DFA states to overflow the cache in the middle of a four-stream block.
        ab = "".join("".join(r.choice("ab") for _ in range(80)) + "\n" for _ in range(40000)).encode() + b"a" * 20 + b"c\n"
        for p in ("a[ab]{19}c", "a[ab]{22}c", "a[ab]{19}b{12}"): jobs.append((t, ["-n", p], ab, True))
        # Files big enough to be split across threads: a byte order mark, NULs, and each way a file can end.
        write(large, "plain", big); write(large, "open", b"\xef\xbb\xbf" + big + b"foo x bar")
        nuls = bytearray(big + b"foo x bar\0")
        for i in range(len(nuls) // 3, len(nuls), 99991): nuls[i] = 0
        write(large, "nuls", bytes(nuls)); write(large, "nuls-open", b"\xef\xbb\xbf" + bytes(nuls) + b"foo"); write(large, "long", b"foo " + b"x" * 3000000 + b"\n" + big)
        for path in ("plain", "open", "nuls", "nuls-open", "long"):
            for a in ([], ["-i"], ["-v"], ["-N"], ["-a"], ["-q"], ["-j3"], ["-q", "-v"]): jobs.append((large, ["--json"] + a + ["foo", path], None, True))
            for p in ("zzzz", "x bar", r"\d+", "^$", "é"): jobs.append((large, ["--json", "-e", p, path], None, True))
        jobs.append((large, ["--json", "Sherlock"], None, True)); jobs.append((large, ["--json", "Sherlock", "plain", "nuls", "open"], None, True))
        for w in WALK:
            jobs += [(t, w + ["--files"], None, False), (t, w + ["foo"], None, False), (f"{t}/sub", w + ["--files"], None, False), (t, w + ["--files", "sub", "./nest"], None, False), (t, w + ["foo", "./"], None, False)]
        for a in (["foo", "bin/early.bin"], ["foo", "bin/late.bin"], ["-c", "foo", "bin/late.bin"], ["foo", "nope.txt"], ["("], ["foo", "nonl.txt", "crlf.txt"], ["--heading", "-n", "foo", "nonl.txt", "crlf.txt"], ["foo", "link.txt"], ["-e", "foo", "-e", "bar", "-n", "nonl.txt"], ["-v", "foo", "empty.txt"], ["-H", "foo", "nonl.txt"], ["-ln", "foo", "nonl.txt"]):
            jobs.append((t, a, None, len(a) < 3 or a[-2] != "nonl.txt"))
        if len(sys.argv) > 1:
            for p in ["NSString", "kCF", r"\w+_t\b", "copyright", r"^#define\s+\w+", r"[A-Z]{5,}", "é"]:
                for f in (["-n"], ["-ic"], ["-l"], ["-wn"], ["-on"]): jobs.append((os.path.abspath(sys.argv[1]), f + ["-e", p], None, False))
        # Accepted differences: rg exits 2 when filters leave no files; rg treats NUL as a line break in named files; rg's empty matches at an unterminated EOF are odd (-o, and the --json -q totals).
        known = lambda j: j[1] in (["-g", "d1/", "foo"], ["-l", "-v", "foo", "bin/early.bin"]) or ((any(x.startswith("-") and x.endswith("o") for x in j[1]) or {"--json", "-q"} <= set(j[1])) and any(p in j[1] for p in ("$", "x*", "(a|b|foo)*", "^$")))
        shard, of = map(int, os.environ.get("SHARD", "1/1").split("/"))
        jobs = jobs[shard - 1::of]
        with ThreadPoolExecutor(6 if of == 1 else 3) as ex: res = [(j, x) for j, x in zip(jobs, ex.map(check, jobs)) if x]
        bad = [x for j, x in res if not known(j)]
        if len(res) > len(bad): print(f"{len(res) - len(bad)} known difference(s)")
        bad.sort(key=len)
        print(f"{len(jobs) - len(res)}/{len(jobs)} identical to ripgrep")
        for b in bad[:int(os.environ.get("SHOW", 25))]: print("  " + b)
        return bool(bad)
sys.exit(main())
