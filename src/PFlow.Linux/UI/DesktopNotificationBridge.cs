using PFlow.Core;
using Tmds.DBus.Protocol;

namespace PFlow.Linux.UI;

public interface ICopyCardNotifier : IDisposable
{
    event Action<string?>? OpenCardRequested;
    event Action? NotificationClosed;
    Task<bool> NotifyKeptWordsAsync(string title, string body, CancellationToken cancel = default);
    Task<bool> NotifyActionsAsync(string title, string body, Dictionary<string, Action> actions) => Task.FromResult(false);
    Task CloseAsync(CancellationToken cancel = default);
}

/// Sends a desktop notification over org.freedesktop.Notifications when no non-focusing overlay
/// surface is available (GNOME Wayland with XWayland disabled) and opens pFlow's Copy card on tap.
/// Never places dictated words in the notification summary or body.
public sealed class DesktopNotificationBridge : ICopyCardNotifier
{
    const string ServiceName = "org.freedesktop.Notifications";
    const string ObjectPath = "/org/freedesktop/Notifications";
    const string InterfaceName = "org.freedesktop.Notifications";
    const string ActionDefault = "default";
    const string ActionShowWords = "show-words";
    internal const int ExpireTimeoutMs = 0;

    internal static IReadOnlyDictionary<string, byte> BuildNotificationHints() =>
        new Dictionary<string, byte> {
            ["urgency"] = 1,
        };

    readonly TroubleshootingLog? log;
    readonly SemaphoreSlim gate = new(1);
    readonly object stateSync = new();

    DBusConnection? conn;
    IDisposable? activationTokenSub;
    IDisposable? actionSub;
    IDisposable? closedSub;
    uint lastNotificationId;
    string? pendingActivationToken;
    bool disposed;

    public event Action<string?>? OpenCardRequested;
    public event Action? NotificationClosed;

    public DesktopNotificationBridge(TroubleshootingLog? log = null)
    {
        this.log = log;
    }

    Dictionary<string, Action>? callbacks;

    public Task<bool> NotifyKeptWordsAsync(string title, string body, CancellationToken cancel = default) =>
        NotifyAsync(title, body, null, cancel);

    public Task<bool> NotifyActionsAsync(string title, string body, Dictionary<string, Action> actions) =>
        NotifyAsync(title, body, actions, default);

    async Task<bool> NotifyAsync(string title, string body, Dictionary<string, Action>? buttons, CancellationToken cancel)
    {
        if (disposed) return false;
        await gate.WaitAsync(cancel);
        try {
            if (disposed) return false;
            if (!await EnsureConnectedAsync(cancel)) return false;

            uint replacesId;
            lock (stateSync) replacesId = lastNotificationId;

            var writer = conn!.GetMessageWriter();
            writer.WriteMethodCallHeader(ServiceName, ObjectPath, InterfaceName, "Notify", "susssasa{sv}i");
            writer.WriteString("pFlow");
            writer.WriteUInt32(replacesId);
            writer.WriteString("");
            writer.WriteString(title);
            writer.WriteString(body);

            var actions = writer.WriteArrayStart(DBusType.String);
            Dictionary<string, Action>? handlers = null;
            if (buttons == null) {
                writer.WriteString(ActionDefault);
                writer.WriteString("Show words");
                writer.WriteString(ActionShowWords);
                writer.WriteString("Show words");
            } else {
                handlers = new();
                foreach (var (label, action) in buttons) {
                    string key = Guid.NewGuid().ToString("N");
                    handlers.Add(key, action);
                    writer.WriteString(key);
                    writer.WriteString(label);
                }
            }
            writer.WriteArrayEnd(actions);

            var hints = writer.WriteDictionaryStart();
            foreach (var (key, value) in BuildNotificationHints()) {
                writer.WriteDictionaryEntryStart();
                writer.WriteString(key);
                writer.WriteVariantByte(value);
            }
            writer.WriteDictionaryEnd(hints);

            writer.WriteInt32(ExpireTimeoutMs);

            uint id = await conn.CallMethodAsync(
                writer.CreateMessage(),
                static (Message msg, object? _) => msg.GetBodyReader().ReadUInt32()).WaitAsync(cancel);

            if (id == 0) return false;
            lock (stateSync) { RecordNotificationId(id); callbacks = handlers; }
            return true;
        } catch (Exception ex) {
            log?.Append($"desktop notification failed: {ex.GetType().Name}");
            return false;
        } finally {
            gate.Release();
        }
    }

    public async Task CloseAsync(CancellationToken cancel = default)
    {
        uint id;
        lock (stateSync) {
            id = lastNotificationId;
            lastNotificationId = 0;
            pendingActivationToken = null;
        }
        if (id == 0 || disposed) return;

        await gate.WaitAsync(cancel);
        try {
            if (conn == null || disposed) return;
            var writer = conn.GetMessageWriter();
            writer.WriteMethodCallHeader(ServiceName, ObjectPath, InterfaceName, "CloseNotification", "u");
            writer.WriteUInt32(id);
            await conn.CallMethodAsync(writer.CreateMessage()).WaitAsync(cancel);
        } catch {
        } finally {
            gate.Release();
        }
    }

    async Task<bool> EnsureConnectedAsync(CancellationToken cancel)
    {
        if (conn != null) return true;
        string? addr = DBusAddress.Session;
        if (string.IsNullOrWhiteSpace(addr)) return false;

        var c = new DBusConnection(addr);
        await c.ConnectAsync().AsTask().WaitAsync(cancel);

        activationTokenSub = await c.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Sender = ServiceName,
                Path = ObjectPath,
                Interface = InterfaceName,
                Member = "ActivationToken",
            },
            static (Message msg, object? _) => {
                var r = msg.GetBodyReader();
                uint id = r.ReadUInt32();
                string token = r.ReadString();
                return (Id: id, Token: token);
            },
            note => {
                if (!note.HasValue) return;
                HandleActivationToken(note.Value.Id, note.Value.Token);
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(cancel);

        actionSub = await c.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Sender = ServiceName,
                Path = ObjectPath,
                Interface = InterfaceName,
                Member = "ActionInvoked",
            },
            static (Message msg, object? _) => {
                var r = msg.GetBodyReader();
                uint id = r.ReadUInt32();
                string key = r.ReadString();
                return (Id: id, ActionKey: key);
            },
            note => {
                if (!note.HasValue) return;
                HandleActionInvoked(note.Value.Id, note.Value.ActionKey);
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(cancel);

        closedSub = await c.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Sender = ServiceName,
                Path = ObjectPath,
                Interface = InterfaceName,
                Member = "NotificationClosed",
            },
            static (Message msg, object? _) => {
                var r = msg.GetBodyReader();
                uint id = r.ReadUInt32();
                uint reason = r.ReadUInt32();
                return (Id: id, Reason: reason);
            },
            note => {
                if (!note.HasValue) return;
                HandleNotificationClosed(note.Value.Id, note.Value.Reason);
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(cancel);

        conn = c;
        return true;
    }

    internal void RecordNotificationId(uint id)
    {
        lock (stateSync) {
            lastNotificationId = id;
            pendingActivationToken = null;
        }
    }

    internal void HandleActivationToken(uint id, string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;
        lock (stateSync) {
            if (lastNotificationId != 0 && id == lastNotificationId) {
                pendingActivationToken = token;
            }
        }
    }

    internal void HandleActionInvoked(uint id, string actionKey)
    {
        string? token = null;
        Action? invoke = null;
        bool matched;
        lock (stateSync) {
            if (id == 0 || id != lastNotificationId) return;
            if (callbacks != null) callbacks.TryGetValue(actionKey, out invoke);
            matched = callbacks == null && actionKey is ActionDefault or ActionShowWords;
            if (matched) {
                token = pendingActivationToken;
                pendingActivationToken = null;
            }
        }
        invoke?.Invoke();
        if (matched) {
            OpenCardRequested?.Invoke(token);
        }
    }

    internal void HandleNotificationClosed(uint id, uint reason)
    {
        bool matched;
        lock (stateSync) {
            matched = lastNotificationId != 0 && id == lastNotificationId;
            if (matched) {
                lastNotificationId = 0;
                pendingActivationToken = null;
            }
        }
        if (matched) {
            NotificationClosed?.Invoke();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        // Close any active notification on Quit before disconnecting from the session bus.
        try { CloseAsync().Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        disposed = true;
        try { activationTokenSub?.Dispose(); } catch { }
        try { actionSub?.Dispose(); } catch { }
        try { closedSub?.Dispose(); } catch { }
        try { conn?.Dispose(); } catch { }
        gate.Dispose();
    }
}
