using System.Runtime.InteropServices;
using System.Text;
using DotGrep;

long began = System.Diagnostics.Stopwatch.GetTimestamp();
Options o;
Pattern? pat = null;
try
{
    o = Options.Parse(args);
    if (o.TypeList)
    {
        foreach (var (k, v) in FileTypes.Map) Native.WriteAll(1, Encoding.UTF8.GetBytes($"{k}: {v.Replace(" ", ", ")}\n"));
        return 0;
    }
    if (o.Mode != Mode.Files) pat = o.Compile();
}
catch (UsageError e) { Native.Error(e.Message); return 2; }
catch (RegexError e) { Native.Error("regex parse error: " + e.Message); return 2; }

Native.RaiseFdLimit();
var sink = new Sink(o);
var roots = new List<WorkItem>();
var files = new List<(int Fd, byte[] Name, int Type, long Size)>();
bool implicitCwd = o.Paths.Count == 0;
if (implicitCwd)
{
    // Like ripgrep: with no path, search stdin if something is piped in, otherwise the current directory.
    bool piped = Native.Stat(0, out int t, out _) && t is 0x1000 or 0x8000 or 0xC000;
    o.Paths.Add(piped && o.Mode != Mode.Files ? "-" : ".");
}
foreach (var path in o.Paths)
{
    if (path == "-") { files.Add((0, "<stdin>"u8.ToArray(), 0, 0)); continue; }
    var b = Encoding.UTF8.GetBytes(path);
    int fd = Native.Open(b);
    if (fd < 0 || !Native.Stat(fd, out int type, out long size))
    {
        sink.Error($"{path}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError())}");
        continue;
    }
    if (type != Native.S_IFDIR) { files.Add((fd, b, type, size)); continue; }
    Native.close(fd);
    string abs = Path.GetFullPath(path);
    if (!abs.EndsWith('/')) abs += "/";
    var ab = Encoding.UTF8.GetBytes(abs);
    string cwd = Environment.CurrentDirectory.TrimEnd('/') + "/"; // -g globs are relative to where the user is
    int globLen = abs.StartsWith(cwd, StringComparison.Ordinal) ? Encoding.UTF8.GetByteCount(cwd) : ab.Length;
    byte[] shown = implicitCwd ? [] : path.EndsWith('/') ? b : [.. b, (byte)'/'];
    IgnoreFrame? frame = null;
    if (!o.NoIgnore)
    {
        if (IgnoreFrame.Global == null) IgnoreFrame.LoadGlobal();
        for (int i = 0; i < ab.Length - 1; i++)
        {
            if (ab[i] != '/') continue;
            var dir = ab.AsSpan(0, i + 1);
            int g = Native.Open([.. dir, .. ".git"u8]);
            if (g >= 0) Native.close(g);
            frame = IgnoreFrame.Load(frame, dir, true, true, true, g >= 0);
        }
    }
    if (o.MaxDepth > 0) roots.Add(new WorkItem { Root = new Root { Display = shown, AbsLen = ab.Length, GlobLen = globLen }, Abs = ab, Ignore = frame });
}

if (files.Count > 0)
{
    bool showName = o.WithName ?? (o.Paths.Count > 1 || roots.Count > 0);
    if (o.WithName == null && o.Mode is Mode.FilesWith or Mode.FilesWithout) showName = true;
    Searcher? s = null;
    foreach (var (fd, name, type, size) in files)
    {
        if (sink.Stop) break;
        if (o.Mode == Mode.Files) { s ??= new Searcher(o, null, sink, true); s.NameLine(name); sink.Matched = true; }
        else if (type == Native.S_IFREG && Searcher.CanSplit(o, size) && !Utf16(fd))
        {
            if (s != null) sink.Flush(s.Out);
            Searcher.Split(o, pat!, sink, showName, fd, size, name);
        }
        else (s ??= new Searcher(o, pat, sink, showName)).File(fd, name, false, type != Native.S_IFREG);
    }
    if (s != null) sink.Flush(s.Out);
}
if (roots.Count > 0 && !sink.Stop) new Walker(o, pat, sink).Run(roots);
if (o.Mode == Mode.Json && o.Max > 0) Json.Summary(sink.Total, System.Diagnostics.Stopwatch.GetTimestamp() - began);
return sink.Errored && !(o.Quiet && sink.Matched) ? 2 : sink.Matched ? 0 : 1;

static unsafe bool Utf16(int fd)
{
    byte* b = stackalloc byte[2];
    return Native.pread(fd, b, 2, 0) == 2 && (b[0] == 0xFF && b[1] == 0xFE || b[0] == 0xFE && b[1] == 0xFF);
}
