using System.Net.Sockets;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Insertion;

// Two active-window snapshots cannot see a switch away and back. Listen only
// during the take. Missing compositor events are not evidence of a switch.
internal sealed class HyprlandFocusWatch(long window) : IDisposable
{
    readonly Socket socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    public volatile bool Lost;

    public static HyprlandFocusWatch? Start(long window)
    {
        string? dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        string? instance = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        if (window <= 0 || string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(instance)) return null;
        var watch = new HyprlandFocusWatch(window);
        try {
            watch.socket.Connect(new UnixDomainSocketEndPoint(Path.Combine(dir, "hypr", instance, ".socket2.sock")));
            _ = watch.ListenAsync();
            return watch;
        } catch (Exception ex) when (ex is SocketException or ArgumentException) {
            watch.Dispose();
            return null;
        }
    }

    async Task ListenAsync()
    {
        try {
            using var reader = new StreamReader(new NetworkStream(socket));
            while (await reader.ReadLineAsync() is string line) {
                if (Changed(line, window)) {
                    Lost = true;
                    return;
                }
            }
        } catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    internal static bool Changed(string line, long window)
    {
        const string prefix = "activewindowv2>>";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
        string address = line[prefix.Length..];
        long id = LinuxDesktopSession.ParseHexWindowId(address);
        return address.Length == 0 || (id > 0 && id != window);
    }

    public void Dispose() => socket.Dispose();
}
