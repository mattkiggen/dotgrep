using System.Runtime.InteropServices;
using System.Text;
namespace DotGrep;

/// An open directory shared by the batches of files found in it.
sealed unsafe class DirHandle(void* dir, int fd, byte[] abs)
{
    public readonly int Fd = fd;
    public readonly byte[] Abs = abs;
    int refs = 1;
    public void Retain() => Interlocked.Increment(ref refs);
    public void Release() { if (Interlocked.Decrement(ref refs) == 0) Native.closedir(dir); }
}

/// Either a directory to list (Dir == null) or a batch of NUL-terminated file names inside an open one.
sealed class WorkItem
{
    public required Root Root;
    public byte[] Abs = [];
    public IgnoreFrame? Ignore;
    public int Depth;
    public DirHandle? Dir;
    public byte[] Names = [];
}

sealed class Root { public byte[] Display = []; public int AbsLen, GlobLen; }

/// Work-stealing parallel directory walk; the thread that lists a directory also searches its files.
sealed unsafe class Walker(Options o, Pattern? pat, Sink sink)
{
    const int BatchBytes = 1024;

    sealed class Worker
    {
        public required Searcher S;
        public readonly List<WorkItem> Q = new();
        public readonly Lock Gate = new();
        public byte[] Names = new byte[1 << 14];
        public byte[] Path = new byte[4096];
    }

    readonly Worker?[] workers = new Worker?[o.Walkers];
    readonly List<Thread> threads = new();
    int started, pending;

    public void Run(List<WorkItem> roots)
    {
        var w = Add();
        foreach (var r in roots) Push(w, r);
        Loop(w, 0);
        lock (threads) { }
        for (int i = 0; ; i++)
        {
            Thread t;
            lock (threads) { if (i >= threads.Count) break; t = threads[i]; }
            t.Join();
        }
    }

    Worker Add()
    {
        var w = new Worker { S = new Searcher(o, pat, sink, o.WithName ?? true) };
        workers[started] = w;
        started++;
        return w;
    }

    void Push(Worker w, WorkItem x)
    {
        Interlocked.Increment(ref pending);
        lock (w.Gate) w.Q.Add(x);
        // Threads are started only as work appears, so tiny searches stay single-threaded.
        if (started < workers.Length)
            lock (threads)
                if (started < workers.Length)
                {
                    int id = started++;
                    var t = new Thread(() =>
                    {
                        var n = new Worker { S = new Searcher(o, pat, sink, o.WithName ?? true) };
                        Volatile.Write(ref workers[id], n);
                        Loop(n, id);
                    }, 1 << 20) { IsBackground = true };
                    threads.Add(t);
                    t.Start();
                }
    }

    void Loop(Worker w, int id)
    {
        int idle = 0;
        while (Volatile.Read(ref pending) > 0 && !sink.Stop)
        {
            var x = Take(w, id);
            if (x == null)
            {
                if (++idle < 64) Thread.SpinWait(32); else if (idle < 256) Thread.Yield(); else Thread.Sleep(0);
                continue;
            }
            idle = 0;
            if (x.Dir != null) Batch(w, x.Root, x.Dir, x.Names, x.Names.Length); else List(w, x);
            Interlocked.Decrement(ref pending);
        }
        sink.Flush(w.S.Out);
    }

    WorkItem? Take(Worker w, int id)
    {
        lock (w.Gate) if (w.Q.Count > 0) { var x = w.Q[^1]; w.Q.RemoveAt(w.Q.Count - 1); return x; }
        for (int k = 1; k < workers.Length; k++)
        {
            var v = Volatile.Read(ref workers[(id + k) % workers.Length]);
            if (v == null || v.Q.Count == 0) continue;
            lock (v.Gate) if (v.Q.Count > 0) { var x = v.Q[0]; v.Q.RemoveAt(0); return x; } // oldest = nearest the root = most work
        }
        return null;
    }

    static byte[] Join(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, bool slash)
    {
        var r = new byte[a.Length + b.Length + (slash ? 1 : 0)];
        a.CopyTo(r); b.CopyTo(r.AsSpan(a.Length));
        if (slash) r[^1] = (byte)'/';
        return r;
    }

    void List(Worker w, WorkItem x)
    {
        int fd = Native.Open(x.Abs);
        void* d = fd < 0 ? null : Native.fdopendir(fd);
        if (d == null)
        {
            string e = Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError());
            if (fd >= 0) Native.close(fd);
            sink.Error($"{Encoding.UTF8.GetString(Display(w, x.Root, x.Abs, []))}: {e}");
            return;
        }
        // Collect "type, name, NUL" records first: the ignore files among them decide which entries survive.
        int n = 0;
        bool rg = false, ig = false, gi = false, git = false;
        for (byte* e; (e = Native.readdir(d)) != null;)
        {
            int len = *(ushort*)(e + 18), type = e[20];
            byte* nm = e + 21;
            if (nm[0] == '.')
            {
                if (len == 1 || (len == 2 && nm[1] == '.')) continue;
                var s = new ReadOnlySpan<byte>(nm, len);
                if (!o.NoIgnore)
                {
                    if (s.SequenceEqual(".gitignore"u8)) gi = true;
                    else if (s.SequenceEqual(".ignore"u8)) ig = true;
                    else if (s.SequenceEqual(".rgignore"u8)) rg = true;
                    else if (s.SequenceEqual(".git"u8)) git = true;
                }
            }
            if (type != Native.DT_DIR && type != Native.DT_REG) continue;
            if (w.Names.Length - n < len + 2) Array.Resize(ref w.Names, w.Names.Length * 2);
            w.Names[n++] = (byte)type;
            new ReadOnlySpan<byte>(nm, len + 1).CopyTo(w.Names.AsSpan(n));
            n += len + 1;
        }
        var frame = x.Ignore;
        if (rg | ig | gi | git) frame = IgnoreFrame.Load(frame, x.Abs, rg, ig, gi, git);

        if (w.Path.Length < x.Abs.Length + 1100) w.Path = new byte[x.Abs.Length + 4096];
        x.Abs.CopyTo(w.Path, 0);
        int files = 0; // surviving file names are compacted to the front of w.Names
        for (int i = 0; i < n;)
        {
            bool dir = w.Names[i++] == Native.DT_DIR;
            int len = w.Names.AsSpan(i).IndexOf((byte)0);
            var name = w.Names.AsSpan(i, len);
            if (Keep(w, x, frame, name, dir))
            {
                if (dir)
                {
                    if (x.Depth + 1 < o.MaxDepth) Push(w, new WorkItem { Root = x.Root, Abs = Join(x.Abs, name, true), Ignore = frame, Depth = x.Depth + 1 });
                }
                else { w.Names.AsSpan(i, len + 1).CopyTo(w.Names.AsSpan(files)); files += len + 1; }
            }
            i += len + 1;
        }
        var h = new DirHandle(d, fd, x.Abs);
        int at = 0;
        while (files - at > 2 * BatchBytes)
        {
            int e = at + BatchBytes + w.Names.AsSpan(at + BatchBytes).IndexOf((byte)0) + 1;
            h.Retain();
            Push(w, new WorkItem { Root = x.Root, Dir = h, Names = w.Names.AsSpan(at, e - at).ToArray() });
            at = e;
        }
        if (at > 0) w.Names.AsSpan(at, files - at).CopyTo(w.Names);
        Batch(w, x.Root, h, w.Names, files - at);
    }

    bool Keep(Worker w, WorkItem x, IgnoreFrame? frame, ReadOnlySpan<byte> name, bool dir)
    {
        bool white = false;
        ReadOnlySpan<byte> abs = default;
        if (frame != null || o.Globs != null)
        {
            name.CopyTo(w.Path.AsSpan(x.Abs.Length));
            abs = w.Path.AsSpan(0, x.Abs.Length + name.Length);
        }
        if (o.Globs != null)
        {
            // Override globs are inverted gitignore rules: a plain glob selects, '!' rejects.
            int g = o.Globs.Match(abs[x.Root.GlobLen..], name, dir);
            if (g == 2 || (g == 0 && !dir && o.Globs.HasPositive)) return false;
            if (g == 1) return true;
        }
        if (frame != null)
        {
            int g = IgnoreFrame.Match(frame, abs, name, dir);
            if (g == 1) return false;
            white = g == 2;
        }
        if (!dir)
        {
            if (o.TypesNot != null && o.TypesNot.Match(name, name, false) == 1) return false;
            if (o.Types != null && o.Types.Match(name, name, false) != 1) return false;
        }
        return white || o.Hidden || name[0] != '.';
    }

    static ReadOnlySpan<byte> Display(Worker w, Root r, byte[] abs, ReadOnlySpan<byte> name)
    {
        int sub = abs.Length - r.AbsLen, n = r.Display.Length + sub + name.Length;
        if (w.Path.Length < n) w.Path = new byte[n + 4096];
        r.Display.CopyTo(w.Path, 0);
        abs.AsSpan(r.AbsLen).CopyTo(w.Path.AsSpan(r.Display.Length));
        name.CopyTo(w.Path.AsSpan(r.Display.Length + sub));
        return w.Path.AsSpan(0, n);
    }

    void Batch(Worker w, Root root, DirHandle h, byte[] names, int len)
    {
        fixed (byte* p = names)
            for (int i = 0; i < len && !sink.Stop;)
            {
                int k = names.AsSpan(i).IndexOf((byte)0);
                var shown = Display(w, root, h.Abs, names.AsSpan(i, k));
                if (o.Mode == Mode.Files)
                {
                    w.S.NameLine(shown);
                    sink.Matched = true;
                    if (w.S.Out.Len > 1 << 16) sink.Flush(w.S.Out);
                }
                else
                {
                    int fd = Native.openat(h.Fd, p + i, Native.O_RDONLY | Native.O_CLOEXEC);
                    if (fd < 0) sink.Error($"{Encoding.UTF8.GetString(shown)}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastSystemError())}");
                    else w.S.File(fd, shown, !o.Binary);
                }
                i += k + 1;
            }
        h.Release();
    }
}
