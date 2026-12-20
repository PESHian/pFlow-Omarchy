using System.Globalization;
using System.Net.Sockets;
using System.Text;
using PFlow.Core;

namespace PFlow.Linux.Input;

/// Connects to pflow-keyd over /run/pflow-keyd/events.sock and forwards allowlisted activation key events.
public sealed class KeydClient : IActivationKeySource
{
    public const string DefaultSocketPath = "/run/pflow-keyd/events.sock";

    readonly string socketPath;
    readonly bool waitForHelper;
    readonly TroubleshootingLog? log;
    readonly SemaphoreSlim writeLock = new(1);
    readonly object pendingSync = new();

    Socket? socket;
    CancellationTokenSource? loopCts;
    Task? readLoopTask;
    uint activeEvdevCode = LinuxActivationKeys.KeyRightCtrl;
    bool activeHasAltGr;
    bool keyDown;
    long lastDownMonoMs;
    long lastDownSeenMs;
    bool disposed;

    TaskCompletionSource<string>? pendingCommandReply;
    TaskCompletionSource<LearnKeyResult>? pendingLearn;
    bool pendingLearnAltGr;

    public event Action<long>? KeyDown;
    public event Action<long>? KeyUp;
    internal event Action<string, long>? EditorKey;
    public event Action<long>? ChordAborted;
    internal Func<bool>? OverCapsule { get; set; }
    public event Action<string, long>? L5InputDetected;

    internal uint ArmedKey
    {
        get { lock (pendingSync) return IsConnected && !disposed &&
            LinuxActivationKeys.IsAllowedEvdev(activeEvdevCode, activeHasAltGr) ? activeEvdevCode : 0; }
    }

    volatile bool keyReady;
    internal event Action<bool>? ReadyChanged;
    internal event Action? HelperMissing;
    int connectionFailures;
    void ConnectionFailed()
    {
        if (++connectionFailures == 4) HelperMissing?.Invoke();
    }
    public bool IsConnected => keyReady && socket is { Connected: true };

    public KeydClient(string socketPath = DefaultSocketPath, TroubleshootingLog? log = null, bool waitForHelper = false)
    {
        this.socketPath = socketPath;
        this.waitForHelper = waitForHelper;
        this.log = log;
    }

    public async Task StartAsync(uint initialEvdevCode, bool hasAltGr, CancellationToken cancel)
    {
        if (LinuxActivationKeys.Refusal(initialEvdevCode, hasAltGr) is string refusal) {
            throw new ArgumentException(refusal, nameof(initialEvdevCode));
        }

        activeEvdevCode = initialEvdevCode;
        activeHasAltGr = hasAltGr;
        // A login can see the socket before listen(), or during a service restart.
        // The normal reconnect loop only exists after the first connection.
        while (true) {
            try {
                await ConnectOnceAsync(cancel);
                break;
            } catch (SocketException) when (waitForHelper) {
                ConnectionFailed();
                await Task.Delay(1000, cancel);
            }
        }

        loopCts = new CancellationTokenSource();
        readLoopTask = Task.Run(() => ReadLoopAsync(loopCts.Token));

        bool setOk = await ArmKeyAsync(initialEvdevCode, hasAltGr, cancel);
        if (!setOk) {
            throw new InvalidOperationException("pflow-keyd refused the initial activation key.");
        }
    }

    public Task<bool> SetKeyAsync(uint evdevCode, bool hasAltGr, CancellationToken cancel) =>
        IsConnected && LinuxActivationKeys.Refusal(evdevCode, hasAltGr) == null
            ? ArmKeyAsync(evdevCode, hasAltGr, cancel) : Task.FromResult(false);

    async Task<bool> ArmKeyAsync(uint evdevCode, bool hasAltGr, CancellationToken cancel)
    {
        var current = socket;
        string cmd = string.Create(CultureInfo.InvariantCulture, $"set_key {evdevCode} altgr={(hasAltGr ? 1 : 0)} held={PFlow.Core.Trigger.DoubleTapMs}\n");
        string? reply = await SendCommandAsync(cmd, cancel, initialKey: !keyReady);
        lock (pendingSync) {
            if (current == null || socket != current ||
                reply != string.Create(CultureInfo.InvariantCulture, $"ok key {evdevCode}")) return false;
            activeEvdevCode = evdevCode;
            activeHasAltGr = hasAltGr;
            if (!keyReady) {
                keyReady = true;
                log?.Append("keyd connected");
                ReadyChanged?.Invoke(true);
            }
            return true;
        }
    }

    public async Task<LearnKeyResult> LearnOneKeyAsync(bool hasAltGr, CancellationToken cancel)
    {
        var learnTcs = new TaskCompletionSource<LearnKeyResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (pendingSync) {
            if (pendingLearn != null) {
                return new LearnKeyResult(LearnKeyStatus.Unavailable, Message: "Already waiting for a key.");
            }
            pendingLearn = learnTcs;
            pendingLearnAltGr = hasAltGr;
        }

        string cmd = $"learn_one_key altgr={(hasAltGr ? 1 : 0)}\n";
        string? reply;
        try {
            reply = await SendCommandAsync(cmd, cancel);
        } catch {
            ClearPendingLearn(learnTcs);
            return new LearnKeyResult(LearnKeyStatus.Unavailable, Message: "Key helper is not connected.");
        }

        if (reply == null) {
            ClearPendingLearn(learnTcs);
            return new LearnKeyResult(LearnKeyStatus.Unavailable, Message: "Key helper did not answer.");
        }

        if (reply.StartsWith("error rate_limited ", StringComparison.Ordinal)) {
            ClearPendingLearn(learnTcs);
            int retryMs = int.TryParse(reply["error rate_limited ".Length..].Trim(), CultureInfo.InvariantCulture, out int ms) ? ms : 15000;
            return new LearnKeyResult(LearnKeyStatus.RateLimited, Message: "Wait a moment before pressing another key.", RetryAfterMs: retryMs);
        }

        if (!reply.Equals("ok learning", StringComparison.Ordinal)) {
            ClearPendingLearn(learnTcs);
            return new LearnKeyResult(LearnKeyStatus.Unavailable, Message: "Could not start key selection.");
        }

        using var reg = cancel.Register(() => {
            ClearPendingLearn(learnTcs);
            learnTcs.TrySetResult(new LearnKeyResult(LearnKeyStatus.Canceled, Message: "Key selection canceled."));
            _ = CancelLearnAsync(CancellationToken.None);
        });

        return await learnTcs.Task;
    }

    public async Task<bool> ArmL5Async(int motionThresholdPx, bool touchIsClick, CancellationToken cancel)
    {
        int clamped = Math.Clamp(motionThresholdPx, 0, 500);
        int t = touchIsClick ? 1 : 0;
        string cmd = clamped > 0
            ? string.Create(CultureInfo.InvariantCulture, $"arm_l5 motion={clamped} touch={t}\n")
            : string.Create(CultureInfo.InvariantCulture, $"arm_l5 touch={t}\n");
        string? reply = await SendCommandAsync(cmd, cancel);
        return reply != null && reply.StartsWith("ok l5", StringComparison.Ordinal);
    }

    public async Task<bool> DisarmL5Async(CancellationToken cancel)
    {
        string? reply = await SendCommandAsync("disarm_l5\n", cancel);
        return reply != null && reply.StartsWith("ok l5", StringComparison.Ordinal);
    }

    public async Task CancelLearnAsync(CancellationToken cancel)
    {
        lock (pendingSync) {
            pendingLearn?.TrySetResult(new LearnKeyResult(LearnKeyStatus.Canceled, Message: "Key selection canceled."));
            pendingLearn = null;
        }
        try {
            await SendCommandAsync("cancel_learn\n", cancel);
        } catch { }
    }

    async Task ConnectOnceAsync(CancellationToken cancel)
    {
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try {
            await s.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancel);
            connectionFailures = 0;
            socket = s;
        } catch {
            s.Dispose();
            throw;
        }
    }

    async Task<string?> SendCommandAsync(string command, CancellationToken cancel, bool initialKey = false)
    {
        var current = socket;
        if (current == null || !current.Connected) return null;

        await writeLock.WaitAsync(cancel);
        TaskCompletionSource<string> replyTcs;
        try {
            replyTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pendingSync) {
                pendingCommandReply = replyTcs;
            }
            byte[] bytes = Encoding.ASCII.GetBytes(command);
            await current.SendAsync(bytes, SocketFlags.None, cancel);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            // A late first reply still arms the key. Keep its waiter until disconnect or quit.
            if (!initialKey) timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            return await replyTcs.Task.WaitAsync(timeoutCts.Token);
        } catch {
            lock (pendingSync) {
                pendingCommandReply = null;
            }
            return null;
        } finally {
            writeLock.Release();
        }
    }

    async Task ReadLoopAsync(CancellationToken cancel)
    {
        byte[] buf = new byte[512];
        var sb = new StringBuilder(256);

        while (!cancel.IsCancellationRequested) {
            var current = socket;
            if (current == null || !current.Connected) {
                try {
                    await Task.Delay(1000, cancel);
                    await ConnectOnceAsync(cancel);
                    _ = ArmKeyAsync(activeEvdevCode, activeHasAltGr, cancel);
                } catch (OperationCanceledException) {
                    break;
                } catch {
                    ConnectionFailed();
                    continue;
                }
                current = socket;
                if (current == null) continue;
            }

            int n;
            try {
                n = await current.ReceiveAsync(buf, SocketFlags.None, cancel);
            } catch (OperationCanceledException) {
                break;
            } catch {
                n = 0;
            }

            if (n <= 0) {
                log?.Append("keyd disconnected");
                CloseSocket();
                FailPendingOnDisconnect();
                L5InputDetected?.Invoke("disconnect", Environment.TickCount64);
                ReleaseHeldKeyOnDisconnect();
                sb.Clear();
                continue;
            }

            for (int i = 0; i < n; i++) {
                char c = (char)buf[i];
                if (c == '\r') continue;
                if (c == '\n') {
                    string line = sb.ToString();
                    sb.Clear();
                    if (line.Length > 0) HandleLine(line);
                } else if (sb.Length < 256) {
                    sb.Append(c);
                }
            }
        }
    }

    internal void HandleLine(string line)
    {
        if (line.StartsWith("down ", StringComparison.Ordinal)) {
            if (long.TryParse(line[5..], CultureInfo.InvariantCulture, out long ts)) {
                lock (pendingSync) {
                    keyDown = true;
                    lastDownMonoMs = ts;
                    lastDownSeenMs = Environment.TickCount64;
                }
                KeyDown?.Invoke(ts);
            }
            return;
        }
        if (line.StartsWith("up ", StringComparison.Ordinal)) {
            if (long.TryParse(line[3..], CultureInfo.InvariantCulture, out long ts)) {
                lock (pendingSync) keyDown = false;
                KeyUp?.Invoke(ts);
            }
            return;
        }
        if (line.StartsWith("editor_", StringComparison.Ordinal) && line.Split(' ') is [var key, var time]
            && long.TryParse(time, out long when)) {
            EditorKey?.Invoke(key, when);
            return;
        }
        if (line.StartsWith("chord_aborted ", StringComparison.Ordinal)) {
            if (long.TryParse(line[14..], CultureInfo.InvariantCulture, out long ts)) ChordAborted?.Invoke(ts);
            return;
        }
        if (line.StartsWith("l5_editor ", StringComparison.Ordinal)) {
            if (long.TryParse(line[10..], CultureInfo.InvariantCulture, out long ts)) L5InputDetected?.Invoke("editor", ts);
            return;
        }
        if (line.StartsWith("l5_key ", StringComparison.Ordinal)) {
            if (long.TryParse(line[7..], CultureInfo.InvariantCulture, out long ts)) L5InputDetected?.Invoke("key", ts);
            return;
        }
        if (line.StartsWith("l5_button ", StringComparison.Ordinal)) {
            if (OverCapsule?.Invoke() != true && long.TryParse(line[10..], CultureInfo.InvariantCulture, out long ts)) L5InputDetected?.Invoke("button", ts);
            return;
        }
        if (line.StartsWith("l5_motion ", StringComparison.Ordinal)) {
            if (long.TryParse(line[10..], CultureInfo.InvariantCulture, out long ts)) L5InputDetected?.Invoke("motion", ts);
            return;
        }
        if (line.StartsWith("learned ", StringComparison.Ordinal)) {
            TaskCompletionSource<LearnKeyResult>? tcs;
            bool altGr;
            lock (pendingSync) {
                tcs = pendingLearn;
                altGr = pendingLearnAltGr;
                pendingLearn = null;
            }
            if (tcs != null && uint.TryParse(line[8..], CultureInfo.InvariantCulture, out uint code)) {
                string? refusal = LinuxActivationKeys.Refusal(code, altGr);
                tcs.TrySetResult(refusal == null
                    ? new LearnKeyResult(LearnKeyStatus.Learned, LinuxActivationKeys.FromEvdev(code, altGr))
                    : new LearnKeyResult(LearnKeyStatus.Refused, Message: refusal));
            }
            return;
        }
        if (line.Equals("learn_refused", StringComparison.Ordinal)) {
            CompleteLearn(new LearnKeyResult(LearnKeyStatus.Refused,
                Message: "Only Right Ctrl, Right Super, Right Alt, or an F key can be your activation key."));
            return;
        }
        if (line.Equals("learn_timeout", StringComparison.Ordinal)) {
            CompleteLearn(new LearnKeyResult(LearnKeyStatus.TimedOut, Message: "No key was pressed in time."));
            return;
        }

        TaskCompletionSource<string>? cmdReply;
        lock (pendingSync) {
            cmdReply = pendingCommandReply;
            pendingCommandReply = null;
        }
        cmdReply?.TrySetResult(line);
    }

    void CompleteLearn(LearnKeyResult result)
    {
        TaskCompletionSource<LearnKeyResult>? tcs;
        lock (pendingSync) {
            tcs = pendingLearn;
            pendingLearn = null;
        }
        tcs?.TrySetResult(result);
    }

    void ClearPendingLearn(TaskCompletionSource<LearnKeyResult> expected)
    {
        lock (pendingSync) {
            if (ReferenceEquals(pendingLearn, expected)) pendingLearn = null;
        }
    }

    void FailPendingOnDisconnect()
    {
        TaskCompletionSource<string>? cmd;
        TaskCompletionSource<LearnKeyResult>? learn;
        lock (pendingSync) {
            cmd = pendingCommandReply;
            pendingCommandReply = null;
            learn = pendingLearn;
            pendingLearn = null;
        }
        cmd?.TrySetResult("");
        learn?.TrySetResult(new LearnKeyResult(LearnKeyStatus.Unavailable, Message: "Key helper disconnected."));
    }

    void ReleaseHeldKeyOnDisconnect()
    {
        bool wasDown;
        long releaseTs = 0;
        lock (pendingSync) {
            wasDown = keyDown;
            keyDown = false;
            if (wasDown) {
                long elapsed = Math.Max(0, Environment.TickCount64 - lastDownSeenMs);
                releaseTs = lastDownMonoMs + elapsed;
            }
        }
        if (wasDown) {
            KeyUp?.Invoke(releaseTs);
        }
    }

    void CloseSocket()
    {
        Socket? s;
        lock (pendingSync) {
            s = Interlocked.Exchange(ref socket, null);
            if (keyReady) {
                keyReady = false;
                if (!disposed) ReadyChanged?.Invoke(false);
            }
        }
        try { s?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { loopCts?.Cancel(); } catch { }
        CloseSocket();
        try { readLoopTask?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        loopCts?.Dispose();
        writeLock.Dispose();
    }
}
