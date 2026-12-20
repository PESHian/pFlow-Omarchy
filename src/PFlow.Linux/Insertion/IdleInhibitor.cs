using Tmds.DBus.Protocol;

namespace PFlow.Linux.Insertion;

/// One private bus owner per take. Both GNOME and Omarchy drop its idle
/// inhibition on disconnect, including a quit or crash during acquisition.
internal sealed class IdleInhibitor : IDisposable
{
    const string Service = "org.freedesktop.ScreenSaver";
    readonly Timer ceiling;
    IDisposable? owner;

    internal IdleInhibitor(IDisposable owner, TimeSpan limit)
    {
        this.owner = owner;
        ceiling = new Timer(_ => Dispose(), null, Timeout.Infinite, Timeout.Infinite);
        ceiling.Change(limit, Timeout.InfiniteTimeSpan);
    }

    public static IDisposable? Hold()
    {
        try {
            if (DBusAddress.Session is not { Length: > 0 } address) return null;
            var bus = new DBusConnection(address);
            // The recorder caps audio at two hours. Allow final recognition too.
            var lease = new IdleInhibitor(bus, TimeSpan.FromMinutes(130));
            _ = lease.RequestAsync(bus);
            return lease;
        } catch {
            return null; // Missing session bus must never block recording.
        }
    }

    async Task RequestAsync(DBusConnection bus)
    {
        try {
            await bus.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            var writer = bus.GetMessageWriter();
            writer.WriteMethodCallHeader(Service, "/org/freedesktop/ScreenSaver", Service, "Inhibit", "ss");
            writer.WriteString("pFlow");
            writer.WriteString("Dictation");
            await bus.CallMethodAsync(writer.CreateMessage(),
                static (Message msg, object? _) => msg.GetBodyReader().ReadUInt32()).WaitAsync(TimeSpan.FromSeconds(3));
        } catch {
            Dispose();
        }
    }

    public void Dispose()
    {
        ceiling.Dispose();
        Interlocked.Exchange(ref owner, null)?.Dispose();
    }
}
