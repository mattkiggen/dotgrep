using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
[assembly: DisableRuntimeMarshalling]
namespace CGrep;

/// Thin libc bindings (macOS arm64 struct layouts). All blittable, so calls are direct.
static unsafe class Native
{
    const string C = "libSystem";
    [DllImport(C)] public static extern int open(byte* path, int flags);
    [DllImport(C)] public static extern int openat(int dir, byte* path, int flags);
    [DllImport(C)] public static extern nint read(int fd, byte* buf, nint n);
    [DllImport(C)] public static extern nint pread(int fd, byte* buf, nint n, long off);
    [DllImport(C)] public static extern nint write(int fd, byte* buf, nint n);
    [DllImport(C)] public static extern int close(int fd);
    [DllImport(C)] public static extern int isatty(int fd);
    [DllImport(C)] public static extern int fstat(int fd, byte* st);
    [DllImport(C)] public static extern void* mmap(void* addr, nint len, int prot, int flags, int fd, long off);
    [DllImport(C)] public static extern int munmap(void* addr, nint len);
    [DllImport(C)] public static extern void* fdopendir(int fd);
    [DllImport(C)] public static extern byte* readdir(void* dir);
    [DllImport(C)] public static extern int closedir(void* dir);
    [DllImport(C)] public static extern int getrlimit(int r, ulong* lim);
    [DllImport(C)] public static extern int setrlimit(int r, ulong* lim);
    [DllImport(C)] public static extern void _exit(int code);

    [DllImport(C)] static extern int sysctlbyname(byte* name, void* old, nuint* len, void* neu, nuint n);
    public static int PerformanceCores()
    {
        int n = 0; nuint len = 4;
        fixed (byte* p = "hw.perflevel0.physicalcpu\0"u8) return sysctlbyname(p, &n, &len, null, 0) == 0 ? n : 0;
    }

    public const int O_RDONLY = 0, O_NONBLOCK = 4, O_CLOEXEC = 0x1000000, O_DIRECTORY = 0x100000;
    public const int DT_DIR = 4, DT_REG = 8;
    public const int S_IFMT = 0xF000, S_IFDIR = 0x4000, S_IFREG = 0x8000;

    public static bool Stat(int fd, out int type, out long size)
    {
        byte* st = stackalloc byte[256];
        type = 0; size = 0;
        if (fstat(fd, st) != 0) return false;
        type = *(ushort*)(st + 4) & S_IFMT;
        size = *(long*)(st + 96);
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
        WriteAll(2, System.Text.Encoding.UTF8.GetBytes("cgrep: " + msg + "\n"));

    public static void RaiseFdLimit()
    {
        ulong* l = stackalloc ulong[2];
        if (getrlimit(8, l) != 0) return;
        ulong want = Math.Min(l[1], 10240UL);
        if (l[0] < want) { l[0] = want; setrlimit(8, l); }
    }
}
