using System.Text;
using PFlow.Core;
using PFlow.Linux.Input;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Insertion;

/// Per-take controller driving PFlow.Core.LiveCursorState on Linux (GNOME IBus and Hyprland fcitx5).
public sealed class LinuxLiveCursorSession : IDisposable
{
    readonly LinuxSessionKind session;
    readonly IImeBridge? imeBridge;
    readonly KeydClient? keydClient;
    readonly Func<int, bool, CancellationToken, Task<bool>>? armL5;
    readonly Func<CancellationToken, Task<bool>>? disarmL5;
    readonly Func<bool> isFocusFollowsPointer;
    readonly Func<bool> isTapToClickEnabled;
    readonly Action<string>? onPreviewText;
    readonly TroubleshootingLog? log;
    readonly int motionThresholdPx;
    readonly string? takeNonce;
    readonly bool terminalDraft;
    bool terminalAtCursor, terminalCleared;
    readonly Func<bool>? isCurrentTake;
    readonly LiveCursorState state;
    readonly object sync = new();

    int nextSeq, updatesSent, confirmedShown, cut, maxMarkBytes;
    bool leftoverRecorded, l5Armed, subscribed, disposed;
    string latestText = "";

    public LiveCursorPhase Phase { get { lock (sync) return state.Phase; } }
    public int UpdatesSent { get { lock (sync) return updatesSent; } }
    public int ConfirmedShown { get { lock (sync) return confirmedShown; } }
    public bool LeftoverRecorded { get { lock (sync) return leftoverRecorded; } }

    public LinuxLiveCursorSession(
        LinuxSessionKind session, IImeBridge? imeBridge, KeydClient? keydClient = null,
        Action<string>? onPreviewText = null, TroubleshootingLog? log = null,
        Func<int, bool, CancellationToken, Task<bool>>? armL5 = null, Func<CancellationToken, Task<bool>>? disarmL5 = null,
        Func<bool>? isFocusFollowsPointer = null, Func<bool>? isTapToClickEnabled = null,
        int motionThresholdPx = FocusFollowsPointerProbe.DefaultMotionThresholdPx,
        string? takeNonce = null, Func<bool>? isCurrentTake = null, bool terminalDraft = false)
    {
        this.session = session;
        this.imeBridge = imeBridge;
        this.keydClient = keydClient;
        this.armL5 = armL5 ?? (keydClient != null ? keydClient.ArmL5Async : null);
        this.disarmL5 = disarmL5 ?? (keydClient != null ? keydClient.DisarmL5Async : null);
        this.isFocusFollowsPointer = isFocusFollowsPointer ?? (() => FocusFollowsPointerProbe.IsEnabled(session));
        this.isTapToClickEnabled = isTapToClickEnabled ?? (() => FocusFollowsPointerProbe.IsTouchpadTapToClickEnabled(session));
        this.onPreviewText = onPreviewText;
        this.log = log;
        this.motionThresholdPx = motionThresholdPx;
        this.takeNonce = takeNonce;
        this.terminalDraft = terminalDraft;
        this.isCurrentTake = isCurrentTake;
        state = new LiveCursorState();
    }

    bool IsOwned => isCurrentTake == null || isCurrentTake();

    public async Task BeginAsync(LiveCursorStartFacts facts, bool serviceAttached, CancellationToken cancel)
    {
        IReadOnlyList<LiveCursorAction> startActions;
        lock (sync) {
            if (disposed) return;
            startActions = state.Handle(LiveCursorEvent.KeyDown(facts.LiveEnabled, LiveCursorPolicy.CanShowAtCursor(facts)));
        }
        if (!startActions.Contains(LiveCursorAction.SelectSource)) {
            if (startActions.Contains(LiveCursorAction.ShowPreview)) {
                log?.Append($"live cursor: backup preview at key-down (reg={(facts.ServiceRegistered ? 1 : 0)} foc={(facts.HasFocusReport ? 1 : 0)} pid={facts.FrontPid}/{facts.FocusPid} cap={(facts.CanCompose ? 1 : 0)} pw={(facts.IsPassword ? 1 : 0)} sel={(facts.HasSelection ? 1 : 0)} oth={(facts.OtherComposing ? 1 : 0)} ro={(facts.ReadOnly ? 1 : 0)} sc={(facts.StartChecksPassed ? 1 : 0)} comp={(facts.ImeComposing ? 1 : 0)})");
            }
            return;
        }

        if (serviceAttached) {
            SetSubscriptions(true);
            await ArmL5Async(cancel);
            lock (sync) serviceAttached = l5Armed && state.Armed && !disposed;
            if (!serviceAttached) {
                SetSubscriptions(false);
                await DisarmL5Async();
            }
        }
        IReadOnlyList<LiveCursorAction> attachActions;
        lock (sync) {
            if (disposed) return;
            terminalAtCursor = terminalDraft && serviceAttached;
            attachActions = state.Handle(serviceAttached ? LiveCursorEvent.Attached() : LiveCursorEvent.AttachTimeout());
        }
        if (serviceAttached) {
            log?.Append("live cursor: showing");
            if (attachActions.Contains(LiveCursorAction.Mark)) {
                string pending; int seq;
                lock (sync) { pending = latestText; seq = nextSeq; }
                if (!string.IsNullOrWhiteSpace(pending) && seq > 0) await SendMarkAsync(seq, pending, cancel);
            }
        } else {
            log?.Append("live cursor: attach failed, backup preview");
            EmitLatestPreviewIfAny();
        }
    }

    public async Task OnLiveUpdateAsync(string text, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        IReadOnlyList<LiveCursorAction> actions; int seq;
        lock (sync) {
            if (disposed) return;
            latestText = text;
            seq = ++nextSeq;
            actions = state.Handle(LiveCursorEvent.Update(Encoding.UTF8.GetByteCount(text), seq));
        }
        foreach (var action in actions) {
            if (action == LiveCursorAction.Mark) await SendMarkAsync(seq, text, cancel);
            else if (action == LiveCursorAction.Clear) await ClearAndConfirmMidTakeAsync();
            else if (action is LiveCursorAction.ShowPreview or LiveCursorAction.UpdatePreview) EmitPreview(text);
            else if (action == LiveCursorAction.RecordLeftover) RecordLeftoverOnce();
        }
    }

    public async Task<LiveReleaseClear> PrepareForDeliveryAsync(CancellationToken cancel)
    {
        SetSubscriptions(false);
        IReadOnlyList<LiveCursorAction> actions;
        lock (sync) actions = state.Handle(LiveCursorEvent.ReleaseReady());

        bool cleared = false;
        if (actions.Contains(LiveCursorAction.ClearAndWait)) {
            var ack = await SendClearAsync(cancel);
            lock (sync) {
                if (ack.Ok && ack.Cleared) {
                    cleared = true;
                    actions = state.Handle(ack.Leftover ? LiveCursorEvent.ClearLeftover() : LiveCursorEvent.ClearConfirmed());
                } else {
                    actions = state.Handle(LiveCursorEvent.ClearTimeout());
                }
            }
        }
        if (actions.Contains(LiveCursorAction.RecordLeftover)) RecordLeftoverOnce();
        await DisarmL5Async();
        bool refuseComposing = actions.Contains(LiveCursorAction.RefuseComposing);
        lock (sync) {
            cleared |= terminalCleared;
            if (refuseComposing) log?.Append("live cursor: clear unconfirmed -> refusal 6");
            log?.Append($"live cursor summary: updates={updatesSent} shown={confirmedShown} cleared={(cleared ? 1 : 0)} leftover={(leftoverRecorded ? 1 : 0)} maxBytes={maxMarkBytes}");
            return new LiveReleaseClear(refuseComposing, leftoverRecorded, cleared, updatesSent, confirmedShown);
        }
    }

    public async Task CancelAsync()
    {
        SetSubscriptions(false);
        if (!IsOwned) return;
        IReadOnlyList<LiveCursorAction> actions;
        lock (sync) actions = state.Handle(LiveCursorEvent.Cancel());
        if (actions.Contains(LiveCursorAction.Clear)) await SendClearAsync(CancellationToken.None);
        await DisarmL5Async();
    }

    public void OnUserInputL5(string reason)
    {
        if (!IsOwned) return;
        IReadOnlyList<LiveCursorAction> actions;
        lock (sync) {
            if (disposed) return;
            actions = state.Handle(LiveCursorEvent.UserKeyOrClick(clearConfirmed: false));
        }
        if (actions.Count > 0) {
            log?.Append($"live cursor: l5 stop reason={reason}");
            _ = HandleStopActionsAsync(actions);
        }
    }

    internal string? PlainKey { get; private set; }

    public void OnServiceCompositionEnded(string reason, bool leftover)
    {
        if (!IsOwned) return;
        log?.Append($"live cursor: ended reason={(reason.StartsWith("editor_", StringComparison.Ordinal) ? "key" : reason)} leftover={(leftover ? 1 : 0)}");
        IReadOnlyList<LiveCursorAction> actions;
        lock (sync) {
            if (disposed) return;
            if (!leftover && reason.StartsWith("editor_", StringComparison.Ordinal)) {
                PlainKey = reason;
                reason = "key";
            }
            terminalCleared = terminalAtCursor && !leftover;
            actions = state.Phase == LiveCursorPhase.Stopped
                ? state.Handle(leftover ? LiveCursorEvent.ClearLeftover() : LiveCursorEvent.ClearConfirmed())
                : state.Handle(leftover ? LiveCursorEvent.UserKeyOrClickLeftover()
                    : reason == "key" ? LiveCursorEvent.UserKeyOrClick(clearConfirmed: true)
                    : LiveCursorEvent.AppEndedComposition(clearConfirmed: true));
        }
        if (actions.Contains(LiveCursorAction.RecordLeftover)) RecordLeftoverOnce();
        if (actions.Contains(LiveCursorAction.ShowPreview)) EmitLatestPreviewIfAny();
        _ = DisarmL5Async();
    }

    async Task HandleStopActionsAsync(IReadOnlyList<LiveCursorAction> actions)
    {
        if (actions.Contains(LiveCursorAction.Clear)) await ClearAndConfirmMidTakeAsync();
        await DisarmL5Async();
        if (actions.Contains(LiveCursorAction.RecordLeftover)) RecordLeftoverOnce();
        if (actions.Contains(LiveCursorAction.ShowPreview)) EmitLatestPreviewIfAny();
    }

    internal static (string Text, int Cut) TerminalTail(string text, int previous) =>
        TerminalText.Mark(text, previous);

    async Task SendMarkAsync(int seq, string text, CancellationToken cancel)
    {
        if (!IsOwned) return;
        if (imeBridge == null) {
            IReadOnlyList<LiveCursorAction> fail;
            lock (sync) fail = state.Handle(LiveCursorEvent.MarkFailed());
            await HandleStopActionsAsync(fail);
            return;
        }
        lock (sync) {
            if (!l5Armed || state.Phase != LiveCursorPhase.Showing || disposed) return;
            (text, cut) = terminalAtCursor ? TerminalTail(text, cut) : LiveCursorState.Shown(text, cut);
            maxMarkBytes = Math.Max(maxMarkBytes, Encoding.UTF8.GetByteCount(text));
            updatesSent++;
        }
        ImeAck ack;
        if (string.IsNullOrEmpty(takeNonce)) ack = new ImeAck(false, "no_take");
        else {
            try { ack = await imeBridge.UpdatePreeditAsync((uint)seq, text, takeNonce, cancel); }
            catch { ack = new ImeAck(false, "disconnected"); }
        }

        IReadOnlyList<LiveCursorAction> followUp;
        lock (sync) {
            if (ack.Ok) { confirmedShown++; followUp = state.Handle(LiveCursorEvent.Ack(seq)); }
            else if (ack.Reason == "timeout") followUp = state.Handle(LiveCursorEvent.AckTimeout());
            else if (ack.Reason is "disconnected" or "not_connected") followUp = state.Handle(LiveCursorEvent.HelperDied());
            else followUp = state.Handle(LiveCursorEvent.MarkFailed());
        }
        if (followUp.Count > 0) await HandleStopActionsAsync(followUp);
    }

    async Task ClearAndConfirmMidTakeAsync()
    {
        var ack = await SendClearAsync(CancellationToken.None);
        IReadOnlyList<LiveCursorAction> followUp;
        lock (sync) {
            terminalCleared = terminalAtCursor && ack is { Ok: true, Cleared: true, Leftover: false };
            followUp = ack is { Ok: true, Cleared: true }
                ? state.Handle(ack.Leftover ? LiveCursorEvent.ClearLeftover() : LiveCursorEvent.ClearConfirmed())
                : [];
        }
        if (followUp.Contains(LiveCursorAction.RecordLeftover)) RecordLeftoverOnce();
    }

    async Task<ImeAck> SendClearAsync(CancellationToken cancel)
    {
        if (imeBridge == null || !IsOwned || string.IsNullOrEmpty(takeNonce)) return new ImeAck(false, "not_connected");
        try { return await imeBridge.ClearPreeditAsync(takeNonce, cancel); }
        catch { return new ImeAck(false, "disconnected"); }
    }

    async Task ArmL5Async(CancellationToken cancel)
    {
        if (armL5 == null || !IsOwned) return;
        int threshold = 0;
        bool touchClick = true;
        try { threshold = isFocusFollowsPointer() ? motionThresholdPx : 0; } catch { }
        try { touchClick = isTapToClickEnabled(); } catch { }
        try { l5Armed = await armL5(threshold, touchClick, cancel); } catch { l5Armed = false; }
    }

    async Task DisarmL5Async()
    {
        if (disarmL5 == null || !IsOwned) return;
        lock (sync) {
            if (!l5Armed) return;
            l5Armed = false;
        }
        try { await disarmL5(CancellationToken.None); } catch { }
    }

    void SetSubscriptions(bool on)
    {
        lock (sync) {
            if (on ? (subscribed || disposed) : !subscribed) return;
            subscribed = on;
        }
        if (on) {
            if (keydClient != null) keydClient.L5InputDetected += OnKeydL5;
            if (imeBridge != null) imeBridge.CompositionEnded += OnServiceCompositionEnded;
        } else {
            if (keydClient != null) keydClient.L5InputDetected -= OnKeydL5;
            if (imeBridge != null) imeBridge.CompositionEnded -= OnServiceCompositionEnded;
        }
    }

    void OnKeydL5(string reason, long timestamp)
    {
        // Buttons stay armed so a capsule click never opens a gap in protection.
        if (reason != "button") lock (sync) l5Armed = false;
        if (reason == "editor") _ = ClearIfMissedAsync();
        else OnUserInputL5(reason);
    }

    async Task ClearIfMissedAsync()
    {
        // The physical helper can beat the input method to the same key. Give
        // its synchronous pre-key clear first turn. Timeout never authorizes paste.
        await Task.Delay(40);
        lock (sync) {
            if (!subscribed || disposed || state.Phase == LiveCursorPhase.Stopped) return;
        }
        OnUserInputL5("key");
    }

    void RecordLeftoverOnce()
    {
        bool emit;
        lock (sync) { emit = !leftoverRecorded; leftoverRecorded = true; }
        if (emit) log?.Append("live leftover=1");
    }

    void EmitLatestPreviewIfAny() { string t; lock (sync) t = latestText; EmitPreview(t); }
    void EmitPreview(string text) { if (!terminalAtCursor && IsOwned && !string.IsNullOrWhiteSpace(text)) onPreviewText?.Invoke(text); }

    public void Dispose()
    {
        lock (sync) { if (disposed) return; disposed = true; }
        SetSubscriptions(false);
        _ = DisarmL5Async();
    }
}
