using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
[assembly: DisableRuntimeMarshalling]
namespace DotGrep;

/// Thin libc bindings for 64-bit macOS (arm64) and Linux (x64, arm64). All blittable, so calls are direct.
static unsafe class Native
{
#if LINUX
    const string C = "libc";
    public const int O_CLOEXEC = 0x80000, MAP_ANON = 0x20;
    const int NoFollow = 0x100, FdLimit = 7;
    static int ModeAt => System.Runtime.Intrinsics.X86.X86Base.IsSupported ? 24 : 16;
    const int SizeAt = 48;
#else
    const string C = "libSystem";
    public const int O_CLOEXEC = 0x1000000, MAP_ANON = 0x1000;
    const int NoFollow = 0x20, FdLimit = 8, ModeAt = 4, SizeAt = 96;
#endif
    [DllImport(C)] public static extern int open(byte* path, int flags);
    [DllImport(C)] public static extern int openat(int dir, byte* path, int flags);
    [DllImport(C)] public static extern nint read(int fd, byte* buf, nint n);
    [DllImport(C)] public static extern nint pread(int fd, byte* buf, nint n, long off);
    [DllImport(C)] public static extern nint write(int fd, byte* buf, nint n);
    [DllImport(C)] public static extern int close(int fd);
    [DllImport(C)] public static extern int isatty(int fd);
    [DllImport(C)] static extern int fstat(int fd, byte* st);
    [DllImport(C)] static extern int fstatat(int dir, byte* path, byte* st, int flags);
    [DllImport(C)] public static extern void* mmap(void* addr, nint len, int prot, int flags, int fd, long off);
    [DllImport(C)] public static extern int munmap(void* addr, nint len);
    [DllImport(C)] public static extern void* fdopendir(int fd);
    [DllImport(C)] public static extern byte* readdir(void* dir);
    [DllImport(C)] public static extern int closedir(void* dir);
    [DllImport(C)] public static extern int getrlimit(int r, ulong* lim);
    [DllImport(C)] public static extern int setrlimit(int r, ulong* lim);
    [DllImport(C)] public static extern void _exit(int code);

#if LINUX
    public static int PerformanceCores() => 0;
#else
    [DllImport(C)] static extern int sysctlbyname(byte* name, void* old, nuint* len, void* neu, nuint n);
    public static int PerformanceCores()
    {
        int n = 0; nuint len = 4;
        fixed (byte* p = "hw.perflevel0.physicalcpu\0"u8) return sysctlbyname(p, &n, &len, null, 0) == 0 ? n : 0;
    }
#endif

    public const int O_RDONLY = 0, MAP_PRIVATE = 2, MAP_FIXED = 0x10;
    public const int DT_DIR = 4, DT_REG = 8;

    /// Name and type of an entry returned by readdir. The name is followed by a NUL.
    public static ReadOnlySpan<byte> Entry(int dir, byte* e, out int type)
    {
#if LINUX
        byte* name = e + 19;
        type = e[18];
        int len = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name).Length;
#else
        byte* name = e + 21;
        type = e[20];
        int len = *(ushort*)(e + 18);
#endif
        if (type == 0) // some file systems leave the type out
        {
            byte* st = stackalloc byte[256];
            if (fstatat(dir, name, st, NoFollow) == 0) type = (*(ushort*)(st + ModeAt) & S_IFMT) >> 12;
        }
        return new ReadOnlySpan<byte>(name, len);
    }

    public const int S_IFMT = 0xF000, S_IFDIR = 0x4000, S_IFREG = 0x8000;

    public static bool Stat(int fd, out int type, out long size)
    {
        byte* st = stackalloc byte[256];
        type = 0; size = 0;
        if (fstat(fd, st) != 0) return false;
        type = *(ushort*)(st + ModeAt) & S_IFMT;
        size = *(long*)(st + SizeAt);
        return true;
    }

    public static int Open(ReadOnlySpan<byte> path)
    {
        byte* p = stackalloc byte[path.Length + 1];
        path.CopyTo(new Span<byte>(p, path.Length));
        p[path.Length] = 0;
        return open(p, O_RDONLY | O_CLOEXEC);
    }

    public static byte[]? ReadAll(ReadOnlySpan<byte> path)
    {
        int fd = Open(path);
        if (fd < 0) return null;
        try
        {
            if (!Stat(fd, out int t, out long size) || t != S_IFREG) return null;
            var a = new byte[size];
            int got = 0;
            fixed (byte* p = a)
                while (got < a.Length)
                {
                    nint n = read(fd, p + got, a.Length - got);
                    if (n <= 0) break;
                    got += (int)n;
                }
            return got == a.Length ? a : a[..got];
        }
        finally { close(fd); }
    }

    public static void WriteAll(int fd, ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
        {
            nint off = 0;
            while (off < data.Length)
            {
                nint n = write(fd, p + off, data.Length - off);
                if (n < 0)
                {
                    if (Marshal.GetLastSystemError() == 4) continue; // EINTR
                    _exit(fd == 1 ? 0 : 2);                          // EPIPE: reader went away
                }
                off += n;
            }
        }
    }

    public static void Error(string msg) =>
        WriteAll(2, System.Text.Encoding.UTF8.GetBytes("dg: " + msg + "\n"));

    public static void RaiseFdLimit()
    {
        ulong* l = stackalloc ulong[2];
        if (getrlimit(FdLimit, l) != 0) return;
        ulong want = Math.Min(l[1], 10240UL);
        if (l[0] < want) { l[0] = want; setrlimit(FdLimit, l); }
    }
}
