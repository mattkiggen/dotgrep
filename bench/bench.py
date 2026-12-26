#!/usr/bin/env python3
"""Benchmarks dotgrep against ripgrep. usage: bench/bench.py [-r RUNS] [filter]

Runs alternate between the tools (order flips each round) so drift hits both equally. Reports the median wall
time, min, and CPU time. Output goes to a pipe-free sink file, and match counts are compared as a sanity check."""
import os, statistics as st, subprocess, sys, time, json
H = os.path.dirname(os.path.abspath(__file__)); D = H + "/data"
CG = os.environ.get("DOTGREP", H + "/../dist/dg")
runs = 15
a = sys.argv[1:]
if a[:1] == ["-r"]: runs = int(a[1]); a = a[2:]
T, B = "sdk", "big.txt"
import random
_r = random.Random(1)
SAME = "|".join("zq" + "".join(_r.choice("abcdefghij") for _ in range(6)) for _ in range(100))
WORDS = "|".join("".join(_r.choice("eeeaaiotnnsrrlcdupmhg") for _ in range(_r.randint(6, 11))) for _ in range(100))
CASES = [
 ("startup: 1 tiny file", ["-n", "foo", "tiny.txt"]),
 ("tree: literal, few hits", ["-n", "NSMutableURLRequest", T]),
 ("tree: no match", ["-n", "zqxjkvbw", T]),
 ("tree: literal -i", ["-n", "-i", "mutableurlrequest", T]),
 ("tree: word", ["-n", "-w", "CFStringRef", T]),
 ("tree: alternation", ["-n", "EXC_BAD_ACCESS|KERN_FAILURE|SIGKILL|ENOTCONN", T]),
 ("tree: regex, literal inside", ["-n", r"\w+Request\s+\*", T]),
 ("tree: regex, no literal", ["-n", r"\b[A-Z]{4}\d{5}\b", T]),
 ("tree: many hits", ["-n", "the", T]),
 ("tree: list files", ["--files", T]),
 ("1GB: literal, few hits", ["-n", "NSMutableURLRequest", B]),
 ("1GB: no match", ["-n", "zqxjkvbw", B]),
 ("1GB: literal -i", ["-n", "-i", "mutableurlrequest", B]),
 ("1GB: alternation", ["-n", "EXC_BAD_ACCESS|KERN_FAILURE|SIGKILL|ENOTCONN", B]),
 ("1GB: regex, literal inside", ["-n", r"\w+Request\s+\*", B]),
 ("1GB: regex, no literal", ["-n", r"[A-Z]{4}\d{5}", B]),
 ("1GB: many hits", ["-n", "the", B]),
 ("1GB: count", ["-c", "the", B]),
 ("1GB: -l, early match", ["-l", "the", B]),
 ("1GB: 100 words", ["-n", WORDS, B]),
 ("1GB: 100 words, shared prefix", ["-n", SAME, B]),
 ("1GB, 1 thread: 100 words", ["-j1", "-n", WORDS, B]),
 ("1GB, 1 thread: 100 words, prefix", ["-j1", "-n", SAME, B]),
 ("tree: 100 words", ["-n", WORDS, T]),
 ("1GB, 1 thread: literal", ["-j1", "-n", "NSMutableURLRequest", B]),
 ("1GB, 1 thread: literal -i", ["-j1", "-n", "-i", "mutableurlrequest", B]),
 ("1GB, 1 thread: alternation", ["-j1", "-n", "EXC_BAD_ACCESS|KERN_FAILURE|SIGKILL|ENOTCONN", B]),
 ("1GB, 1 thread: regex, no literal", ["-j1", "-n", r"[A-Z]{4}\d{5}", B]),
 ("1GB, 1 thread: many hits", ["-j1", "-n", "the", B]),
 ("json, tree: few hits", ["--json", "NSMutableURLRequest", T]),
 ("json, tree: regex, no literal", ["--json", r"\b[A-Z]{4}\d{5}\b", T]),
 ("json, tree: many hits", ["--json", "the", T]),
 ("json, 1GB: few hits", ["--json", "NSMutableURLRequest", B]),
 ("json, 1GB: literal -i", ["--json", "-i", "mutableurlrequest", B]),
 ("json, 1GB: regex, no literal", ["--json", r"[A-Z]{4}\d{5}", B]),
 ("json, 1GB: many hits", ["--json", "the", B]),
]
open(D + "/tiny.txt", "w").write("foo\nbar\n")
out = [open(f"{D}/out.{i}", "w+b") for i in range(2)]
def once(cmd, i):
    f = out[i]; f.seek(0); f.truncate()
    t = time.perf_counter()
    p = subprocess.Popen(cmd, cwd=D, stdin=subprocess.DEVNULL, stdout=f, stderr=subprocess.DEVNULL)
    _, s, ru = os.wait4(p.pid, 0)
    return time.perf_counter() - t, ru.ru_utime + ru.ru_stime, ru.ru_maxrss
def lines(i): out[i].seek(0); return sum(c.count(b"\n") for c in iter(lambda: out[i].read(1 << 20), b""))
rows = []
print(f"{'case':34}{'rg ms':>9}{'dotgrep ms':>11}{'speedup':>9}{'rg cpu':>9}{'dg cpu':>9}{'rg MB':>7}{'dg MB':>7}  lines")
for name, args in CASES:
    if a and a[0] not in name: continue
    n = runs * 3 if name.startswith("startup") else runs
    cmds = [["rg", "--no-config"] + args, [CG] + args]
    r = [[], []]
    for i in (0, 1): once(cmds[i], i)
    same = lines(0) == lines(1); nl = lines(0)
    for k in range(n):
        for i in ((0, 1) if k % 2 else (1, 0)): r[i].append(once(cmds[i], i))
    m = [[st.median(x[j] for x in q) for j in range(3)] for q in r]
    mn = [min(x[0] for x in q) for q in r]
    rows.append(dict(case=name, args=args, rg_ms=m[0][0]*1e3, cg_ms=m[1][0]*1e3, rg_min=mn[0]*1e3, cg_min=mn[1]*1e3, rg_cpu=m[0][1]*1e3, cg_cpu=m[1][1]*1e3, rg_mb=m[0][2]/1e6, cg_mb=m[1][2]/1e6, lines=nl, same=same))
    print(f"{name:34}{m[0][0]*1e3:9.1f}{m[1][0]*1e3:11.1f}{m[0][0]/m[1][0]:8.2f}x{m[0][1]*1e3:9.0f}{m[1][1]*1e3:9.0f}{m[0][2]/1e6:7.0f}{m[1][2]/1e6:7.0f}  {nl}{'' if same else '  LINE COUNT DIFFERS ' + str(lines(1))}", flush=True)
json.dump(rows, open(D + "/results.json", "w"), indent=1)
for i in range(2): out[i].close(); os.remove(f"{D}/out.{i}")
