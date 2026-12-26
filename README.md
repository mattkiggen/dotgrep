# cgrep

A ripgrep-style recursive search tool in C#, compiled to a 1.5 MB native binary with .NET 11 Native AOT. macOS on Apple silicon only.

```bash
./build.sh
```

```bash
dist/cgrep -n 'pattern' [path...]
```

`dist/cgrep --help` lists the flags, which use ripgrep's names and meanings.

## Benchmarks

Apple M5 (4 performance + 6 efficiency cores), ripgrep 16.0.0, warm file cache, median of 7 alternating runs, output to a file.
"tree" is a copy of the macOS SDK (33,552 files, 986 MB); "1GB" is one text file made from it.
Speedup above 1 means cgrep is faster.

| Case | rg ms | cgrep ms | Speedup | rg CPU ms | cgrep CPU ms |
|---|---:|---:|---:|---:|---:|
| startup: 1 tiny file | 4.4 | 4.3 | 1.02x | 3 | 3 |
| tree: literal, few hits | 487.1 | 417.5 | 1.17x | 3710 | 1612 |
| tree: no match | 514.9 | 483.7 | 1.06x | 3883 | 1820 |
| tree: literal -i | 508.2 | 453.4 | 1.12x | 3811 | 1754 |
| tree: word | 504.0 | 423.3 | 1.19x | 3854 | 1639 |
| tree: alternation | 506.3 | 479.2 | 1.06x | 3965 | 1834 |
| tree: regex, literal inside | 520.6 | 444.5 | 1.17x | 4014 | 1728 |
| tree: regex, no literal | 739.8 | 565.2 | 1.31x | 5998 | 4505 |
| tree: many hits | 574.5 | 505.4 | 1.14x | 4325 | 1983 |
| tree: list files | 143.3 | 122.2 | 1.17x | 1208 | 450 |
| 1GB: literal, few hits | 109.2 | 40.0 | 2.73x | 107 | 294 |
| 1GB: no match | 113.7 | 41.2 | 2.76x | 110 | 294 |
| 1GB: literal -i | 198.2 | 41.4 | 4.79x | 194 | 310 |
| 1GB: alternation | 190.8 | 45.4 | 4.21x | 190 | 359 |
| 1GB: regex, literal inside | 610.7 | 37.9 | 16.12x | 609 | 316 |
| 1GB: regex, no literal | 1297.2 | 168.0 | 7.72x | 1292 | 1544 |
| 1GB: many hits | 397.7 | 102.6 | 3.87x | 393 | 789 |
| 1GB: count | 174.4 | 52.5 | 3.32x | 173 | 434 |
| 1GB, 1 thread: literal | 98.4 | 79.3 | 1.24x | 97 | 78 |
| 1GB, 1 thread: literal -i | 165.6 | 85.4 | 1.94x | 164 | 84 |
| 1GB, 1 thread: alternation | 163.2 | 133.1 | 1.23x | 162 | 132 |
| 1GB, 1 thread: regex, no literal | 1310.2 | 958.7 | 1.37x | 1303 | 955 |
| 1GB, 1 thread: many hits | 377.1 | 319.2 | 1.18x | 374 | 316 |

How to read these:

- **Large single files** gain most because cgrep splits one file across all cores; ripgrep uses one thread per file. That costs more total CPU in most cases. The "1 thread" rows compare the engines alone.
- **Trees** are dominated by the kernel opening files. cgrep defaults to 4 walkers here because more only added contention, while ripgrep used 10. With `rg -j4` the gap shrinks to about 6-8%.
- The runs were made inside a macOS sandbox, which adds cost to every file open for both tools. Tree timings outside it will differ.
- cgrep uses more memory: roughly 60-90 MB against 15-25 MB on trees.

Reproduce with `bench/setup.sh`, then `bench/bench.py`.

## How it works

- `Parser`, `Nfa`, `Dfa`: patterns compile to a UTF-8 byte automaton that is determinised lazily. `System.Text.RegularExpressions` needs UTF-16 text and is interpreted under AOT, so it is not used.
- `Literals`: SIMD search for literals any match must contain, with the regex run only on candidate lines.
- `Matcher`: without such a literal, four parts of the buffer go through the DFA at once to hide load latency.
- `Walker`, `Ignore`: work-stealing directory walk honouring `.gitignore`, `.ignore`, `.rgignore`, `.git/info/exclude` and the global git excludes.
- `Searcher`: per-file search, output, and splitting of large files.

## Tests

`tests/compare.py [source-tree]` runs about 2,300 flag and pattern combinations through both tools and compares output and exit codes.

## Not supported

Multiline search, PCRE2 and look-around, `--replace`, `--json`, `--sort`, `--follow`, compressed files, config files, class set operations (`&&`, `--`), Unicode scripts such as `\p{Greek}`, and ripgrep's full list of file types.

Known differences: ripgrep exits 2 rather than 1 when filters exclude every file, and the two print empty `-o` matches differently on a final line with no newline.
