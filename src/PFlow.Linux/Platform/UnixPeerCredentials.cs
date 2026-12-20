using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace PFlow.Linux.Platform;

public readonly record struct UnixPeerCred(int Pid, uint Uid, uint Gid);

public static class UnixPeerCredentials
{
    const int SolSocket = 1;
    const int SoPeerCred = 17;

    [StructLayout(LayoutKind.Sequential)]
    struct Ucred
    {
        public int Pid;
        public uint Uid;
        public uint Gid;
    }

    public static bool TryGetPeerCred(Socket socket, out UnixPeerCred cred)
    {
        cred = default;
        if (!OperatingSystem.IsLinux()) return false;
        int fd = checked((int)socket.Handle);
        Ucred raw = default;
        int len = Marshal.SizeOf<Ucred>();
        if (getsockopt(fd, SolSocket, SoPeerCred, ref raw, ref len) != 0 || raw.Pid <= 0) {
            return false;
        }
        cred = new UnixPeerCred(raw.Pid, raw.Uid, raw.Gid);
        return true;
    }

    // SO_PEERPIDFD pins the process that connected, including if its numeric
    // PID was since recycled. Never fall back to sending a signal by number.
    internal static void TerminatePeer(Socket socket, Func<bool> stillReplaced)
    {
        const int SoPeerPidFd = 77, SigTerm = 15;
        Span<byte> fd = stackalloc byte[sizeof(int)];
        try {
            if (socket.GetRawSocketOption(SolSocket, SoPeerPidFd, fd) != fd.Length) return;
            using var peer = new Microsoft.Win32.SafeHandles.SafeFileHandle(BitConverter.ToInt32(fd), true);
            if (!peer.IsInvalid && stillReplaced()) pidfd_send_signal(peer, SigTerm, 0, 0);
        } catch (SocketException) { } // No SO_PEERPIDFD on older kernels.
        catch (EntryPointNotFoundException) { }
    }

    [DllImport("libc")]
    static extern int pidfd_send_signal(Microsoft.Win32.SafeHandles.SafeFileHandle pidfd, int signal, nint info, uint flags);

    public static string? ReadProcessExe(int pid)
    {
        if (pid <= 0 || !OperatingSystem.IsLinux()) return null;
        byte[] buf = new byte[4096];
        nint n = readlink($"/proc/{pid}/exe", buf, buf.Length);
        if (n <= 0 || n >= buf.Length) return null;
        return Encoding.UTF8.GetString(buf, 0, (int)n);
    }

    public static uint CurrentUid() => OperatingSystem.IsLinux() ? geteuid() : 0;

    /// Returns a validated private runtime directory ($XDG_RUNTIME_DIR, mode 0700, owned by current UID).
    /// Never falls back to /tmp so another local user cannot pre-create the socket directory.
    public static string? ResolveVerifiedRuntimeDirectory(Func<string, string?>? getEnv = null)
    {
        var env = getEnv ?? Environment.GetEnvironmentVariable;
        string? raw = env("XDG_RUNTIME_DIR");
        if (string.IsNullOrWhiteSpace(raw) || raw[0] != '/' || raw.Contains('\0')) return null;
        foreach (string seg in raw.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (seg == "..") return null;
        }
        string full = Path.GetFullPath(raw);
        if (!Directory.Exists(full)) return null;
        if (OperatingSystem.IsLinux()) {
            var mode = File.GetUnixFileMode(full);
            const UnixFileMode forbidden = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                           UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((mode & forbidden) != 0) return null;
        }
        return full;
    }

    [DllImport("libc", SetLastError = true)]
    static extern int getsockopt(int sockfd, int level, int optname, ref Ucred optval, ref int optlen);

    [DllImport("libc", SetLastError = true)]
    static extern nint readlink([MarshalAs(UnmanagedType.LPUTF8Str)] string pathname, byte[] buf, nint bufsiz);

    [DllImport("libc", SetLastError = false)]
    static extern uint geteuid();
}
