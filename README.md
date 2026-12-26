# dotgrep

> **This is an experiment.** It exists to test two things: the performance of .NET 11 Native AOT, and agentic engineering with Claude Opus 5.6, which wrote the code, tests and benchmarks. It is not a maintained replacement for ripgrep.

A ripgrep-style recursive search tool in C#, compiled to a 1.5 MB native binary with .NET 11 Native AOT. It runs on macOS (Apple silicon) and Linux (x64 and ARM64, glibc).

The command is `dg`. Building needs the .NET 11 SDK, plus the Xcode command line tools on macOS or `clang` and `zlib1g-dev` (Debian and Ubuntu names) on Linux. Each binary has to be built on its own operating system.

```bash
make install
```

```bash
dg -n 'pattern' [path...]
```

`make install` builds and copies the binary to `~/.local/bin`, which must be on your `PATH`. Use `make install PREFIX=/some/dir` for another location, and `make uninstall` (with the same `PREFIX`) to remove it. `make` alone builds `dist/dg`, and `make test` and `make bench` run the comparisons with ripgrep.

`dg --help` lists the flags, which use ripgrep's names and meanings.

## Cheatsheet

The basic form is `dg 'what to find' [where]`. With no `where`, it searches the current folder and everything below it. Put patterns in single quotes so the shell leaves them alone.

**Everyday searches**

| I want to | Command |
|---|---|
| Find text in this folder | `dg 'TODO'` |
| Search one folder or file | `dg 'TODO' src` |
| Ignore upper/lower case | `dg -i 'todo'` |
| Match whole words only | `dg -w 'end'` |
| Search for exact text, symbols included | `dg -F 'foo(bar)'` |

**Choose which files**

| I want to | Command |
|---|---|
| Search one language (names: `dg --type-list`) | `dg -t cs 'TODO'` |
| Search files matching a name | `dg -g '*.json' 'version'` |
| Skip a folder | `dg -g '!tests' 'TODO'` |
| Include hidden and git-ignored files | `dg -uu 'TODO'` |
| List the files it would search | `dg --files` |

**Change what is shown**

| I want to | Command |
|---|---|
| See 2 lines either side of each match | `dg -C 2 'TODO'` |
| List matching file names only | `dg -l 'TODO'` |
| Count matching lines per file | `dg -c 'TODO'` |
| Print only the matched text | `dg -o '\w+Exception'` |
| Get JSON for scripts and editors | `dg --json 'TODO'` |
| Show lines that do not match | `dg -v 'TODO' notes.txt` |

**Handy patterns**

| Pattern | Finds |
|---|---|
| `'cat\|dog'` | either word |
| `'^using'` | lines starting with "using" |
| `';$'` | lines ending with ";" |
| `'class \w+'` | "class" followed by a name |
| `'\d{4}-\d{2}-\d{2}'` | dates like 2026-12-26 |
| `'open.*close'` | "open", then "close" later on the same line |

**Find things on your computer**

| I want to | Command |
|---|---|
| Find files by name | `dg --files --no-messages ~ \| dg -i 'invoice'` |
| List all PDFs | `dg --files --no-messages -g '*.pdf' ~` |
| Find hidden and git-ignored files by name | `dg --files -uu ~/Coding \| dg '\.env'` |
| Find documents that mention something | `dg -il 'tax return' ~/Documents` |
| Search only notes | `dg -i -g '*.{md,txt}' 'recipe' ~/Documents` |
| Search home, skipping `Library` | `dg -il --no-messages -g '!Library' 'wifi' ~` |

`--no-messages` hides errors from folders you may not read. dg can find PDF and Word files by name but cannot read the text inside them; on a Mac, use `mdfind 'tax return'` for that.

**Code and terminal**

| I want to | Command |
|---|---|
| Find TODOs in all projects | `dg -n 'TODO\|FIXME' ~/Coding` |
| Find a command you ran before | `dg 'git rebase' ~/.zsh_history` |
| Find a setting in your dotfiles | `dg -n --hidden -d 1 'alias' ~` |
| Find files that may contain API keys | `dg -uu -il 'api_key\|secret_key' ~/Coding` |

**Combine with other commands**

```bash
ps aux | dg 'dotnet'
```

```bash
dg --json 'TODO' | jq -r 'select(.type == "match") | .data.path.text'
```

`--json` prints one JSON message per line in ripgrep's format: `begin`, `match`, `context` and `end` for each file with a match, then a `summary`. Text that is not valid UTF-8 appears as base64 under `bytes` instead of `text`.

**If a search finds nothing you expected:** the file is probably hidden, git-ignored or binary, so try `-uuu`. If the pattern contains symbols such as `(`, `[`, `.` or `*`, add `-F`. If it starts with `-`, use `dg -e '-pattern'`.

## Benchmarks

Apple M5 (4 performance + 6 efficiency cores), ripgrep 16.0.0, warm file cache, median of 7 alternating runs, output to a file.
"tree" is a copy of the macOS SDK (about 33,500 files, 986 MB); "1GB" is one text file made from it.
Speedup above 1 means dotgrep is faster.

| Case | rg ms | dotgrep ms | Speedup | rg CPU ms | dotgrep CPU ms |
|---|---:|---:|---:|---:|---:|
| startup: 1 tiny file | 3.1 | 2.3 | 1.31x | 2 | 1 |
| tree: literal, few hits | 473.8 | 313.4 | 1.51x | 4177 | 1233 |
| tree: no match | 467.9 | 315.6 | 1.48x | 4034 | 1246 |
| tree: literal -i | 465.5 | 345.7 | 1.35x | 3855 | 1347 |
| tree: word | 482.0 | 338.4 | 1.42x | 3973 | 1333 |
| tree: alternation | 478.8 | 348.8 | 1.37x | 3899 | 1377 |
| tree: regex, literal inside | 472.7 | 344.2 | 1.37x | 4098 | 1361 |
| tree: regex, no literal | 532.7 | 428.5 | 1.24x | 4962 | 3882 |
| tree: many hits | 475.6 | 394.8 | 1.20x | 3679 | 1541 |
| tree: list files | 129.8 | 98.6 | 1.32x | 1102 | 375 |
| 1GB: literal, few hits | 95.5 | 34.6 | 2.76x | 94 | 280 |
| 1GB: no match | 95.7 | 31.6 | 3.03x | 94 | 271 |
| 1GB: literal -i | 167.5 | 33.4 | 5.02x | 165 | 278 |
| 1GB: alternation | 162.8 | 43.6 | 3.73x | 160 | 355 |
| 1GB: regex, literal inside | 605.7 | 34.1 | 17.77x | 604 | 295 |
| 1GB: regex, no literal | 1276.0 | 92.6 | 13.78x | 1274 | 869 |
| 1GB: many hits | 366.8 | 84.5 | 4.34x | 365 | 747 |
| 1GB: count | 165.6 | 46.7 | 3.55x | 164 | 422 |
| 1GB: -l, early match | 3.2 | 2.4 | 1.36x | 2 | 2 |
| 1GB: 100 words | 1264.4 | 71.9 | 17.59x | 1262 | 670 |
| 1GB: 100 words, shared prefix | 100.2 | 30.9 | 3.25x | 99 | 268 |
| 1GB, 1 thread: 100 words | 1264.2 | 301.4 | 4.19x | 1262 | 300 |
| 1GB, 1 thread: 100 words, prefix | 98.8 | 71.0 | 1.39x | 97 | 70 |
| tree: 100 words | 543.0 | 454.0 | 1.20x | 3911 | 1798 |
| 1GB, 1 thread: literal | 92.9 | 72.2 | 1.29x | 92 | 71 |
| 1GB, 1 thread: literal -i | 160.2 | 76.9 | 2.08x | 159 | 76 |
| 1GB, 1 thread: alternation | 155.7 | 125.3 | 1.24x | 154 | 124 |
| 1GB, 1 thread: regex, no literal | 1296.0 | 587.5 | 2.21x | 1288 | 585 |
| 1GB, 1 thread: many hits | 369.5 | 305.6 | 1.21x | 367 | 303 |

With `--json` in both tools:

| Case | rg ms | dotgrep ms | Speedup | rg CPU ms | dotgrep CPU ms |
|---|---:|---:|---:|---:|---:|
| tree: few hits | 479.8 | 339.3 | 1.41x | 4342 | 1338 |
| tree: regex, no literal | 540.3 | 429.0 | 1.26x | 5066 | 3851 |
| tree: many hits | 496.1 | 465.0 | 1.07x | 3738 | 1799 |
| 1GB: few hits | 96.0 | 31.9 | 3.01x | 95 | 268 |
| 1GB: literal -i | 163.6 | 33.0 | 4.96x | 162 | 279 |
| 1GB: regex, no literal | 1278.0 | 96.7 | 13.21x | 1275 | 895 |
| 1GB: many hits | 1758.7 | 232.4 | 7.57x | 1746 | 2106 |

How to read these:

- **Large single files** gain most because dotgrep splits one file across all cores; ripgrep uses one thread per file. That costs more total CPU in most cases. The "1 thread" rows compare the engines alone.
- **Trees** are dominated by the kernel opening files. dotgrep defaults to 4 walkers here because more only added contention, while ripgrep used 10. With `rg -j4` the gap shrinks to about 6-13%.
- The runs were made inside a macOS sandbox, which adds cost to every file open for both tools. Tree timings outside it will differ.
- dotgrep uses more memory: roughly 50-90 MB against 15-35 MB on trees.

Reproduce with `bench/setup.sh`, then `bench/bench.py`. The setup script needs macOS, and speed on Linux has not been measured yet.

## How it works

- `Parser`, `Nfa`, `Dfa`: patterns compile to a UTF-8 byte automaton that is determinised lazily. `System.Text.RegularExpressions` needs UTF-16 text and is interpreted under AOT, so it is not used.
- `Literals`: SIMD search for literals any match must contain, with the regex run only on candidate lines. Large word lists are found by sampling 3-byte blocks at a fixed stride.
- `Matcher`: without such a literal, four parts of the buffer go through the DFA at once to hide load latency.
- `Walker`, `Ignore`: work-stealing directory walk honouring `.gitignore`, `.ignore`, `.rgignore`, `.git/info/exclude` and the global git excludes.
- `Searcher`: per-file search, output, and splitting of large files.
- `getenv.c` (macOS only): a one-line replacement for a .NET runtime function that would otherwise make every start load Apple's Foundation framework, which cost about 0.7 ms.

## Tests

`tests/compare.py [source-tree]` runs about 3,700 flag and pattern combinations through both tools and compares output and exit codes. GitHub Actions runs it on Linux (x64 and ARM64); on macOS, run it locally with `make test`.

## Not supported

Multiline search, PCRE2 and look-around, `--replace`, `--sort`, `--follow`, compressed files, config files, class set operations (`&&`, `--`), Unicode scripts such as `\p{Greek}`, and ripgrep's full list of file types.

Known differences: ripgrep exits 2 rather than 1 when filters exclude every file, treats NUL bytes as line breaks in binary files named on the command line, and the two print empty `-o` matches differently on a final line with no newline. In `--json` output, `bytes_searched` can differ for binary files when context is requested.
