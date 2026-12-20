using PFlow.Core;
using PFlow.Linux.Input;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Insertion;

public sealed record CopyCardOffer(
    string Text,
    string Reason,
    DeliveryCard Card = DeliveryCard.CopyOnly,
    string? AfterCopy = null,
    bool Saved = true);

public sealed record InsertionOutcome(
    bool Inserted,
    InsertionRoute RouteUsed,
    bool SavedToHistory,
    CopyCardOffer? CopyCard,
    DeliveryRefusal? Refusal = null,
    string? TemplateNotice = null,
    string? SpacingLog = null);

/// Enforces the single-transport Linux dictation contract:
/// - Hyprland/X11: GuardedPasteInserter (window checked at key-down, at paste-time, and right before the paste shortcut).
/// - GNOME Wayland: ibus-pflow commit on release only (no preedit, never re-begun after focus moves).
/// - Shared PFlow.Core Delivery.Decide (refusals 1-7) and InsertionSpacing (Unwatched).
public sealed class LinuxInsertionCoordinator
{
    readonly LinuxSessionKind session;
    readonly IActiveWindowProvider activeWindow;
    readonly IAtSpiTargetProbe a11yProbe;
    readonly IImeBridge? imeBridge;
    readonly GuardedPasteInserter? pasteInserter;
    readonly StateStore? stateStore;
    readonly Action<CopyCardOffer>? onCopyCard;
    readonly TroubleshootingLog? log;
    readonly IGnomeInputSourceMonitor? gnomeInputSource;
    readonly IGnomeInputSourceSwitcher? gnomeSwitcher;
    readonly KeydClient? keydClient;
    readonly Func<bool>? isFocusFollowsPointer;
    readonly Func<bool>? isTapToClickEnabled;
    readonly Func<int, bool, CancellationToken, Task<bool>>? armL5;
    readonly Func<CancellationToken, Task<bool>>? disarmL5;
    readonly Func<Func<bool>, Task<bool>>? runHistoryWrite;
    readonly Func<string, CancellationToken, Task<bool>>? copySecretToClipboard;
    readonly Func<bool>? isComposing;
    readonly int ownPid;
    readonly int keyWaitLimitMs;
    readonly CaretSpacing spacing = new();
    readonly object captureSync = new();

    // Used only by the single-take BeginTakeAsync/FinishTakeAsync overloads (CLI and direct coordinator tests).
    KeyDownCapture? legacyCapture;
    // Tracks which capture owns the single IME active take so a late cancel of an earlier take
    // never cancels a newer take's IME nonce.
    KeyDownCapture? activeImeCapture;
    int loggedViewerUnavailable;

    internal LinuxRemoteViewers? Viewers { get; init; } = LinuxTargetGuard.Viewers;

    internal void LogViewerListIfUnavailable()
    {
        if ((Viewers == null || !NoTypePlaces.ViewerListAvailable) &&
            Interlocked.Exchange(ref loggedViewerUnavailable, 1) == 0) {
            log?.Append(LinuxRemoteViewers.UnavailableLog);
        }
    }

    public CaretSpacing Spacing => spacing;

    public LinuxInsertionCoordinator(
        LinuxSessionKind session,
        IActiveWindowProvider activeWindow,
        IAtSpiTargetProbe a11yProbe,
        IImeBridge? imeBridge = null,
        GuardedPasteInserter? pasteInserter = null,
        StateStore? stateStore = null,
        Action<CopyCardOffer>? onCopyCard = null,
        TroubleshootingLog? log = null,
        IGnomeInputSourceMonitor? gnomeInputSource = null,
        Func<Func<bool>, Task<bool>>? runHistoryWrite = null,
        Func<string, CancellationToken, Task<bool>>? copySecretToClipboard = null,
        Func<bool>? isComposing = null,
        int? ownPid = null,
        int keyWaitLimitMs = Delivery.KeyWaitLimitMs,
        IGnomeInputSourceSwitcher? gnomeSwitcher = null,
        KeydClient? keydClient = null,
        Func<bool>? isFocusFollowsPointer = null,
        Func<int, bool, CancellationToken, Task<bool>>? armL5 = null,
        Func<CancellationToken, Task<bool>>? disarmL5 = null,
        Func<bool>? isTapToClickEnabled = null)
    {
        this.session = session;
        this.activeWindow = activeWindow;
        this.a11yProbe = a11yProbe;
        this.imeBridge = imeBridge;
        this.pasteInserter = pasteInserter;
        this.stateStore = stateStore;
        this.onCopyCard = onCopyCard;
        this.log = log;
        this.gnomeInputSource = gnomeInputSource;
        this.gnomeSwitcher = gnomeSwitcher;
        this.keydClient = keydClient;
        this.isFocusFollowsPointer = isFocusFollowsPointer;
        this.isTapToClickEnabled = isTapToClickEnabled;
        this.armL5 = armL5;
        this.disarmL5 = disarmL5;
        this.runHistoryWrite = runHistoryWrite;
        this.copySecretToClipboard = copySecretToClipboard;
        this.isComposing = isComposing;
        this.ownPid = ownPid ?? Environment.ProcessId;
        this.keyWaitLimitMs = Math.Max(0, keyWaitLimitMs);
    }

    /// Key-down: record app and top-level window (and bind IME take + live-cursor session).
    /// Returns the per-take KeyDownCapture so concurrent or late-finishing cancels never erase another take's window.
    public async Task<(bool Allowed, KeyDownCapture? Capture)> BeginTakeWithCaptureAsync(
        CancellationToken cancel,
        bool liveEnabled = false,
        uint triggerEvdevKey = LinuxActivationKeys.KeyRightCtrl,
        Action<string>? onPreviewText = null,
        Func<bool>? isCurrentTake = null)
    {
        var route = LinuxTargetGuard.FixedRoute(session);
        var win = SafeGetActiveWindow();
        long activationAtStart = SafeGetWindowActivationGen();
        long generationAtStart = SafeGetImeFocusGen();
        var ime = SafeGetImeFocus();
        var a11y = SafeProbeA11y(win?.Pid);

        string? startRefusal = LinuxTargetGuard.RefuseKeyDown(win, ime, a11y, ownPid);
        if (startRefusal != null) {
            log?.Append("take refused at key-down");
            return (false, null);
        }

        if (cancel.IsCancellationRequested) {
            return (false, null);
        }

        bool switchedGnome = false, replacementTimedOut = false;
        uint gnomeOwnerToken = 0;
        bool foreignComposing = false;
        if (session == LinuxSessionKind.GnomeWayland && gnomeSwitcher != null) {
            var sw = gnomeSwitcher.SwitchInForTake(out gnomeOwnerToken);
            switchedGnome = sw == GnomeSwitchOutcome.Switched;
            if (switchedGnome || (sw == GnomeSwitchOutcome.AlreadyActive && imeBridge?.WaitingForReplacement == true)) {
                // IBus starts the replacement when its input source is activated.
                long started = Environment.TickCount64;
                long deadline = started + 450;
                long capDeadline = 0;
                while (!cancel.IsCancellationRequested && Environment.TickCount64 < deadline) {
                    ime = SafeGetImeFocus();
                    if (imeBridge?.WaitingForReplacement == true) deadline = started + 2500;
                    if (ime is { Connected: true, Focused: true }) {
                        if (ime.PreeditSupported) break;
                        if (capDeadline == 0) capDeadline = Math.Min(deadline, Environment.TickCount64 + 60);
                        if (Environment.TickCount64 >= capDeadline) break;
                    }
                    try { await Task.Delay(15, cancel); } catch (OperationCanceledException) { break; }
                }
                ime = SafeGetImeFocus();
                replacementTimedOut = imeBridge?.WaitingForReplacement == true && ime?.Connected != true &&
                    Environment.TickCount64 >= started + 2500;
                try { gnomeInputSource?.Refresh(); } catch { }
                if (cancel.IsCancellationRequested) {
                    if (switchedGnome) gnomeSwitcher.RestoreIfSwitched(gnomeOwnerToken);
                    return (false, null);
                }
                if (LinuxTargetGuard.RefuseKeyDown(win, ime, a11y, ownPid) != null) {
                    if (switchedGnome) gnomeSwitcher.RestoreIfSwitched(gnomeOwnerToken);
                    log?.Append("take refused at key-down after switch");
                    return (false, null);
                }
            } else if (sw == GnomeSwitchOutcome.ForeignComposing) {
                foreignComposing = true;
            }
        }

        var watch = session == LinuxSessionKind.HyprlandWlroots ? HyprlandFocusWatch.Start(win?.WindowId ?? 0) : null;
        bool bindIme = imeBridge != null && ime is { Connected: true, Focused: true } &&
            (route == InsertionRoute.Ime ||
             (liveEnabled && session == LinuxSessionKind.HyprlandWlroots && ime.PreeditSupported));
        bool imeTakeBegan = false;
        bool imeAckHasSelection = false;
        string? imeNonce = null;
        long imeFocusGen = SafeGetImeFocusGen();
        if (bindIme) {
            try {
                var ack = await imeBridge!.BeginTakeAsync(triggerEvdevKey, cancel);
                imeTakeBegan = ack.Ok;
                imeNonce = ack.Nonce;
                imeAckHasSelection = ack.HasSelection;
                if (!ack.Ok && string.Equals(ack.Reason, "other_composing", StringComparison.Ordinal)) {
                    foreignComposing = true;
                }
                if (!ack.Ok && !string.IsNullOrEmpty(ack.Reason)) {
                    log?.Append($"ime begin_take refused: reason={ack.Reason}");
                }
                imeFocusGen = ack.FocusGeneration > 0 ? ack.FocusGeneration : SafeGetImeFocusGen();
            } catch {
                imeTakeBegan = false;
            }
        }

        LogViewerListIfUnavailable();
        string? terminalReason = LinuxTargetGuard.TerminalReason(win, ime, a11y, Viewers);
        bool embedded = NoTypePlaces.Refusal("", "", "", a11y?.ElementClass) != null;
        bool terminalPaste = !embedded && LinuxTargetGuard.SupportsTerminalPaste(session, win, Viewers);
        // Ghostty accepts preedit but clips it against the right edge. Keep its card.
        bool qualified = terminalPaste && session == LinuxSessionKind.HyprlandWlroots &&
            win!.Program.ToLowerInvariant() is "foot" or "footclient" or "alacritty" or "kitty" &&
            ime is { Engine: "fcitx5", Focused: true, PreeditSupported: true } &&
            imeTakeBegan && !string.IsNullOrEmpty(imeNonce) && imeBridge!.HasActiveTake &&
            win == SafeGetActiveWindow() && imeFocusGen == SafeGetImeFocusGen();
        // A candidate still has to arm the input guard in BeginAsync before it may draw.
        bool terminalDraft = TerminalText.Draft(liveEnabled, qualified, guard: armL5 != null || keydClient != null,
            password: false, remote: terminalReason == NoTypePlaces.Remote, blocked: embedded, key: terminalPaste) == TerminalDraft.Mark;
        LinuxLiveCursorSession? liveSession = null;
        if (liveEnabled) {
            liveSession = new LinuxLiveCursorSession(
                session,
                imeBridge,
                keydClient,
                onPreviewText,
                log,
                armL5,
                disarmL5,
                isFocusFollowsPointer,
                isTapToClickEnabled,
                terminalDraft: terminalDraft,
                takeNonce: imeNonce,
                isCurrentTake: isCurrentTake);
            var facts = BuildLiveStartFacts(win, ime, a11y, liveEnabled, imeTakeBegan, foreignComposing, imeAckHasSelection, terminalDraft);
            try { await liveSession.BeginAsync(facts, serviceAttached: imeTakeBegan, cancel); }
            catch { watch?.Dispose(); throw; }
        }

        var capture = new KeyDownCapture(
            StartingWindow: a11y?.Activation,
            TerminalPaste: terminalPaste,
            TerminalReason: terminalReason,
            AppId: LinuxTargetGuard.ResolveAppId(win, a11y),
            WindowId: LinuxTargetGuard.ResolveWindowId(win),
            AppName: win?.Program ?? ime?.Program ?? a11y?.AppName,
            ImeTakeBegan: imeTakeBegan,
            ImeFocusGen: imeFocusGen,
            Route: route,
            WindowActivationGen: session == LinuxSessionKind.HyprlandWlroots ? activationAtStart : SafeGetWindowActivationGen(),
            LiveSession: liveSession,
            SwitchedGnomeSource: switchedGnome,
            ReplacementTimedOut: replacementTimedOut,
            ImeTakeNonce: imeNonce,
            GnomeSwitchOwnerToken: gnomeOwnerToken,
            IsCurrentTake: isCurrentTake) {
            WindowWatch = watch,
            Field = a11y?.Field,
            StartingFcitxGeneration = ime is { Engine: "fcitx5", Connected: true, Focused: true } ? generationAtStart : null
        };

        if (imeTakeBegan) {
            lock (captureSync) activeImeCapture = capture;
        }
        return (true, capture);
    }

    LiveCursorStartFacts BuildLiveStartFacts(
        ActiveWindowInfo? win,
        ImeFocusState? ime,
        TargetAccessibilitySnapshot? a11y,
        bool liveEnabled,
        bool imeTakeBegan,
        bool foreignComposing,
        bool imeAckHasSelection, bool terminalDraft)
    {
        bool sessionSupportsLive = session is LinuxSessionKind.GnomeWayland or LinuxSessionKind.HyprlandWlroots;
        bool serviceRegistered = sessionSupportsLive && imeBridge != null && ime is { Connected: true };
        bool hasFocusReport = serviceRegistered && ime is { Focused: true } && imeTakeBegan;

        bool isPassword = ime is { IsPassword: true } ||
            (a11y is { Available: true } a1 && (a1.IsPassword || a1.Role == AtSpiRoles.PasswordText));
        bool isTerminal = LinuxTargetGuard.TerminalReason(win, ime, a11y, Viewers) != null;
        bool isMenu = a11y is { Available: true, IsMenu: true };
        bool readOnly = a11y is { Available: true, ReadOnly: true };
        bool hasSelection = ime is { HasSelection: true } || imeAckHasSelection || a11y is { Available: true, HasSelection: true };
        bool otherComposing = foreignComposing || ime is { OtherComposing: true };
        bool startChecksPassed = !isPassword && (!isTerminal || terminalDraft) && !isMenu && !readOnly && !otherComposing;

        uint frontPid = ResolveFrontPid(win, a11y, hasFocusReport);
        uint focusPid = ResolveFocusPid(session, win, ime, hasFocusReport, frontPid);
        long frontWindow = win?.WindowId ?? 0;
        long focusWindow = focusPid == frontPid ? frontWindow : 0;

        return new LiveCursorStartFacts(
            LiveEnabled: liveEnabled,
            ServiceRegistered: serviceRegistered,
            HasFocusReport: hasFocusReport,
            FrontWindow: frontWindow,
            FrontPid: frontPid,
            FocusWindow: focusWindow,
            FocusPid: focusPid,
            CanCompose: ime is { PreeditSupported: true },
            IsPassword: isPassword,
            HasSelection: hasSelection,
            OtherComposing: otherComposing,
            ReadOnly: readOnly,
            StartChecksPassed: startChecksPassed,
            ImeComposing: SafeIsComposing());
    }

    static uint ResolveFrontPid(ActiveWindowInfo? win, TargetAccessibilitySnapshot? a11y, bool hasFocusReport)
    {
        if (win is { Pid: > 0 }) return (uint)win.Pid;
        if (a11y is { Available: true, SenderPid: > 0 }) return (uint)a11y.SenderPid;
        return hasFocusReport ? 1u : 0u;
    }

    // fcitx5 reports client binary name (not PID); bidirectional match handles versioned names (e.g. python3.14 vs python3).
    static uint ResolveFocusPid(
        LinuxSessionKind session,
        ActiveWindowInfo? win,
        ImeFocusState? ime,
        bool hasFocusReport,
        uint frontPid)
    {
        if (!hasFocusReport || frontPid == 0) return 0u;
        if (session == LinuxSessionKind.HyprlandWlroots && win != null && !string.IsNullOrWhiteSpace(ime?.Program)) {
            static string Norm(string? s) => Path.GetFileName((s ?? "").Trim()).ToLowerInvariant().Replace(".bin", "").Replace("-bin", "");
            string p = Norm(ime.Program), wp = Norm(win.Program), wc = Norm(win.WindowClass);
            bool m = (wp.Length > 0 && (wp.Contains(p) || p.Contains(wp))) || (wc.Length > 0 && (wc.Contains(p) || p.Contains(wc)));
            if (p.Length > 0 && (wp.Length > 0 || wc.Length > 0) && !m) return 0u;
        }
        return frontPid;
    }

    /// Key-down: record app and top-level window (and bind IBus take on GNOME).
    /// Refuses to start only for a password field or pFlow's own window.
    public async Task<bool> BeginTakeAsync(CancellationToken cancel)
    {
        var (allowed, capture) = await BeginTakeWithCaptureAsync(cancel);
        lock (captureSync) legacyCapture = allowed ? capture : null;
        return allowed;
    }

    public async Task CancelTakeAsync(CancellationToken cancel, KeyDownCapture? capture = null)
    {
        KeyDownCapture? cap = capture;
        if (cap == null) {
            lock (captureSync) {
                cap = legacyCapture;
                legacyCapture = null;
            }
        }
        cap?.WindowWatch?.Dispose();
        if (cap?.LiveSession != null) {
            try { await cap.LiveSession.CancelAsync(); } catch { }
            cap.LiveSession.Dispose();
        }
        await CancelImeIfOwnedAsync(cap, cancel);
        if (cap is { SwitchedGnomeSource: true }) {
            gnomeSwitcher?.RestoreIfSwitched(cap.GnomeSwitchOwnerToken);
        }
    }

    async Task CancelImeIfOwnedAsync(KeyDownCapture? cap, CancellationToken cancel)
    {
        if (cap == null || imeBridge == null) return;
        if (cap.Route != InsertionRoute.Ime && !cap.ImeTakeBegan) return;
        bool owned;
        lock (captureSync) {
            owned = ReferenceEquals(activeImeCapture, cap);
            if (owned) activeImeCapture = null;
        }
        if (owned && !string.IsNullOrEmpty(cap.ImeTakeNonce)) {
            try { await imeBridge.CancelTakeAsync(cap.ImeTakeNonce, cancel); } catch { }
        }
    }

    public async Task<InsertionOutcome> FinishTakeAsync(
        string text,
        Preferences preferences,
        CancellationToken cancel,
        double? durationSeconds = null,
        Func<bool>? isTriggerKeyHeld = null,
        KeyDownCapture? capture = null,
        bool editorKeyUnconfirmed = false)
    {
        if (capture == null) {
            lock (captureSync) {
                capture = legacyCapture;
                legacyCapture = null;
            }
        }

        try {
            if (string.IsNullOrWhiteSpace(text)) {
                if (capture?.LiveSession != null) {
                    try { await capture.LiveSession.CancelAsync(); } catch { }
                }
                await CancelImeIfOwnedAsync(capture, cancel);
                return new InsertionOutcome(false, InsertionRoute.CopyCardOnly, SavedToHistory: false, CopyCard: null);
            }

            var route = capture?.Route ?? LinuxTargetGuard.FixedRoute(session);
            var initialWin = SafeGetActiveWindow();
            string? appName = capture?.AppName ?? initialWin?.Program ?? SafeGetImeFocus()?.Program;

            // Plan: save to History BEFORE waiting for keys / paste-time check / dispatch.
            // Match Windows DictationPipeline.cs:27: a take canceled before delivery writes nothing to History.
            cancel.ThrowIfCancellationRequested();
            var historyEntry = CreateHistoryEntry(text, durationSeconds, appName, "Pending insertion");
            bool savedHistory = await SaveToHistoryAsync(historyEntry);

            // Wait up to 2 s for the trigger key to be released.
            bool keysStillHeld = await WaitForKeysUpAsync(isTriggerKeyHeld, cancel);
            cancel.ThrowIfCancellationRequested();

            // L6: Clear live words at cursor after finished text is ready and keys are up,
            // waiting up to 500 ms for confirmation before the one delivery.
            LiveReleaseClear liveClear = default;
            if (capture?.LiveSession != null) {
                liveClear = await capture.LiveSession.PrepareForDeliveryAsync(CancellationToken.None);
            }

            // Paste-time check (only refusals 1-7; every read exception-safe; unknown = fine).
            var win = SafeGetActiveWindow();
            var ime = SafeGetImeFocus();
            var a11y = SafeProbeA11y(win?.Pid);
            var gnomeStatus = SafeGetGnomeStatus();
            bool composing = SafeIsComposing() || liveClear.RefuseComposing;

            bool imeTakeLost = route == InsertionRoute.Ime &&
                capture is { ImeTakeBegan: true } &&
                imeBridge != null &&
                !imeBridge.HasActiveTake;

            LogViewerListIfUnavailable();
            long currentImeFocusGen = SafeGetImeFocusGen();
            var decision = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
                Session: session,
                KeyDown: capture,
                Window: win,
                Ime: ime,
                Accessibility: a11y,
                GnomeInputSource: gnomeStatus,
                KeysStillHeld: keysStillHeld,
                ClipboardUnavailable: false,
                Composing: composing,
                ImeTakeLost: imeTakeLost,
                WindowActivationGen: SafeGetWindowActivationGen(),
                LastFocusLoss: route == InsertionRoute.Ime ? imeBridge?.LastFocusLoss ?? 0 : 0,
                ImeFocusGen: currentImeFocusGen), Viewers);

            if (editorKeyUnconfirmed && decision.ShouldSend)
                decision = new(false, Card: DeliveryCard.CopyOnly, Status: NoTypePlaces.Terminal);

            // History already holds the original paragraphs. Only the terminal gets a single line.
            if (capture?.TerminalReason != null || capture?.TerminalPaste == true ||
                decision.Refusal == DeliveryRefusal.TerminalOrRemote) {
                cancel.ThrowIfCancellationRequested();
                string? line = decision.Status == NoTypePlaces.Remote ? text : TerminalText.Payload(text);
                if (line == null) {
                    await CancelImeIfOwnedAsync(capture, CancellationToken.None);
                    await UpdateHistoryStatusAsync(historyEntry, NoTypePlaces.Terminal);
                    return new(false, InsertionRoute.CopyCardOnly, savedHistory, null);
                }
                bool key = capture?.TerminalPaste == true && pasteInserter != null;
                if (TerminalText.CanPaste(key, decision.Refusal == DeliveryRefusal.Password,
                    decision.Status == NoTypePlaces.Remote, !decision.ShouldSend, cancel.IsCancellationRequested, liveClear)) {
                    return await DispatchPasteOnceAsync(historyEntry, savedHistory, capture, line, line,
                        capture!.WindowId!.Value, preferences.CopyDictationToClipboard, "terminal", cancel, originalText: text);
                }
                await CancelImeIfOwnedAsync(capture, CancellationToken.None);
                if (preferences.CopyDictationToClipboard &&
                    Delivery.ShouldKeepOnRefusal(decision, preferences.CopyDictationToClipboard))
                    await PutSecretClipboardAsync(line, cancel);
                return await TerminalCardAsync(historyEntry, savedHistory, capture, line, decision.Refusal,
                    decision.Status, !TerminalText.ClearConfirmed(liveClear));
            }

            if (!decision.ShouldSend) {
                cancel.ThrowIfCancellationRequested();
                await CancelImeIfOwnedAsync(capture, CancellationToken.None);
                return await HandleRefusalAsync(historyEntry, savedHistory, capture, text, decision, preferences.CopyDictationToClipboard, CancellationToken.None);
            }

            // Compute spacing using shared PFlow.Core rule (Unwatched: usable read decides first; fact only when no usable read).
            long endWindowKey = LinuxTargetGuard.SpacingWindowKey(win, a11y, currentImeFocusGen, capture);
            long captureWindowKey = LinuxTargetGuard.SpacingWindowKeyFromCapture(capture);
            long startWindowKey = captureWindowKey > 0 ? captureWindowKey : endWindowKey;
            spacing.OnWindowChanged(startWindowKey);
            FieldState? readable = ReadCaretForSpacing(route, ime, a11y);
            var prepared = InsertionSpacing.PrepareForDelivery(text, null, readable, null, spacing.State, SpacingFactMode.Unwatched);
            string spacingLog = prepared.LogSummary();
            log?.Append(spacingLog);

            // Single fixed transport per desktop, sent once, never retried.
            cancel.ThrowIfCancellationRequested();
            if (route == InsertionRoute.Ime) {
                return await DispatchImeOnceAsync(
                    historyEntry, savedHistory, capture, text, prepared.Text, endWindowKey,
                    preferences.CopyDictationToClipboard, spacingLog, currentImeFocusGen);
            }

            if (route == InsertionRoute.GuardedClipboardPaste && pasteInserter != null) {
                return await DispatchPasteOnceAsync(
                    historyEntry, savedHistory, capture, text, prepared.Text, endWindowKey,
                    preferences.CopyDictationToClipboard, spacingLog, cancel);
            }

            var unavailable = Delivery.SendFailed(clipboardAvailable: false);
            return await HandleRefusalAsync(historyEntry, savedHistory, capture, text, unavailable, preferences.CopyDictationToClipboard, CancellationToken.None, spacingLog);
        } finally {
            capture?.WindowWatch?.Dispose();
            capture?.LiveSession?.Dispose();
            if (capture is { Route: InsertionRoute.GuardedClipboardPaste, ImeTakeBegan: true }) {
                await CancelImeIfOwnedAsync(capture, CancellationToken.None);
            }
            if (capture is { SwitchedGnomeSource: true }) {
                gnomeSwitcher?.RestoreIfSwitched(capture.GnomeSwitchOwnerToken);
            }
        }
    }

    async Task<InsertionOutcome> DispatchImeOnceAsync(
        Transcript historyEntry,
        bool savedHistory,
        KeyDownCapture? capture,
        string unpadded,
        string padded,
        long frontWindowKey,
        bool keepClipboard,
        string spacingLog,
        long focusGeneration)
    {
        if (imeBridge == null) {
            var blocked = Delivery.SendFailed(clipboardAvailable: true);
            return await HandleRefusalAsync(historyEntry, savedHistory, capture, unpadded, blocked, keepClipboard, CancellationToken.None, spacingLog);
        }

        ImeAck ack;
        if (string.IsNullOrEmpty(capture?.ImeTakeNonce)) {
            ack = new ImeAck(false, "no_take");
        } else {
            try {
                ack = await imeBridge.CommitAtFocusAsync(padded, capture.ImeTakeNonce, focusGeneration, CancellationToken.None);
            } catch {
                ack = new ImeAck(false, "disconnected");
            }
        }

        if (ack.Ok) {
            spacing.OnPasted(padded, frontWindowKey);
            if (keepClipboard) {
                await PutSecretClipboardAsync(unpadded, CancellationToken.None);
            }
            await UpdateHistoryStatusAsync(historyEntry, "Inserted");
            log?.Append("insert ok: route=ime");
            return new InsertionOutcome(true, InsertionRoute.Ime, savedHistory, CopyCard: null, SpacingLog: spacingLog);
        }

        // Never re-begin after focus moves or commit refusal.
        log?.Append($"ime commit refused: reason={ack.Reason ?? "unknown"}");
        DeliveryDecision refusal = ack.Reason switch {
            "password" => Delivery.Decide(new DeliveryFacts(1, null, 1, null, Password: true)),
            "terminal" => Delivery.Decide(new DeliveryFacts(1, null, 1, null, TerminalOrRemoteReason: NoTypePlaces.Terminal)),
            "no_take" or "bad_nonce" or "no_focus" or "focus_changed" => Delivery.Decide(new DeliveryFacts(1, null, 2, null)),
            _ => Delivery.SendFailed(clipboardAvailable: true),
        };
        return await HandleRefusalAsync(historyEntry, savedHistory, capture, unpadded, refusal, keepClipboard, CancellationToken.None, spacingLog);
    }

    async Task<InsertionOutcome> DispatchPasteOnceAsync(
        Transcript historyEntry,
        bool savedHistory,
        KeyDownCapture? capture,
        string unpadded,
        string padded,
        long frontWindowKey,
        bool keepClipboard,
        string spacingLog,
        CancellationToken cancel,
        string? originalText = null)
    {
        string? beforePasteText = null;

        DeliveryDecision? VerifyRightBeforeKey()
        {
            var freshWin = SafeGetActiveWindow();
            var freshA11y = SafeProbeA11y(freshWin?.Pid);
            beforePasteText = capture?.TerminalPaste != true && freshA11y is { Available: true, CaretText: not null }
                ? freshA11y.CaretText.Text
                : null;
            var check = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
                Session: session,
                KeyDown: capture,
                Window: freshWin,
                Ime: SafeGetImeFocus(),
                ImeFocusGen: SafeGetImeFocusGen(),
                WindowActivationGen: SafeGetWindowActivationGen(),
                Accessibility: freshA11y,
                AtDispatch: true), Viewers);
            return check.ShouldSend ? null : check;
        }

        bool TextSeenInField()
        {
            if (beforePasteText == null) return false;
            var freshWin = SafeGetActiveWindow();
            var freshA11y = SafeProbeA11y(freshWin?.Pid);
            string? afterText = freshA11y is { Available: true, CaretText: not null }
                ? freshA11y.CaretText.Text
                : null;
            return PasteSeenSinceBefore(beforePasteText, afterText, unpadded);
        }

        var pasteResult = await pasteInserter!.PasteAsync(
            unpadded,
            padded,
            keepClipboard,
            cancel,
            verifyBeforeKey: VerifyRightBeforeKey,
            textSeenInField: TextSeenInField,
            terminal: capture?.TerminalPaste == true, originalText: originalText);

        if (pasteResult.Inserted) {
            if (capture?.TerminalPaste != true) spacing.OnPasted(padded, frontWindowKey);
            await UpdateHistoryStatusAsync(historyEntry, "Inserted");
            log?.Append("insert ok: route=guarded_paste");
            return new InsertionOutcome(true, InsertionRoute.GuardedClipboardPaste, savedHistory, CopyCard: null, SpacingLog: spacingLog);
        }

        if (capture?.TerminalPaste == true || pasteResult.Refusal == DeliveryRefusal.TerminalOrRemote) {
            // An ordinary field may have become a terminal during clipboard preparation.
            string? line = pasteResult.Status == NoTypePlaces.Remote ? originalText ?? unpadded : TerminalText.Payload(unpadded);
            if (line == null) {
                await UpdateHistoryStatusAsync(historyEntry, NoTypePlaces.Terminal);
                return new(false, InsertionRoute.CopyCardOnly, savedHistory, null);
            }
            return await TerminalCardAsync(historyEntry, savedHistory, capture, line,
                pasteResult.Refusal, pasteResult.Status, false);
        }
        string status = PasteStatus(pasteResult.Status, capture);
        DeliveryCard card = pasteResult.Card ?? DeliveryCard.CopyOnly;
        await UpdateHistoryStatusAsync(historyEntry, status);
        var offer = new CopyCardOffer(unpadded, status, card, Saved: savedHistory);
        if (capture?.IsCurrentTake?.Invoke() != false) onCopyCard?.Invoke(offer);
        return new InsertionOutcome(false, InsertionRoute.CopyCardOnly, savedHistory, offer, pasteResult.Refusal, SpacingLog: spacingLog);
    }

    async Task<InsertionOutcome> TerminalCardAsync(Transcript entry, bool saved, KeyDownCapture? capture,
        string line, DeliveryRefusal? refusal, string? status, bool uncertainClear)
    {
        string reason = status switch {
            Delivery.PasswordStatus or NoTypePlaces.Remote or Delivery.ClipboardStatus or
                GuardedPasteInserter.NoKeyboard or GuardedPasteInserter.KeyboardLost or GuardedPasteInserter.AmbiguousTerminalSend => status,
            NoTypePlaces.Elevated => PasteStatus(status, capture),
            _ when refusal == DeliveryRefusal.FocusChanged => "Focus changed. Your text is in History.",
            _ => NoTypePlaces.Terminal
        };
        await UpdateHistoryStatusAsync(entry, reason);
        string hint = uncertainClear || refusal is DeliveryRefusal.Password or DeliveryRefusal.Composing ||
            reason is NoTypePlaces.Remote or GuardedPasteInserter.NoKeyboard or GuardedPasteInserter.KeyboardLost or GuardedPasteInserter.AmbiguousTerminalSend ? "" :
            capture?.TerminalPaste == true ? "Check the prompt first. To paste, press Ctrl+Shift+V." :
            "Use the terminal’s Paste menu when it is safe.";
        var offer = new CopyCardOffer(line, reason, DeliveryCard.CopyOnly, hint, saved);
        if (capture?.IsCurrentTake?.Invoke() != false) onCopyCard?.Invoke(offer);
        return new(false, InsertionRoute.CopyCardOnly, saved, offer, refusal);
    }

    internal static string PasteStatus(string? status, KeyDownCapture? capture)
    {
        if (status is null or Delivery.KeysBlockedStatus)
            status = "pFlow could not paste. Press Ctrl+V.";
        else if (status == "Windows blocked keyboard input. Copy your words from the card.")
            status = "pFlow could not paste. Copy your words from the card.";
        else if (status == NoTypePlaces.Elevated)
            status = "pFlow could not paste into that app. Your words are in History.";
        return capture?.TerminalPaste == true ? status.Replace("Ctrl+V", "Ctrl+Shift+V") : status;
    }

    async Task<InsertionOutcome> HandleRefusalAsync(
        Transcript historyEntry,
        bool savedHistory,
        KeyDownCapture? capture,
        string unpadded,
        DeliveryDecision decision,
        bool keepClipboard,
        CancellationToken cancel,
        string? spacingLog = null)
    {
        DeliveryCard card = decision.Card ?? DeliveryCard.CopyOnly;
        string status = PasteStatus(decision.Status, capture);

        if (Delivery.ShouldKeepOnRefusal(decision, keepClipboard)) {
            bool copied = await PutSecretClipboardAsync(unpadded, cancel);
            if (!copied) {
                card = DeliveryCard.CopyOnly;
            }
        }

        await UpdateHistoryStatusAsync(historyEntry, status);
        log?.Append($"insert refused: {decision.Refusal?.ToString() ?? "UnconfirmedKey"}");
        var offer = new CopyCardOffer(unpadded, status, card, Saved: savedHistory);
        if (capture?.IsCurrentTake?.Invoke() != false) onCopyCard?.Invoke(offer);
        return new InsertionOutcome(false, InsertionRoute.CopyCardOnly, savedHistory, offer, decision.Refusal, SpacingLog: spacingLog);
    }

    async Task<bool> PutSecretClipboardAsync(string text, CancellationToken cancel)
    {
        if (copySecretToClipboard != null) {
            try { return await copySecretToClipboard(text, cancel); } catch { return false; }
        }
        if (pasteInserter != null) {
            return await pasteInserter.PutSecretCopyAsync(text, cancel);
        }
        return false;
    }

    internal static bool PasteSeenSinceBefore(string? beforeText, string? afterText, string pastedUnpadded)
    {
        if (beforeText == null || afterText == null || string.IsNullOrEmpty(pastedUnpadded)) return false;
        if (string.Equals(beforeText, afterText, StringComparison.Ordinal)) return false;
        string needle = pastedUnpadded.Length <= 16 ? pastedUnpadded : pastedUnpadded[^16..];
        return CountOccurrences(afterText, needle) > CountOccurrences(beforeText, needle);
    }

    static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle)) return 0;
        int count = 0;
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0) {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    static FieldState? ReadCaretForSpacing(InsertionRoute route, ImeFocusState? ime, TargetAccessibilitySnapshot? a11y)
    {
        if (route == InsertionRoute.Ime && ime != null &&
            (!string.IsNullOrEmpty(ime.LeftChar) || !string.IsNullOrEmpty(ime.RightChar))) {
            string around = ime.LeftChar + ime.RightChar;
            return new FieldState(0, 0, "ime", around, ime.LeftChar.Length, 0);
        }
        if (a11y is { Available: true, CaretText: not null }) {
            return a11y.CaretText;
        }
        return null;
    }

    async Task<bool> WaitForKeysUpAsync(Func<bool>? isTriggerKeyHeld, CancellationToken cancel)
    {
        if (isTriggerKeyHeld == null) return false;
        bool held;
        try { held = isTriggerKeyHeld(); } catch { return false; }
        if (!held) return false;

        long deadline = Environment.TickCount64 + keyWaitLimitMs;
        while (held && Environment.TickCount64 < deadline && !cancel.IsCancellationRequested) {
            try { await Task.Delay(25, cancel); } catch (OperationCanceledException) { break; }
            try { held = isTriggerKeyHeld(); } catch { return false; }
        }
        return held;
    }

    ActiveWindowInfo? SafeGetActiveWindow()
    {
        try { return activeWindow.GetActiveWindow(); } catch { return null; }
    }

    ImeFocusState? SafeGetImeFocus()
    {
        try { return imeBridge?.FocusState; } catch { return null; }
    }

    long SafeGetImeFocusGen()
    {
        try { return imeBridge?.FocusGeneration ?? 0; } catch { return 0; }
    }

    long SafeGetWindowActivationGen()
    {
        try { return a11yProbe.WindowActivationGeneration; } catch { return 0; }
    }

    TargetAccessibilitySnapshot? SafeProbeA11y(int? expectedPid)
    {
        try { return a11yProbe.ProbeFocused(expectedPid is > 0 ? expectedPid : null); } catch { return null; }
    }

    GnomeInputSourceStatus? SafeGetGnomeStatus()
    {
        try { return gnomeInputSource?.Current; } catch { return null; }
    }

    bool SafeIsComposing()
    {
        try { return isComposing?.Invoke() ?? false; } catch { return false; }
    }

    static Transcript CreateHistoryEntry(string text, double? durationSeconds, string? appName, string status) =>
        new(
            Guid.NewGuid(),
            text,
            DateTimeOffset.UtcNow,
            durationSeconds,
            InputDeviceName: null,
            SpokenWordCount: TextProcessing.WordCount(text),
            ApplicationName: string.IsNullOrWhiteSpace(appName) ? null : appName,
            ApplicationBundleID: null,
            InsertionStatus: status);

    internal Task<bool> OnHistoryThreadAsync(Func<bool> write) =>
        runHistoryWrite == null ? Task.FromResult(write()) : runHistoryWrite(write);

    internal bool SaveRecovered(string words, double duration, string? app, string status)
    {
        if (stateStore == null) return false;
        try { stateStore.Add(CreateHistoryEntry(words, duration, app, status)); return true; }
        catch { return false; }
    }

    internal Task<bool> KeepLiveAsync(string words, double duration, string? app, CancellationToken cancel) =>
        OnHistoryThreadAsync(() => {
            cancel.ThrowIfCancellationRequested();
            bool saved = SaveRecovered(words, duration, app, LiveTake.KeptStatus);
            if (saved) onCopyCard?.Invoke(new(words, LiveTake.KeptStatus));
            return saved;
        });

    async Task<bool> SaveToHistoryAsync(Transcript entry)
    {
        if (stateStore == null) return false;
        bool Write()
        {
            try {
                stateStore.Add(entry);
                return true;
            } catch {
                return false;
            }
        }
        if (runHistoryWrite == null) return Write();
        try { return await runHistoryWrite(Write); } catch { return false; }
    }

    async Task UpdateHistoryStatusAsync(Transcript entry, string status)
    {
        if (stateStore == null) return;
        bool Update()
        {
            try {
                int idx = stateStore.History.FindIndex(x => x.Id == entry.Id);
                if (idx >= 0) {
                    stateStore.History[idx] = entry with { InsertionStatus = status };
                    stateStore.Write("history.json", stateStore.History);
                }
                return true;
            } catch {
                return false;
            }
        }
        if (runHistoryWrite == null) { Update(); return; }
        try { await runHistoryWrite(Update); } catch { }
    }
}

public sealed class LiveActiveWindowProvider(LinuxSessionKind session) : IActiveWindowProvider
{
    public ActiveWindowInfo? GetActiveWindow() => LinuxDesktopSession.QueryActiveWindow(session);
}
