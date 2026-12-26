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
| startup: 1 tiny file | 3.5 | 2.6 | 1.33x | 3 | 2 |
| tree: literal, few hits | 474.6 | 389.3 | 1.22x | 3899 | 1504 |
| tree: no match | 484.4 | 382.9 | 1.26x | 3773 | 1494 |
| tree: literal -i | 475.0 | 393.5 | 1.21x | 3672 | 1532 |
| tree: word | 479.0 | 378.1 | 1.27x | 3629 | 1489 |
| tree: alternation | 478.8 | 429.6 | 1.11x | 3618 | 1650 |
| tree: regex, literal inside | 491.6 | 412.2 | 1.19x | 3603 | 1593 |
| tree: regex, no literal | 627.4 | 489.2 | 1.28x | 5327 | 4105 |
| tree: many hits | 507.5 | 492.5 | 1.03x | 3531 | 1868 |
| tree: list files | 135.7 | 110.9 | 1.22x | 1018 | 415 |
| 1GB: literal, few hits | 109.2 | 39.7 | 2.75x | 107 | 296 |
| 1GB: no match | 120.5 | 50.6 | 2.38x | 116 | 334 |
| 1GB: literal -i | 173.1 | 38.9 | 4.45x | 171 | 300 |
| 1GB: alternation | 218.0 | 55.7 | 3.92x | 208 | 408 |
| 1GB: regex, literal inside | 665.9 | 43.9 | 15.18x | 657 | 344 |
| 1GB: regex, no literal | 1367.6 | 184.9 | 7.40x | 1342 | 1556 |
| 1GB: many hits | 416.9 | 98.6 | 4.23x | 410 | 778 |
| 1GB: count | 191.9 | 59.0 | 3.25x | 187 | 449 |
| 1GB: -l, early match | 3.2 | 2.6 | 1.26x | 2 | 2 |
| 1GB: 100 words | 1293.4 | 87.9 | 14.72x | 1291 | 707 |
| 1GB: 100 words, shared prefix | 105.5 | 38.4 | 2.75x | 104 | 294 |
| 1GB, 1 thread: 100 words | 1295.3 | 326.9 | 3.96x | 1289 | 324 |
| 1GB, 1 thread: 100 words, prefix | 123.7 | 95.7 | 1.29x | 120 | 92 |
| tree: 100 words | 535.3 | 509.8 | 1.05x | 4274 | 1949 |
| 1GB, 1 thread: literal | 100.7 | 83.8 | 1.20x | 99 | 82 |
| 1GB, 1 thread: literal -i | 169.3 | 87.0 | 1.95x | 168 | 85 |
| 1GB, 1 thread: alternation | 164.7 | 135.3 | 1.22x | 163 | 134 |
| 1GB, 1 thread: regex, no literal | 1284.4 | 957.2 | 1.34x | 1280 | 954 |
| 1GB, 1 thread: many hits | 376.1 | 313.1 | 1.20x | 375 | 311 |

With `--json` in both tools:

| Case | rg ms | dotgrep ms | Speedup | rg CPU ms | dotgrep CPU ms |
|---|---:|---:|---:|---:|---:|
| tree: few hits | 469.5 | 312.0 | 1.51x | 4081 | 1229 |
| tree: regex, no literal | 528.3 | 425.7 | 1.24x | 4734 | 3683 |
| tree: many hits | 469.7 | 431.7 | 1.09x | 3577 | 1675 |
| 1GB: few hits | 94.8 | 34.2 | 2.77x | 93 | 274 |
| 1GB: literal -i | 161.0 | 35.8 | 4.49x | 159 | 284 |
| 1GB: regex, no literal | 1271.8 | 168.8 | 7.53x | 1270 | 1539 |
| 1GB: many hits | 1720.4 | 232.2 | 7.41x | 1714 | 2016 |

How to read these:

- **Large single files** gain most because dotgrep splits one file across all cores; ripgrep uses one thread per file. That costs more total CPU in most cases. The "1 thread" rows compare the engines alone.
- **Trees** are dominated by the kernel opening files. dotgrep defaults to 4 walkers here because more only added contention, while ripgrep used 10. With `rg -j4` the gap shrinks to about 6-8%.
- The runs were made inside a macOS sandbox, which adds cost to every file open for both tools. Tree timings outside it will differ.
- dotgrep uses more memory: roughly 60-90 MB against 15-25 MB on trees.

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
