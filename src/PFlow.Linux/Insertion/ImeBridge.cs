using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Insertion;

public sealed record ImeFocusState(
    bool Connected,
    string Engine,
    bool Focused,
    bool IsPassword,
    bool IsTerminal,
    string Program,
    string LeftChar,
    string RightChar,
    bool PreeditSupported = false,
    bool HasSelection = false,
    bool OtherComposing = false)
{
    public static readonly ImeFocusState Disconnected = new(false, "", false, false, false, "", "", "");
}

public sealed record ImeAck(
    bool Ok,
    string? Reason,
    bool Cleared = false,
    bool Leftover = false,
    string? Nonce = null,
    bool HasSelection = false,
    long FocusGeneration = 0);

public interface IImeBridge : IDisposable
{
    ImeFocusState FocusState { get; }
    bool HasActiveTake { get; }
    long FocusGeneration { get; }
    long LastFocusLoss => 0;
    bool WaitingForReplacement => false;
    Task<ImeAck> CommitAtFocusAsync(string text, string takeNonce, long generation, CancellationToken cancel)
        => CommitAsync(text, takeNonce, cancel);
    event Action<string, bool>? CompositionEnded { add { } remove { } }
    Task<ImeAck> BeginTakeAsync(uint triggerEvdevKey, CancellationToken cancel);
    Task<ImeAck> UpdatePreeditAsync(uint seq, string text, string takeNonce, CancellationToken cancel);
    Task<ImeAck> ClearPreeditAsync(string takeNonce, CancellationToken cancel);
    Task<ImeAck> CommitAsync(string text, string takeNonce, CancellationToken cancel);
    Task CancelTakeAsync(string takeNonce, CancellationToken cancel);
}

/// Hosts $XDG_RUNTIME_DIR/pflow-ime.sock (mode 0600), authenticates connecting IME peers via SO_PEERCRED
/// and /proc/<pid>/exe, and frames every take with a fresh 128-bit cryptographic nonce.
public sealed class ImeBridge : IImeBridge
{
    internal const string IbusEngine = "/usr/lib/pflow/ibus-engine-pflow";
    volatile bool waitingForReplacement;
    public bool WaitingForReplacement => waitingForReplacement;
    public static readonly string[] DefaultAllowedPeerExes = [
        IbusEngine,
    ];

    public static string[] AllowedPeerExesForSession(LinuxSessionKind session) => session switch {
        LinuxSessionKind.GnomeWayland => [IbusEngine],
        LinuxSessionKind.HyprlandWlroots => ["/usr/bin/fcitx5"],
        _ => [],
    };

    readonly string socketPath;
    readonly HashSet<string> allowedPeerExes;
    readonly TroubleshootingLog? log;
    readonly SemaphoreSlim sendLock = new(1);
    readonly object stateSync = new();

    Socket? listener;
    Socket? peer;
    CancellationTokenSource? cts;
    Task? acceptLoop;
    TaskCompletionSource<ImeAck>? pendingAck;
    string? pendingAckNonce;
    string? activeNonce;
    long lastPeerFocusGen = -1;
    long focusGeneration = 1;
    long lastFocusLoss;
    public long LastFocusLoss { get { lock (stateSync) return lastFocusLoss; } }
    ImeFocusState focusState = ImeFocusState.Disconnected;
    bool disposed;

    public string SocketPath => socketPath;
    public ImeFocusState FocusState { get { lock (stateSync) return focusState; } }
    public bool HasActiveTake { get { lock (stateSync) return activeNonce != null; } }
    public long FocusGeneration { get { lock (stateSync) return focusGeneration; } }
    public event Action<string, bool>? CompositionEnded;

    public ImeBridge(
        string? socketPath = null,
        IEnumerable<string>? allowedPeerExes = null,
        TroubleshootingLog? log = null)
    {
        if (socketPath != null) {
            this.socketPath = socketPath;
        } else {
            string? runtimeDir = UnixPeerCredentials.ResolveVerifiedRuntimeDirectory();
            if (runtimeDir == null) {
                throw new InvalidOperationException("XDG_RUNTIME_DIR is missing or not private (0700).");
            }
            this.socketPath = Path.Combine(runtimeDir, "pflow-ime.sock");
        }
        this.allowedPeerExes = new HashSet<string>(allowedPeerExes ?? DefaultAllowedPeerExes, StringComparer.Ordinal);
        this.log = log;
    }

    public void Start()
    {
        if (listener != null) return;
        LinuxPaths.ApplyPrivateUmask();
        if (File.Exists(socketPath)) File.Delete(socketPath);

        listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        if (OperatingSystem.IsLinux()) {
            File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        listener.Listen(4);

        cts = new CancellationTokenSource();
        acceptLoop = Task.Run(() => AcceptLoopAsync(cts.Token));
        log?.Append("ime bridge listening");
    }

    public async Task<ImeAck> BeginTakeAsync(uint triggerEvdevKey, CancellationToken cancel)
    {
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string frame = JsonSerializer.Serialize(new { type = "begin_take", nonce, triggerKey = triggerEvdevKey }) + "\n";
        var ack = await SendFrameAndWaitAckAsync(nonce, frame, cancel);
        lock (stateSync) {
            activeNonce = ack.Ok ? nonce : null;
        }
        return ack with { Nonce = ack.Ok ? nonce : null };
    }

    public async Task<ImeAck> UpdatePreeditAsync(uint seq, string text, string takeNonce, CancellationToken cancel)
    {
        string? nonce = ResolveOwnedNonce(takeNonce);
        if (nonce == null) return new ImeAck(false, "no_take");
        string frame = JsonSerializer.Serialize(new { type = "preedit", nonce, seq, text }) + "\n";
        return await SendFrameAndWaitAckAsync(nonce, frame, cancel, TimeSpan.FromMilliseconds(400));
    }

    public async Task<ImeAck> ClearPreeditAsync(string takeNonce, CancellationToken cancel)
    {
        string? nonce = ResolveOwnedNonce(takeNonce);
        if (nonce == null) return new ImeAck(false, "no_take");
        string frame = JsonSerializer.Serialize(new { type = "clear", nonce }) + "\n";
        return await SendFrameAndWaitAckAsync(nonce, frame, cancel, TimeSpan.FromMilliseconds(500));
    }

    public Task<ImeAck> CommitAsync(string text, string takeNonce, CancellationToken cancel)
        => CommitAtFocusAsync(text, takeNonce, FocusGeneration, cancel);

    public async Task<ImeAck> CommitAtFocusAsync(string text, string takeNonce, long generation, CancellationToken cancel)
    {
        long focusGen;
        lock (stateSync) {
            if (activeNonce != takeNonce) return new ImeAck(false, "no_take");
            // Carry exactly the peer generation covered by the delivery decision.
            focusGen = focusGeneration == generation ? lastPeerFocusGen : -1;
        }
        if (focusGen < 0 && generation != FocusGeneration) {
            await CancelTakeAsync(takeNonce, cancel);
            return new ImeAck(false, "focus_changed");
        }
        string nonce = takeNonce;
        string frame = JsonSerializer.Serialize(new { type = "commit", nonce, focusGen, text }) + "\n";
        var ack = await SendFrameAndWaitAckAsync(nonce, frame, cancel);
        lock (stateSync) {
            if (activeNonce == nonce) activeNonce = null;
        }
        return ack;
    }

    public async Task CancelTakeAsync(string takeNonce, CancellationToken cancel)
    {
        string nonce;
        lock (stateSync) {
            if (string.IsNullOrEmpty(takeNonce) || !string.Equals(activeNonce, takeNonce, StringComparison.Ordinal)) return;
            nonce = activeNonce!;
            activeNonce = null;
        }
        string frame = JsonSerializer.Serialize(new { type = "cancel", nonce }) + "\n";
        await SendFrameAndWaitAckAsync(nonce, frame, cancel);
    }

    string? ResolveOwnedNonce(string takeNonce)
    {
        if (string.IsNullOrEmpty(takeNonce)) return null;
        lock (stateSync) {
            return string.Equals(activeNonce, takeNonce, StringComparison.Ordinal) ? activeNonce : null;
        }
    }

    async Task<ImeAck> SendFrameAndWaitAckAsync(
        string nonce,
        string frame,
        CancellationToken cancel,
        TimeSpan? timeout = null)
    {
        Socket? activePeer;
        lock (stateSync) activePeer = peer;
        if (activePeer == null || !activePeer.Connected) {
            return new ImeAck(false, "not_connected");
        }

        await sendLock.WaitAsync(cancel);
        bool sent = false;
        try {
            var tcs = new TaskCompletionSource<ImeAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (stateSync) {
                pendingAck = tcs;
                pendingAckNonce = nonce;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(frame);
            await activePeer.SendAsync(bytes, SocketFlags.None, cancel);
            sent = true;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeoutCts.CancelAfter(timeout ?? TimeSpan.FromMilliseconds(1500));
            return await tcs.Task.WaitAsync(timeoutCts.Token);
        } catch {
            lock (stateSync) {
                pendingAck = null;
                pendingAckNonce = null;
            }
            return new ImeAck(false, sent ? "timeout" : "disconnected");
        } finally {
            sendLock.Release();
        }
    }

    async Task AcceptLoopAsync(CancellationToken cancel)
    {
        uint myUid = UnixPeerCredentials.CurrentUid();
        while (!cancel.IsCancellationRequested && listener != null) {
            Socket client;
            try {
                client = await listener.AcceptAsync(cancel);
            } catch (OperationCanceledException) {
                break;
            } catch {
                break;
            }

            if (!VerifyPeer(client, myUid)) {
                // An old engine cannot retire itself after an upgrade. Never
                // accept its connection, even if signalling it fails.
                if (allowedPeerExes.Contains(IbusEngine) && UnixPeerCredentials.TryGetPeerCred(client, out var cred) &&
                    IsReplacedEngine(cred, myUid, UnixPeerCredentials.ReadProcessExe(cred.Pid))) {
                    waitingForReplacement = true;
                    UnixPeerCredentials.TerminatePeer(client, () =>
                        IsReplacedEngine(cred, myUid, UnixPeerCredentials.ReadProcessExe(cred.Pid)));
                }
                log?.Append("ime peer rejected");
                try { client.Dispose(); } catch { }
                continue;
            }

            Socket? previous;
            lock (stateSync) {
                previous = peer;
                peer = client;
                waitingForReplacement = false;
                focusState = ImeFocusState.Disconnected with { Connected = true };
                activeNonce = null;
                lastPeerFocusGen = -1;
                focusGeneration++;
            }
            try { previous?.Dispose(); } catch { }
            log?.Append("ime peer accepted");

            _ = Task.Run(() => ReadPeerLoopAsync(client, cancel));
        }
    }

    internal static bool IsReplacedEngine(UnixPeerCred peer, uint uid, string? exe) =>
        peer.Pid > 0 && peer.Uid == uid && exe == IbusEngine + " (deleted)";

    bool VerifyPeer(Socket client, uint expectedUid)
    {
        if (!UnixPeerCredentials.TryGetPeerCred(client, out var cred)) return false;
        if (cred.Uid != expectedUid) return false;
        string? exe = UnixPeerCredentials.ReadProcessExe(cred.Pid);
        return exe != null && allowedPeerExes.Contains(exe);
    }

    async Task ReadPeerLoopAsync(Socket client, CancellationToken cancel)
    {
        byte[] buf = new byte[4096];
        var ms = new MemoryStream();
        try {
            while (!cancel.IsCancellationRequested) {
                int n = await client.ReceiveAsync(buf, SocketFlags.None, cancel);
                if (n <= 0) break;
                for (int i = 0; i < n; i++) {
                    byte b = buf[i];
                    if (b == (byte)'\n') {
                        string line = Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\r');
                        ms.SetLength(0);
                        if (line.Length > 0) HandlePeerLine(line);
                    } else if (ms.Length < 65536) {
                        ms.WriteByte(b);
                    } else {
                        return;
                    }
                }
            }
        } catch {
        } finally {
            lock (stateSync) {
                if (ReferenceEquals(peer, client)) {
                    peer = null;
                    focusState = ImeFocusState.Disconnected;
                    activeNonce = null;
                    lastPeerFocusGen = -1;
                    focusGeneration++;
                    pendingAck?.TrySetResult(new ImeAck(false, "disconnected"));
                    pendingAck = null;
                    pendingAckNonce = null;
                }
            }
            try { client.Dispose(); } catch { }
        }
    }

    static bool JsonBool(JsonElement r, string k) => r.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.True;
    static string JsonStr(JsonElement r, string k, string fallback = "") =>
        r.TryGetProperty(k, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() ?? fallback : fallback;

    void HandlePeerLine(string line)
    {
        try {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            string type = JsonStr(root, "type");
            if (type.Length == 0) return;

            if (type == "hello") {
                string engine = JsonStr(root, "engine");
                lock (stateSync) focusState = focusState with { Connected = true, Engine = engine };
                return;
            }

            if (type == "focus") {
                bool focused = JsonBool(root, "focused"), password = JsonBool(root, "password"),
                    terminal = JsonBool(root, "terminal"), preeditCap = JsonBool(root, "preeditCap"),
                    hasSelection = JsonBool(root, "hasSelection"), otherComposing = JsonBool(root, "otherComposing");
                string program = JsonStr(root, "program"), left = JsonStr(root, "left"), right = JsonStr(root, "right");
                long peerFocusGen = root.TryGetProperty("focusGen", out var fg) && fg.ValueKind == JsonValueKind.Number && fg.TryGetInt64(out long fgVal)
                    ? fgVal : -1;
                lock (stateSync) {
                    bool peerGenMoved = peerFocusGen >= 0 && lastPeerFocusGen >= 0 && peerFocusGen != lastPeerFocusGen;
                    if (peerFocusGen >= 0) lastPeerFocusGen = peerFocusGen;
                    bool switched = peerFocusGen >= 0
                        ? (peerGenMoved || (focusState.Focused && focused && !string.Equals(focusState.Program, program, StringComparison.Ordinal)))
                        : (!focused || (focusState.Focused && !string.Equals(focusState.Program, program, StringComparison.Ordinal)));
                    focusState = focusState with {
                        Connected = true, Focused = focused, IsPassword = password, IsTerminal = terminal,
                        PreeditSupported = preeditCap, HasSelection = hasSelection, OtherComposing = otherComposing,
                        Program = program, LeftChar = left, RightChar = right,
                    };
                    if (switched || password || terminal) {
                        focusGeneration++;
                        lastFocusLoss = WindowActivation.NextOrder();
                    }
                    if (password || terminal) activeNonce = null;
                }
                return;
            }

            if (type == "ended") {
                string nonce = JsonStr(root, "nonce"), reason = JsonStr(root, "reason", "app");
                bool leftover = JsonBool(root, "leftover"), matchesActive;
                lock (stateSync) matchesActive = activeNonce != null && string.Equals(activeNonce, nonce, StringComparison.Ordinal);
                if (matchesActive) CompositionEnded?.Invoke(reason, leftover);
                return;
            }

            if (type == "ack") {
                string nonce = JsonStr(root, "nonce");
                string? reason = root.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
                TaskCompletionSource<ImeAck>? tcs = null;
                lock (stateSync) {
                    if (pendingAck != null && (pendingAckNonce == nonce || string.IsNullOrEmpty(nonce))) {
                        tcs = pendingAck; pendingAck = null; pendingAckNonce = null;
                    }
                }
                tcs?.TrySetResult(new ImeAck(JsonBool(root, "ok"), reason, JsonBool(root, "cleared"), JsonBool(root, "leftover"), HasSelection: JsonBool(root, "sel"), FocusGeneration: FocusGeneration));
            }
        } catch {
            // Ignore malformed peer JSON lines without logging content.
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { cts?.Cancel(); } catch { }
        try { listener?.Dispose(); } catch { }
        lock (stateSync) {
            try { peer?.Dispose(); } catch { }
            peer = null;
            pendingAck?.TrySetResult(new ImeAck(false, "disposed"));
            pendingAck = null;
        }
        try { acceptLoop?.Wait(TimeSpan.FromMilliseconds(300)); } catch { }
        try { if (File.Exists(socketPath)) File.Delete(socketPath); } catch { }
        cts?.Dispose();
        sendLock.Dispose();
    }
}
