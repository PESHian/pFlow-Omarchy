using PFlow.Core;
using Tmds.DBus.Protocol;

namespace PFlow.Linux.Input;

public interface IPortalShortcutsTransport : IDisposable
{
    event Action<string, ulong>? Activated;
    event Action<string, ulong>? Deactivated;

    Task<string> CreateSessionAsync(CancellationToken cancel);
    Task BindShortcutAsync(string sessionHandle, string shortcutId, string description, string preferredTrigger, CancellationToken cancel);
}

/// Fallback activation source via xdg-desktop-portal GlobalShortcuts for user-local installs without pflow-keyd.
public sealed class PortalShortcutListener : IActivationKeySource
{
    public const string ShortcutId = "pflow-dictate";

    readonly IPortalShortcutsTransport transport;
    readonly TroubleshootingLog? log;
    string? sessionHandle;
    bool disposed;

    public event Action<long>? KeyDown;
    public event Action<long>? KeyUp;
    public event Action<long>? ChordAborted { add { } remove { } }

    public PortalShortcutListener(IPortalShortcutsTransport? transport = null, TroubleshootingLog? log = null)
    {
        this.transport = transport ?? new DBusPortalShortcutsTransport();
        this.log = log;
        this.transport.Activated += OnActivated;
        this.transport.Deactivated += OnDeactivated;
    }

    public async Task StartAsync(uint initialEvdevCode, bool hasAltGr, CancellationToken cancel)
    {
        string trigger = PreferredTriggerFor(initialEvdevCode, hasAltGr);
        sessionHandle = await transport.CreateSessionAsync(cancel);
        await transport.BindShortcutAsync(sessionHandle, ShortcutId, "Hold to dictate with pFlow", trigger, cancel);
        log?.Append("portal global shortcut bound");
    }

    public async Task<bool> SetKeyAsync(uint evdevCode, bool hasAltGr, CancellationToken cancel)
    {
        if (LinuxActivationKeys.Refusal(evdevCode, hasAltGr) != null) return false;
        if (sessionHandle == null) return false;
        await transport.BindShortcutAsync(sessionHandle, ShortcutId, "Hold to dictate with pFlow", PreferredTriggerFor(evdevCode, hasAltGr), cancel);
        return true;
    }

    public Task<LearnKeyResult> LearnOneKeyAsync(bool hasAltGr, CancellationToken cancel) =>
        Task.FromResult(new LearnKeyResult(
            LearnKeyStatus.Unavailable,
            Message: "Change your shortcut in your desktop's Global Shortcuts dialog when the key helper is off."));

    public Task CancelLearnAsync(CancellationToken cancel) => Task.CompletedTask;

    void OnActivated(string id, ulong timestamp)
    {
        if (!string.Equals(id, ShortcutId, StringComparison.Ordinal)) return;
        KeyDown?.Invoke(timestamp > 0 ? (long)timestamp : Environment.TickCount64);
    }

    void OnDeactivated(string id, ulong timestamp)
    {
        if (!string.Equals(id, ShortcutId, StringComparison.Ordinal)) return;
        KeyUp?.Invoke(timestamp > 0 ? (long)timestamp : Environment.TickCount64);
    }

    internal static string PreferredTriggerFor(uint evdevCode, bool hasAltGr)
    {
        if (LinuxActivationKeys.Refusal(evdevCode, hasAltGr) != null) return "F8";
        return evdevCode switch {
            >= LinuxActivationKeys.KeyF1 and <= LinuxActivationKeys.KeyF10 => "F" + (evdevCode - LinuxActivationKeys.KeyF1 + 1),
            LinuxActivationKeys.KeyF11 => "F11",
            LinuxActivationKeys.KeyF12 => "F12",
            >= LinuxActivationKeys.KeyF13 and <= LinuxActivationKeys.KeyF24 => "F" + (evdevCode - LinuxActivationKeys.KeyF13 + 13),
            _ => "F8",
        };
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        transport.Activated -= OnActivated;
        transport.Deactivated -= OnDeactivated;
        transport.Dispose();
    }
}

sealed class DBusPortalShortcutsTransport : IPortalShortcutsTransport
{
    const string PortalBus = "org.freedesktop.portal.Desktop";
    const string PortalPath = "/org/freedesktop/portal/desktop";
    const string GlobalShortcutsIface = "org.freedesktop.portal.GlobalShortcuts";
    const string RequestIface = "org.freedesktop.portal.Request";

    DBusConnection? connection;
    IDisposable? activatedSub;
    IDisposable? deactivatedSub;

    public event Action<string, ulong>? Activated;
    public event Action<string, ulong>? Deactivated;

    public async Task<string> CreateSessionAsync(CancellationToken cancel)
    {
        string? address = DBusAddress.Session;
        if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("No D-Bus session address.");

        connection = new DBusConnection(address);
        await connection.ConnectAsync();

        string token = $"pflow_{Guid.NewGuid():N}";
        string sessionToken = $"pflow_sess_{Guid.NewGuid():N}";
        string requestPath = ExpectedRequestPath(connection.UniqueName!, token);

        var responseTcs = new TaskCompletionSource<(uint Code, string? SessionHandle)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reqSub = await connection.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Sender = PortalBus,
                Path = requestPath,
                Interface = RequestIface,
                Member = "Response",
            },
            ReadCreateSessionResponse,
            (Notification<(uint Code, string? SessionHandle)> note) => {
                if (note.HasValue) responseTcs.TrySetResult(note.Value);
                else if (note.IsCompletion) responseTcs.TrySetException(new InvalidOperationException($"Portal request closed ({note.CompletionReason})."));
            },
            emitOnCapturedContext: false,
            ObserverFlags.None);

        var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(PortalBus, PortalPath, GlobalShortcutsIface, "CreateSession", "a{sv}");
        var options = new Dict<string, VariantValue> {
            ["handle_token"] = token,
            ["session_handle_token"] = sessionToken,
        };
        writer.WriteDictionary(options);
        await connection.CallMethodAsync(writer.CreateMessage());

        var (code, handle) = await responseTcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel);
        if (code != 0 || string.IsNullOrEmpty(handle)) {
            throw new InvalidOperationException($"GlobalShortcuts CreateSession declined (code={code}).");
        }

        activatedSub = await connection.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Sender = PortalBus,
                Path = PortalPath,
                Interface = GlobalShortcutsIface,
                Member = "Activated",
            },
            ReadShortcutSignal,
            (Notification<(string Session, string Id, ulong Timestamp)> note) => {
                if (note.HasValue && note.Value.Session == handle) Activated?.Invoke(note.Value.Id, note.Value.Timestamp);
            },
            emitOnCapturedContext: false,
            ObserverFlags.None);

        deactivatedSub = await connection.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Sender = PortalBus,
                Path = PortalPath,
                Interface = GlobalShortcutsIface,
                Member = "Deactivated",
            },
            ReadShortcutSignal,
            (Notification<(string Session, string Id, ulong Timestamp)> note) => {
                if (note.HasValue && note.Value.Session == handle) Deactivated?.Invoke(note.Value.Id, note.Value.Timestamp);
            },
            emitOnCapturedContext: false,
            ObserverFlags.None);

        return handle;
    }

    public async Task BindShortcutAsync(string sessionHandle, string shortcutId, string description, string preferredTrigger, CancellationToken cancel)
    {
        if (connection == null) throw new InvalidOperationException("Portal session is not open.");
        string token = $"pflow_bind_{Guid.NewGuid():N}";
        string requestPath = ExpectedRequestPath(connection.UniqueName!, token);

        var responseTcs = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reqSub = await connection.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Sender = PortalBus,
                Path = requestPath,
                Interface = RequestIface,
                Member = "Response",
            },
            static (Message msg, object? _) => msg.GetBodyReader().ReadUInt32(),
            (Notification<uint> note) => {
                if (note.HasValue) responseTcs.TrySetResult(note.Value);
                else if (note.IsCompletion) responseTcs.TrySetException(new InvalidOperationException($"Portal bind closed ({note.CompletionReason})."));
            },
            emitOnCapturedContext: false,
            ObserverFlags.None);

        var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(PortalBus, PortalPath, GlobalShortcutsIface, "BindShortcuts", "oa(sa{sv})sa{sv}");
        writer.WriteObjectPath(sessionHandle);
        var arr = writer.WriteArrayStart(DBusType.Struct);
        writer.WriteStructureStart();
        writer.WriteString(shortcutId);
        writer.WriteDictionary(new Dict<string, VariantValue> {
            ["description"] = description,
            ["preferred_trigger"] = preferredTrigger,
        });
        writer.WriteArrayEnd(arr);
        writer.WriteString("");
        writer.WriteDictionary(new Dict<string, VariantValue> {
            ["handle_token"] = token,
        });
        await connection.CallMethodAsync(writer.CreateMessage());

        uint rc = await responseTcs.Task.WaitAsync(TimeSpan.FromSeconds(30), cancel);
        if (rc != 0) throw new InvalidOperationException($"GlobalShortcuts BindShortcuts declined (code={rc}).");
    }

    static string ExpectedRequestPath(string uniqueName, string token)
    {
        string sender = uniqueName.TrimStart(':').Replace('.', '_');
        return $"/org/freedesktop/portal/desktop/request/{sender}/{token}";
    }

    static (uint Code, string? SessionHandle) ReadCreateSessionResponse(Message msg, object? _)
    {
        var reader = msg.GetBodyReader();
        uint code = reader.ReadUInt32();
        var results = reader.ReadDictionaryOfStringToVariantValue();
        string? handle = results.TryGetValue("session_handle", out var v) ? v.GetString() : null;
        return (code, handle);
    }

    static (string Session, string Id, ulong Timestamp) ReadShortcutSignal(Message msg, object? _)
    {
        var reader = msg.GetBodyReader();
        string session = reader.ReadObjectPathAsString();
        string id = reader.ReadString();
        ulong ts = reader.ReadUInt64();
        return (session, id, ts);
    }

    public void Dispose()
    {
        activatedSub?.Dispose();
        deactivatedSub?.Dispose();
        connection?.Dispose();
    }
}
