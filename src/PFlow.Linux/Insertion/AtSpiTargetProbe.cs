using PFlow.Core;
using Tmds.DBus.Protocol;

namespace PFlow.Linux.Insertion;

/// Exact AtspiRole and AtspiStateType integer constants from at-spi2-core (atspi-constants.h).
public static class AtSpiRoles
{
    public const int Invalid = 0;
    public const int CheckMenuItem = 8;
    public const int ComboBox = 11;
    public const int Menu = 33;
    public const int MenuBar = 34;
    public const int MenuItem = 35;
    public const int Panel = 38;
    public const int PasswordText = 40;
    public const int PopupMenu = 41;
    public const int RadioMenuItem = 45;
    public const int Terminal = 60;
    public const int Text = 61;
    public const int Unknown = 67;
    public const int Paragraph = 73;
    public const int EditBar = 77;
    public const int Entry = 79;
    public const int DocumentFrame = 82;
    public const int Section = 85;
    public const int DocumentSpreadsheet = 92;
    public const int DocumentText = 94;
    public const int DocumentWeb = 95;
    public const int DocumentEmail = 96;

    public const int StateDefunct = 6;
    public const int StateEditable = 7;
    public const int StateEnabled = 8;
    public const int StateFocused = 12;
    public const int StateSensitive = 24;
    public const int StateReadOnly = 43;

    public static bool IsEditableTextRole(int role) => role is
        Text or Entry or Paragraph or EditBar or ComboBox or Section or
        DocumentFrame or DocumentSpreadsheet or DocumentText or DocumentWeb or DocumentEmail;

    public static bool IsMenuRole(int role) => role is
        Menu or MenuBar or MenuItem or PopupMenu or CheckMenuItem or RadioMenuItem;

    public static bool HasState(uint[] states, int state)
    {
        if (state < 0) return false;
        int word = state >> 5;
        int bit = state & 31;
        return word < states.Length && (states[word] & (1u << bit)) != 0;
    }
}

// Order callbacks from the two buses without depending on elapsed time.
public sealed record WindowActivation(string Sender, string Path, long Order)
{
    static long sequence;
    internal static long NextOrder() => Interlocked.Increment(ref sequence);
}

internal sealed class AccessibleField
{
    public volatile bool Lost;
}

public sealed record TargetAccessibilitySnapshot(
    bool Available,
    bool Confirmed,
    int Role,
    bool Editable,
    bool ReadOnly,
    bool IsPassword,
    bool IsTerminal,
    string? ElementClass,
    string? AppName,
    string? Reason = null,
    bool IsMenu = false,
    int SenderPid = 0,
    FieldState? CaretText = null,
    bool HasSelection = false,
    WindowActivation? Activation = null)
{
    internal AccessibleField? Field { get; init; }
    internal HashSet<AccessibleField>? UnfocusedFields { get; init; }
    public static TargetAccessibilitySnapshot Unavailable(string reason) =>
        new(false, false, AtSpiRoles.Unknown, false, false, false, false, null, null, reason);

    public static TargetAccessibilitySnapshot ConfirmedEditableText(
        int role = AtSpiRoles.Text,
        string? appName = null,
        string? elementClass = null,
        int senderPid = 0,
        FieldState? caretText = null) =>
        new(true, true, role, Editable: true, ReadOnly: false, IsPassword: false, IsTerminal: false, elementClass, appName, null, false, senderPid, caretText);
}

public interface IAtSpiTargetProbe
{
    long WindowActivationGeneration => 0;
    TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = CallDeadline.Default);
}

internal sealed record AtSpiObjectInfo(
    int Role,
    uint[] States,
    IReadOnlyDictionary<string, string> Attributes,
    string? AppName,
    FieldState? CaretText = null,
    bool HasSelection = false);

internal interface IAtSpiTransport : IDisposable
{
    event Action<string, string, bool>? FocusChanged;
    event Action<string, string, bool>? WindowActivationChanged;
    event Action<string>? SenderDisconnected;

    Task<bool> StartAsync(CancellationToken cancel);
    Task<int?> GetSenderPidAsync(string sender, CancellationToken cancel);
    Task<AtSpiObjectInfo?> InspectObjectAsync(string sender, string path, CancellationToken cancel);
    Task<bool> WakeAppByPidAsync(int pid, CancellationToken cancel) => Task.FromResult(false);
}

/// Tracks AT-SPI2 focus events over D-Bus without walking the desktop tree, enables org.a11y.Status,
/// and live-verifies the focused object for the active window's PID. Never reads field text or window titles.
public sealed class AtSpiTargetProbe : IAtSpiTargetProbe, IDisposable
{
    readonly record struct CachedFocus(string Sender, string Path, int Pid);

    readonly IAtSpiTransport transport;
    readonly bool checkOs;
    readonly object sync = new();
    readonly Dictionary<string, int> senderToPid = new(StringComparer.Ordinal);
    readonly Dictionary<string, AccessibleField> fields = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> focusBySender = new(StringComparer.Ordinal);
    readonly Dictionary<int, CachedFocus> focusByPid = new();
    readonly HashSet<string> resolvingSenders = new(StringComparer.Ordinal);
    readonly Dictionary<int, long> lastWakeMsByPid = new();
    readonly List<CachedFocus> recentFocus = [];
    const long WakeRetryIntervalMs = 500;
    const int MaxRecentFocus = 4;

    Task<bool>? startTask;
    bool disposed;
    int focusEventCount;
    long windowActivationGeneration;
    WindowActivation? activeWindow;

    public int FocusEventCount => Volatile.Read(ref focusEventCount);
    public long WindowActivationGeneration => Volatile.Read(ref windowActivationGeneration);
    public string? DiagnosticNote => (transport as DBusAtSpiTransport)?.LastDiagnostic;

    public AtSpiTargetProbe(TroubleshootingLog? log = null) : this(new DBusAtSpiTransport(log), checkOs: true) { }

    internal AtSpiTargetProbe(IAtSpiTransport transport, bool checkOs = false)
    {
        this.transport = transport;
        this.checkOs = checkOs;
        this.transport.FocusChanged += OnFocusChanged;
        this.transport.WindowActivationChanged += OnWindowActivationChanged;
        this.transport.SenderDisconnected += OnSenderDisconnected;
    }

    public Task<bool> StartAsync(CancellationToken cancel = default)
    {
        if (disposed) return Task.FromResult(false);
        if (checkOs && !OperatingSystem.IsLinux()) return Task.FromResult(false);

        Task<bool> task;
        lock (sync) {
            if (startTask == null || (startTask.IsCompleted && (!startTask.IsCompletedSuccessfully || !startTask.Result))) {
                startTask = StartTransportInternalAsync(cancel);
            }
            task = startTask;
        }
        return task;
    }

    async Task<bool> StartTransportInternalAsync(CancellationToken cancel)
    {
        try {
            return await transport.StartAsync(cancel);
        } catch {
            return false;
        }
    }

    public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = CallDeadline.Default)
    {
        if (disposed) return TargetAccessibilitySnapshot.Unavailable("atspi-disposed");
        if (checkOs && !OperatingSystem.IsLinux()) {
            return TargetAccessibilitySnapshot.Unavailable("not-linux");
        }

        try {
            var task = Task.Run(() => ProbeInternalAsync(expectedPid, timeoutMs));
            if (!task.Wait(timeoutMs + 100)) {
                return TargetAccessibilitySnapshot.Unavailable("atspi-timeout");
            }
            return task.Result;
        } catch (Exception ex) {
            return TargetAccessibilitySnapshot.Unavailable(ex.GetType().Name);
        }
    }

    async Task<TargetAccessibilitySnapshot> ProbeInternalAsync(int? expectedPid, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        bool started = await StartAsync(cts.Token);
        if (!started) return TargetAccessibilitySnapshot.Unavailable("atspi-unavailable");

        List<CachedFocus> candidates = await ResolveCandidatesAsync(expectedPid, cts.Token);
        if (candidates.Count == 0) {
            await TryWakeAsync(expectedPid ?? 0, cts.Token);
            return TargetAccessibilitySnapshot.Unavailable(
                expectedPid is > 0 ? "atspi-no-focused-object-for-pid" : "atspi-no-focused-object");
        }

        AtSpiObjectInfo? info = null;
        HashSet<AccessibleField>? unfocused = null;
        CachedFocus? matchedCandidate = null;
        string lastFailReason = "atspi-inspect-failed";
        foreach (var candidate in candidates) {
            AtSpiObjectInfo? probeInfo;
            try {
                probeInfo = await transport.InspectObjectAsync(candidate.Sender, candidate.Path, cts.Token);
            } catch (OperationCanceledException) {
                return TargetAccessibilitySnapshot.Unavailable("atspi-deadline");
            } catch {
                lastFailReason = "atspi-inspect-failed";
                continue;
            }

            if (probeInfo == null) {
                lastFailReason = "atspi-inspect-failed";
                continue;
            }

            bool focused = AtSpiRoles.HasState(probeInfo.States, AtSpiRoles.StateFocused);
            bool defunct = AtSpiRoles.HasState(probeInfo.States, AtSpiRoles.StateDefunct);
            if (!focused || defunct) {
                if (!focused && !defunct && probeInfo.States.Length > 0) {
                    lock (sync) {
                        if (focusBySender.GetValueOrDefault(candidate.Sender) == candidate.Path &&
                            fields.TryGetValue(candidate.Sender, out var fieldAtPath))
                            (unfocused ??= []).Add(fieldAtPath);
                    }
                }
                lastFailReason = "atspi-focus-stale";
                continue;
            }

            info = probeInfo;
            matchedCandidate = candidate;
            break;
        }

        if (info == null) {
            if (lastFailReason == "atspi-focus-stale") {
                await TryWakeAsync(expectedPid ?? 0, cts.Token);
            }
            return TargetAccessibilitySnapshot.Unavailable(lastFailReason) with { UnfocusedFields = unfocused };
        }

        bool editable = AtSpiRoles.HasState(info.States, AtSpiRoles.StateEditable);
        bool readOnly = AtSpiRoles.HasState(info.States, AtSpiRoles.StateReadOnly) ||
            (info.Attributes.TryGetValue("readonly", out string? roAttr) &&
             string.Equals(roAttr, "true", StringComparison.OrdinalIgnoreCase));
        info.Attributes.TryGetValue("class", out string? elementClass);
        if (!info.Attributes.TryGetValue("text-input-type", out string? inputType)) {
            info.Attributes.TryGetValue("type", out inputType);
        }
        bool htmlPassword = string.Equals(inputType, "password", StringComparison.OrdinalIgnoreCase);

        bool isPassword = info.Role == AtSpiRoles.PasswordText || htmlPassword;
        bool isTerminal = info.Role == AtSpiRoles.Terminal;
        bool isMenu = AtSpiRoles.IsMenuRole(info.Role);
        bool confirmed = !isPassword && !isTerminal && !isMenu && !readOnly && editable && AtSpiRoles.IsEditableTextRole(info.Role);
        int senderPid = matchedCandidate is { Pid: > 0 } mc
            ? mc.Pid
            : (matchedCandidate is { } c2 && ResolveCachedPid(c2.Sender) is int cp ? cp : 0);
        if (senderPid <= 0 && matchedCandidate is { } unresolved) {
            senderPid = await TryResolvePidAsync(unresolved.Sender, cts.Token) ?? 0;
        }
        FieldState? caretText = (isPassword || isTerminal || isMenu || readOnly) ? null : info.CaretText;

        WindowActivation? activation;
        AccessibleField? field = null;
        lock (sync) {
            activation = activeWindow?.Sender == matchedCandidate?.Sender ? activeWindow : null;
            if (matchedCandidate is { } candidate && focusBySender.GetValueOrDefault(candidate.Sender) == candidate.Path)
                field = fields.GetValueOrDefault(candidate.Sender);
        }
        return new TargetAccessibilitySnapshot(
            Activation: activation,
            Available: true,
            Confirmed: confirmed,
            Role: info.Role,
            Editable: editable,
            ReadOnly: readOnly,
            IsPassword: isPassword,
            IsTerminal: isTerminal,
            ElementClass: elementClass,
            AppName: info.AppName,
            IsMenu: isMenu,
            SenderPid: senderPid,
            CaretText: caretText,
            HasSelection: info.HasSelection) { Field = field, UnfocusedFields = unfocused };
    }

    int? ResolveCachedPid(string sender)
    {
        lock (sync) return senderToPid.TryGetValue(sender, out int pid) && pid > 0 ? pid : null;
    }

    async Task TryWakeAsync(int pidOrZero, CancellationToken cancel)
    {
        long now = Environment.TickCount64;
        bool shouldWake;
        lock (sync) {
            shouldWake = !lastWakeMsByPid.TryGetValue(pidOrZero, out long last) ||
                         now - last >= WakeRetryIntervalMs;
            if (shouldWake) lastWakeMsByPid[pidOrZero] = now;
        }
        if (shouldWake) {
            try { await transport.WakeAppByPidAsync(pidOrZero, cancel); } catch { }
        }
    }

    async Task<List<CachedFocus>> ResolveCandidatesAsync(int? expectedPid, CancellationToken cancel)
    {
        List<string>? unresolvedSenders = null;
        lock (sync) {
            if (expectedPid is > 0) {
                var matches = CollectCandidatesForPidLocked(expectedPid.Value);
                if (matches.Count > 0) return matches;
                foreach (string sender in focusBySender.Keys) {
                    if (!senderToPid.ContainsKey(sender)) {
                        unresolvedSenders ??= [];
                        unresolvedSenders.Add(sender);
                    }
                }
            } else {
                return [.. recentFocus];
            }
        }

        if (unresolvedSenders != null) {
            foreach (string sender in unresolvedSenders) {
                if (cancel.IsCancellationRequested) break;
                int? pid = await TryResolvePidAsync(sender, cancel);
                if (pid is > 0 && pid.Value == expectedPid!.Value) break;
            }
        }

        lock (sync) {
            return expectedPid is > 0 ? CollectCandidatesForPidLocked(expectedPid.Value) : [];
        }
    }

    List<CachedFocus> CollectCandidatesForPidLocked(int pid)
    {
        var list = new List<CachedFocus>(MaxRecentFocus);
        foreach (var item in recentFocus) {
            int itemPid = item.Pid > 0 ? item.Pid : (senderToPid.TryGetValue(item.Sender, out int resolved) ? resolved : 0);
            if (itemPid == pid) list.Add(item with { Pid = pid });
        }
        if (focusByPid.TryGetValue(pid, out var primary) &&
            !list.Any(c => c.Sender == primary.Sender && c.Path == primary.Path)) {
            list.Insert(0, primary);
        }
        return list;
    }

    void OnFocusChanged(string sender, string path, bool focused)
    {
        if (string.IsNullOrEmpty(sender) || string.IsNullOrEmpty(path)) return;
        Interlocked.Increment(ref focusEventCount);
        bool needLookup = false;
        lock (sync) {
            if (focused) {
                if (focusBySender.GetValueOrDefault(sender) != path) {
                    if (fields.TryGetValue(sender, out var old)) old.Lost = true;
                    fields[sender] = new AccessibleField();
                }
                focusBySender[sender] = path;
                int pid = senderToPid.TryGetValue(sender, out int p) ? p : 0;
                var entry = new CachedFocus(sender, path, pid);
                recentFocus.RemoveAll(c => c.Sender == sender && c.Path == path);
                recentFocus.Insert(0, entry);
                if (recentFocus.Count > MaxRecentFocus) recentFocus.RemoveAt(recentFocus.Count - 1);
                if (pid > 0) {
                    focusByPid[pid] = entry;
                } else if (resolvingSenders.Add(sender)) {
                    needLookup = true;
                }
            } else {
                recentFocus.RemoveAll(c => c.Sender == sender && c.Path == path);
                if (focusBySender.TryGetValue(sender, out string? curPath) && curPath == path) {
                    if (fields.Remove(sender, out var field)) field.Lost = true;
                    focusBySender.Remove(sender);
                }
                if (senderToPid.TryGetValue(sender, out int pid) &&
                    focusByPid.TryGetValue(pid, out var pe) &&
                    pe.Sender == sender && pe.Path == path) {
                    focusByPid.Remove(pid);
                }
            }
        }

        if (needLookup && !disposed) {
            _ = Task.Run(async () => {
                using var cts = new CancellationTokenSource(1000);
                await TryResolvePidAsync(sender, cts.Token);
            });
        }
    }

    void OnWindowActivationChanged(string sender, string path, bool activated)
    {
        if (string.IsNullOrEmpty(sender) || string.IsNullOrEmpty(path)) return;
        lock (sync) {
            bool same = activeWindow?.Sender == sender && activeWindow.Path == path;
            if (activated) {
                activeWindow = new WindowActivation(sender, path, WindowActivation.NextOrder());
                if (same) return;
            } else {
                if (!same) return;
                activeWindow = null;
            }
            Interlocked.Increment(ref windowActivationGeneration);
        }
    }

    void OnSenderDisconnected(string sender)
    {
        if (string.IsNullOrEmpty(sender)) return;
        lock (sync) {
            if (activeWindow?.Sender == sender) {
                activeWindow = null;
                Interlocked.Increment(ref windowActivationGeneration);
            }
            recentFocus.RemoveAll(c => c.Sender == sender);
            focusBySender.Remove(sender);
            if (fields.Remove(sender, out var field)) field.Lost = true;
            resolvingSenders.Remove(sender);
            if (senderToPid.Remove(sender, out int pid)) {
                lastWakeMsByPid.Remove(pid);
                if (focusByPid.TryGetValue(pid, out var pe) && pe.Sender == sender) {
                    focusByPid.Remove(pid);
                }
            }
        }
    }

    async Task<int?> TryResolvePidAsync(string sender, CancellationToken cancel)
    {
        int? pid;
        try {
            pid = await transport.GetSenderPidAsync(sender, cancel);
        } catch {
            pid = null;
        }

        lock (sync) {
            resolvingSenders.Remove(sender);
            if (pid is > 0) {
                senderToPid[sender] = pid.Value;
                for (int i = 0; i < recentFocus.Count; i++) {
                    if (recentFocus[i].Sender == sender) {
                        recentFocus[i] = recentFocus[i] with { Pid = pid.Value };
                    }
                }
                if (focusBySender.TryGetValue(sender, out string? curPath)) {
                    var entry = new CachedFocus(sender, curPath, pid.Value);
                    focusByPid[pid.Value] = entry;
                }
            }
        }
        return pid;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        transport.FocusChanged -= OnFocusChanged;
        transport.WindowActivationChanged -= OnWindowActivationChanged;
        transport.SenderDisconnected -= OnSenderDisconnected;
        transport.Dispose();
    }
}

internal sealed class DBusAtSpiTransport : IAtSpiTransport
{
    readonly TroubleshootingLog? log;
    readonly string? sessionAddressOverride;
    readonly Action enableGSettings;

    public DBusAtSpiTransport(TroubleshootingLog? log = null)
        : this(log, null, TryEnableGSettingsAccessibility) { }

    internal DBusAtSpiTransport(TroubleshootingLog? log, string? sessionAddressOverride, Action enableGSettings)
    {
        this.log = log;
        this.sessionAddressOverride = sessionAddressOverride;
        this.enableGSettings = enableGSettings;
    }
    const string A11yBusName = "org.a11y.Bus";
    const string A11yBusPath = "/org/a11y/bus";
    const string A11yStatusIface = "org.a11y.Status";
    const string RegistryBus = "org.a11y.atspi.Registry";
    const string RegistryPath = "/org/a11y/atspi/registry";
    const string RegistryIface = "org.a11y.atspi.Registry";
    const string AccessibleIface = "org.a11y.atspi.Accessible";
    const string PropertiesIface = "org.freedesktop.DBus.Properties";
    const string DBusService = "org.freedesktop.DBus";
    const string DBusPath = "/org/freedesktop/DBus";

    DBusConnection? sessionConn;
    DBusConnection? a11yConn;
    IDisposable? stateChangedSub;
    IDisposable? focusSub;
    IDisposable? windowActivateSub;
    IDisposable? windowDeactivateSub;
    IDisposable? ownerChangedSub;
    bool disposed;

    public event Action<string, string, bool>? FocusChanged;
    public event Action<string, string, bool>? WindowActivationChanged;
    public event Action<string>? SenderDisconnected;
    public string? LastDiagnostic { get; private set; }

    public async Task<bool> StartAsync(CancellationToken cancel)
    {
        if (disposed) return false;
        if (a11yConn != null) return true;

        string? a11yAddress = null;
        string? sessionAddr = sessionAddressOverride ?? DBusAddress.Session;
        if (!string.IsNullOrEmpty(sessionAddr)) {
            sessionConn = new DBusConnection(sessionAddr);
            await sessionConn.ConnectAsync().AsTask().WaitAsync(cancel);

            await SetA11yStatusPropertyAsync(sessionConn, "IsEnabled", true, cancel);
            enableGSettings();

            try {
                var writer = sessionConn.GetMessageWriter();
                writer.WriteMethodCallHeader(A11yBusName, A11yBusPath, A11yBusName, "GetAddress");
                a11yAddress = await sessionConn.CallMethodAsync(
                    writer.CreateMessage(),
                    static (Message msg, object? _) => msg.GetBodyReader().ReadString()).WaitAsync(cancel);
            } catch {
                a11yAddress = null;
            }
        }

        if (string.IsNullOrWhiteSpace(a11yAddress)) {
            a11yAddress = Environment.GetEnvironmentVariable("AT_SPI_BUS_ADDRESS");
        }
        if (string.IsNullOrWhiteSpace(a11yAddress)) return false;

        var conn = new DBusConnection(a11yAddress);
        await conn.ConnectAsync().AsTask().WaitAsync(cancel);

        stateChangedSub = await conn.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Interface = "org.a11y.atspi.Event.Object",
                Member = "StateChanged",
            },
            static (Message msg, object? _) => {
                var reader = msg.GetBodyReader();
                string detail = reader.ReadString();
                int detail1 = reader.ReadInt32();
                return (Sender: msg.SenderAsString ?? "", Path: msg.PathAsString ?? "", Detail: detail, Detail1: detail1);
            },
            note => {
                if (note.HasValue && note.Value.Detail == "focused") {
                    FocusChanged?.Invoke(note.Value.Sender, note.Value.Path, note.Value.Detail1 != 0);
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(cancel);

        focusSub = await conn.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Interface = "org.a11y.atspi.Event.Focus",
                Member = "Focus",
            },
            static (Message msg, object? _) => (Sender: msg.SenderAsString ?? "", Path: msg.PathAsString ?? ""),
            note => {
                if (note.HasValue) {
                    FocusChanged?.Invoke(note.Value.Sender, note.Value.Path, true);
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(cancel);

        ownerChangedSub = await conn.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Sender = DBusService,
                Path = DBusPath,
                Interface = DBusService,
                Member = "NameOwnerChanged",
            },
            static (Message msg, object? _) => {
                var reader = msg.GetBodyReader();
                string name = reader.ReadString();
                string oldOwner = reader.ReadString();
                string newOwner = reader.ReadString();
                return (name, oldOwner, newOwner);
            },
            note => {
                if (note.HasValue && string.IsNullOrEmpty(note.Value.newOwner) && !string.IsNullOrEmpty(note.Value.name)) {
                    SenderDisconnected?.Invoke(note.Value.name);
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(cancel);

        windowActivateSub = await conn.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Interface = "org.a11y.atspi.Event.Window",
                Member = "Activate",
            },
            static (Message msg, object? _) => (Sender: msg.SenderAsString ?? "", Path: msg.PathAsString ?? ""),
            note => {
                if (note.HasValue) {
                    WindowActivationChanged?.Invoke(note.Value.Sender, note.Value.Path, true);
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(cancel);

        windowDeactivateSub = await conn.AddMatchAsync(
            new MatchRule {
                Type = MessageType.Signal,
                Interface = "org.a11y.atspi.Event.Window",
                Member = "Deactivate",
            },
            static (Message msg, object? _) => (Sender: msg.SenderAsString ?? "", Path: msg.PathAsString ?? ""),
            note => {
                if (note.HasValue) {
                    WindowActivationChanged?.Invoke(note.Value.Sender, note.Value.Path, false);
                }
            },
            emitOnCapturedContext: false,
            ObserverFlags.None).AsTask().WaitAsync(cancel);

        await RegisterAtSpiEventAsync(conn, "object:state-changed:focused", cancel);
        await RegisterAtSpiEventAsync(conn, "focus:", cancel);
        await RegisterAtSpiEventAsync(conn, "window:activate", cancel);
        await RegisterAtSpiEventAsync(conn, "window:deactivate", cancel);

        a11yConn = conn;
        return true;
    }

    public async Task<int?> GetSenderPidAsync(string sender, CancellationToken cancel)
    {
        var conn = a11yConn;
        if (conn == null || string.IsNullOrEmpty(sender)) return null;
        var writer = conn.GetMessageWriter();
        writer.WriteMethodCallHeader(DBusService, DBusPath, DBusService, "GetConnectionUnixProcessID", "s");
        writer.WriteString(sender);
        uint pid = await conn.CallMethodAsync(
            writer.CreateMessage(),
            static (Message msg, object? _) => msg.GetBodyReader().ReadUInt32()).WaitAsync(cancel);
        return pid > 0 && pid <= int.MaxValue ? (int)pid : null;
    }

    public async Task<AtSpiObjectInfo?> InspectObjectAsync(string sender, string path, CancellationToken cancel)
    {
        var conn = a11yConn;
        if (conn == null) return null;

        var roleWriter = conn.GetMessageWriter();
        roleWriter.WriteMethodCallHeader(sender, path, AccessibleIface, "GetRole");
        uint role = await conn.CallMethodAsync(
            roleWriter.CreateMessage(),
            static (Message msg, object? _) => msg.GetBodyReader().ReadUInt32()).WaitAsync(cancel);

        var stateWriter = conn.GetMessageWriter();
        stateWriter.WriteMethodCallHeader(sender, path, AccessibleIface, "GetState");
        uint[] states = await conn.CallMethodAsync(
            stateWriter.CreateMessage(),
            static (Message msg, object? _) => msg.GetBodyReader().ReadArrayOfUInt32()).WaitAsync(cancel);

        Dictionary<string, string> attrs;
        try {
            var attrWriter = conn.GetMessageWriter();
            attrWriter.WriteMethodCallHeader(sender, path, AccessibleIface, "GetAttributes");
            attrs = await conn.CallMethodAsync(
                attrWriter.CreateMessage(),
                static (Message msg, object? _) => {
                    var reader = msg.GetBodyReader();
                    var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                    var end = reader.ReadArrayStart(DBusType.Struct);
                    while (reader.HasNext(end)) {
                        reader.AlignStruct();
                        string k = reader.ReadString();
                        string v = reader.ReadString();
                        dict[k] = v;
                    }
                    return dict;
                }).WaitAsync(cancel);
        } catch {
            attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        string? appName = null;
        try {
            var appWriter = conn.GetMessageWriter();
            appWriter.WriteMethodCallHeader(sender, path, AccessibleIface, "GetApplication");
            var (appBus, appPath) = await conn.CallMethodAsync(
                appWriter.CreateMessage(),
                static (Message msg, object? _) => {
                    var reader = msg.GetBodyReader();
                    reader.AlignStruct();
                    string bus = reader.ReadString();
                    string obj = reader.ReadObjectPathAsString();
                    return (bus, obj);
                }).WaitAsync(cancel);

            if (!string.IsNullOrEmpty(appBus) && !string.IsNullOrEmpty(appPath)) {
                var nameWriter = conn.GetMessageWriter();
                nameWriter.WriteMethodCallHeader(appBus, appPath, PropertiesIface, "Get", "ss");
                nameWriter.WriteString(AccessibleIface);
                nameWriter.WriteString("Name");
                appName = await conn.CallMethodAsync(
                    nameWriter.CreateMessage(),
                    static (Message msg, object? _) => msg.GetBodyReader().ReadVariantValue().GetString()).WaitAsync(cancel);
            }
        } catch {
            appName = null;
        }

        FieldState? caretText = null;
        bool hasSelection = false;
        bool safeForCaret = (int)role != AtSpiRoles.PasswordText &&
            (int)role != AtSpiRoles.Terminal &&
            !AtSpiRoles.IsMenuRole((int)role) &&
            !AtSpiRoles.HasState(states, AtSpiRoles.StateReadOnly);
        if (safeForCaret) {
            attrs.TryGetValue("text-input-type", out string? inputType);
            if (string.IsNullOrEmpty(inputType)) attrs.TryGetValue("type", out inputType);
            if (!string.Equals(inputType, "password", StringComparison.OrdinalIgnoreCase)) {
                (caretText, hasSelection) = await TryReadCaretAndSelectionAsync(conn, sender, path, cancel);
            }
        }

        return new AtSpiObjectInfo((int)role, states, attrs, appName, caretText, hasSelection);
    }

    static async Task<(FieldState? Caret, bool HasSelection)> TryReadCaretAndSelectionAsync(
        DBusConnection conn, string sender, string path, CancellationToken cancel)
    {
        const string TextIface = "org.a11y.atspi.Text";
        bool hasSelection = false;
        try {
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            readCts.CancelAfter(Delivery.CaretReadLimitMs);

            try {
                var selWriter = conn.GetMessageWriter();
                selWriter.WriteMethodCallHeader(sender, path, TextIface, "GetNSelections");
                int nSel = await conn.CallMethodAsync(
                    selWriter.CreateMessage(),
                    static (Message msg, object? _) => msg.GetBodyReader().ReadInt32()).WaitAsync(readCts.Token);
                if (nSel > 0) {
                    var rangeWriter = conn.GetMessageWriter();
                    rangeWriter.WriteMethodCallHeader(sender, path, TextIface, "GetSelection", "i");
                    rangeWriter.WriteInt32(0);
                    var (sStart, sEnd) = await conn.CallMethodAsync(
                        rangeWriter.CreateMessage(),
                        static (Message msg, object? _) => {
                            var r = msg.GetBodyReader();
                            return (r.ReadInt32(), r.ReadInt32());
                        }).WaitAsync(readCts.Token);
                    hasSelection = sEnd != sStart;
                }
            } catch {
                hasSelection = false;
            }

            var caretWriter = conn.GetMessageWriter();
            caretWriter.WriteMethodCallHeader(sender, path, PropertiesIface, "Get", "ss");
            caretWriter.WriteString(TextIface);
            caretWriter.WriteString("CaretOffset");
            int caret = await conn.CallMethodAsync(
                caretWriter.CreateMessage(),
                static (Message msg, object? _) => msg.GetBodyReader().ReadVariantValue().GetInt32()).WaitAsync(readCts.Token);
            if (caret < 0) return (null, hasSelection);

            int windowStart = Math.Max(0, caret - 32);
            int windowEnd = caret + 16;
            var textWriter = conn.GetMessageWriter();
            textWriter.WriteMethodCallHeader(sender, path, TextIface, "GetText", "ii");
            textWriter.WriteInt32(windowStart);
            textWriter.WriteInt32(windowEnd);
            string snippet = await conn.CallMethodAsync(
                textWriter.CreateMessage(),
                static (Message msg, object? _) => msg.GetBodyReader().ReadString()).WaitAsync(readCts.Token);

            int localCaret = caret - windowStart;
            return (BuildCaretFieldState(path, snippet, localCaret), hasSelection);
        } catch {
            return (null, hasSelection);
        }
    }

    /// Rejects ATK/AT-SPI2 embedded-object placeholder characters (U+FFFC) only when a character
    /// immediately adjacent to the caret is U+FFFC, or when the non-empty snippet holds nothing but
    /// U+FFFC and whitespace. A U+FFFC far from the caret (e.g. an inline link earlier on the line)
    /// keeps the read usable for spacing.
    internal static FieldState? BuildCaretFieldState(string path, string? snippet, int localCaret)
    {
        if (snippet == null || localCaret < 0 || localCaret > snippet.Length) return null;
        if (localCaret > 0 && snippet[localCaret - 1] == '\uFFFC') return null;
        if (localCaret < snippet.Length && snippet[localCaret] == '\uFFFC') return null;
        if (snippet.Length > 0 && snippet.IndexOf('\uFFFC') >= 0) {
            bool hasRealChar = false;
            for (int i = 0; i < snippet.Length; i++) {
                char c = snippet[i];
                if (c != '\uFFFC' && !char.IsWhiteSpace(c)) {
                    hasRealChar = true;
                    break;
                }
            }
            if (!hasRealChar) return null;
        }
        return new FieldState(0, 0, path, snippet, localCaret, 0);
    }

    public async Task<bool> WakeAppByPidAsync(int pid, CancellationToken cancel)
    {
        var conn = a11yConn;
        if (conn == null || pid < 0) return false;

        // Touch GetAttributes on matching app(s) and top-level frames (pid == 0 wakes newest apps on GNOME Wayland).
        List<(string Bus, string Path)> apps;
        try {
            var w = conn.GetMessageWriter();
            w.WriteMethodCallHeader(RegistryBus, "/org/a11y/atspi/accessible/root", AccessibleIface, "GetChildren");
            apps = await conn.CallMethodAsync(
                w.CreateMessage(),
                static (Message msg, object? _) => ReadObjectRefList(msg)).WaitAsync(cancel);
        } catch {
            return false;
        }

        bool wokeAny = false;
        int inspectedApps = 0;
        for (int idx = apps.Count - 1; idx >= 0; idx--) {
            var (appBus, appPath) = apps[idx];
            if (cancel.IsCancellationRequested || string.IsNullOrEmpty(appBus)) break;
            if (pid > 0) {
                int? appPid;
                try { appPid = await GetSenderPidAsync(appBus, cancel); } catch { continue; }
                if (appPid != pid) continue;
            } else if (++inspectedApps > 16) {
                break;
            }

            await TouchAttributesAsync(conn, appBus, appPath, cancel);
            try {
                var fw = conn.GetMessageWriter();
                fw.WriteMethodCallHeader(appBus, appPath, AccessibleIface, "GetChildren");
                var frames = await conn.CallMethodAsync(
                    fw.CreateMessage(),
                    static (Message msg, object? _) => ReadObjectRefList(msg)).WaitAsync(cancel);
                int count = Math.Min(frames.Count, 4);
                for (int i = 0; i < count && !cancel.IsCancellationRequested; i++) {
                    await TouchAttributesAsync(conn, frames[i].Bus, frames[i].Path, cancel);
                }
            } catch { }
            wokeAny = true;
            if (pid > 0) return true;
        }
        return wokeAny;
    }

    static List<(string Bus, string Path)> ReadObjectRefList(Message msg)
    {
        var reader = msg.GetBodyReader();
        var list = new List<(string, string)>();
        var end = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(end)) {
            reader.AlignStruct();
            string bus = reader.ReadString();
            string obj = reader.ReadObjectPathAsString();
            list.Add((bus, obj));
        }
        return list;
    }

    static async Task TouchAttributesAsync(DBusConnection conn, string bus, string path, CancellationToken cancel)
    {
        try {
            var w = conn.GetMessageWriter();
            w.WriteMethodCallHeader(bus, path, AccessibleIface, "GetAttributes");
            await conn.CallMethodAsync(w.CreateMessage()).WaitAsync(cancel);
        } catch { }
    }

    static void TryEnableGSettingsAccessibility()
    {
        // Best-effort GSettings fallback for toolkits watching GNOME toolkit-accessibility.
        TryRunGSettings("org.gnome.desktop.interface", "toolkit-accessibility", "true");
    }

    static void TryRunGSettings(string schema, string key, string value)
    {
        try {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("gsettings", $"set {schema} {key} {value}") {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            proc?.WaitForExit(300);
        } catch { }
    }

    async Task SetA11yStatusPropertyAsync(DBusConnection conn, string propName, bool value, CancellationToken cancel)
    {
        try {
            var writer = conn.GetMessageWriter();
            writer.WriteMethodCallHeader(A11yBusName, A11yBusPath, PropertiesIface, "Set", "ssv");
            writer.WriteString(A11yStatusIface);
            writer.WriteString(propName);
            writer.WriteVariantBool(value);
            await conn.CallMethodAsync(writer.CreateMessage()).WaitAsync(cancel);
        } catch (Exception ex) {
            string entry = $"{propName}:{ex.GetType().Name}:{ex.Message}";
            LastDiagnostic = LastDiagnostic == null ? entry : $"{LastDiagnostic}; {entry}";
            log?.Append($"atspi status set {propName} failed: {ex.GetType().Name}");
        }
    }

    async Task RegisterAtSpiEventAsync(DBusConnection conn, string eventName, CancellationToken cancel)
    {
        // at-spi2-core >= 2.50 uses RegisterEvent(s, as, s); older versions use (s, as) or (s).
        try {
            var writer = conn.GetMessageWriter();
            writer.WriteMethodCallHeader(RegistryBus, RegistryPath, RegistryIface, "RegisterEvent", "sass");
            writer.WriteString(eventName);
            var arr = writer.WriteArrayStart(DBusType.String);
            writer.WriteArrayEnd(arr);
            writer.WriteString("");
            await conn.CallMethodAsync(writer.CreateMessage()).WaitAsync(cancel);
            return;
        } catch { }

        try {
            var writer = conn.GetMessageWriter();
            writer.WriteMethodCallHeader(RegistryBus, RegistryPath, RegistryIface, "RegisterEvent", "sas");
            writer.WriteString(eventName);
            var arr = writer.WriteArrayStart(DBusType.String);
            writer.WriteArrayEnd(arr);
            await conn.CallMethodAsync(writer.CreateMessage()).WaitAsync(cancel);
            return;
        } catch { }

        try {
            var writer = conn.GetMessageWriter();
            writer.WriteMethodCallHeader(RegistryBus, RegistryPath, RegistryIface, "RegisterEvent", "s");
            writer.WriteString(eventName);
            await conn.CallMethodAsync(writer.CreateMessage()).WaitAsync(cancel);
        } catch (Exception ex) {
            LastDiagnostic = $"RegisterEvent({eventName}):{ex.GetType().Name}:{ex.Message}";
            log?.Append($"atspi register event failed: {ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { stateChangedSub?.Dispose(); } catch { }
        try { focusSub?.Dispose(); } catch { }
        try { windowActivateSub?.Dispose(); } catch { }
        try { windowDeactivateSub?.Dispose(); } catch { }
        try { ownerChangedSub?.Dispose(); } catch { }
        try { a11yConn?.Dispose(); } catch { }
        try { sessionConn?.Dispose(); } catch { }
    }
}
