using PFlow.Core;

namespace PFlow.Linux.Insertion;

public sealed record ClipboardMimeItem(string MimeType, byte[] Data);

public sealed class ClipboardSnapshot(IReadOnlyList<ClipboardMimeItem> items)
{
    public IReadOnlyList<ClipboardMimeItem> Items { get; } = items;
}

public enum PasteDispatch { Failed, Sent, NoKeyboard, KeyboardLost }

public interface IClipboardPasteBackend : IDisposable
{
    uint CurrentSequence();
    Task<(ClipboardSnapshot Snapshot, uint Sequence)?> SnapshotAsync(CancellationToken cancel);
    Task<uint?> SetSecretTextAsync(string text, uint expectedSequence, CancellationToken cancel);
    Task<(bool? Restored, uint CurrentSequence)> RestoreAsync(ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken cancel);
    Task<PasteDispatch> SendPasteAsync(CancellationToken cancel, bool terminal = false);
}

public sealed record PasteInsertOutcome(
    bool Inserted,
    DeliveryRefusal? Refusal = null,
    DeliveryCard? Card = null,
    string? Status = null);

/// Holds the user's saved clipboard across a guarded paste using PFlow.Core.ClipboardHold.
/// A second take starting while a return waits adopts the waiting take's saved copy so pFlow
/// never snapshots its own words, and never overwrites a newer user copy.
public sealed class LinuxClipboardHold : ClipboardHold<ClipboardSnapshot>
{
    readonly IClipboardPasteBackend backend;

    LinuxClipboardHold(
        Returns returns,
        IClipboardPasteBackend backend,
        bool preserve,
        uint now)
        : base(returns, preserve, now)
    {
        this.backend = backend;
    }

    public bool IsPreserving => Preserve;
    public bool HasSavedCopy => Copy != null;

    public static async Task<LinuxClipboardHold?> CaptureAsync(
        Returns returns,
        IClipboardPasteBackend backend,
        bool preserve,
        CancellationToken cancel)
    {
        uint now = backend.CurrentSequence();
        var hold = new LinuxClipboardHold(returns, backend, preserve, now);
        if (!preserve || hold.Copy != null) return hold;

        var snap = await backend.SnapshotAsync(cancel);
        if (snap == null) {
            hold.Dispose();
            return null;
        }
        if (!hold.Adopt(snap.Value.Snapshot, snap.Value.Sequence, backend.CurrentSequence())) {
            hold.Dispose();
            return null;
        }
        return hold;
    }

    public async Task<bool> InstallSecretTextAsync(string text, CancellationToken cancel)
    {
        uint expected = Preserve ? SourceSequence : 0;
        uint? installedSeq = await backend.SetSecretTextAsync(text, expected, cancel);
        if (installedSeq == null) return false;
        Installed = true;
        InstalledSequence = installedSeq.Value;
        return true;
    }

    protected override bool? PutBack(ClipboardSnapshot copy, uint ours, out uint clipboard)
    {
        // With automatic copying on, there is no snapshot. A late password veto
        // must still remove our temporary words, but never a newer clipboard.
        if (!Preserve) copy = new ClipboardSnapshot([]);
        var result = backend.RestoreAsync(copy, ours, CancellationToken.None).GetAwaiter().GetResult();
        clipboard = result.CurrentSequence;
        return result.Restored;
    }

    protected override void Free(ClipboardSnapshot copy) { }
}

/// Step A guarded clipboard paste for Hyprland/wlroots and X11:
/// - Checks target again right before the shortcut.
/// - Sends one paste shortcut, never retried.
/// - Keeps x-kde-passwordManagerHint=secret on every clipboard write.
/// - Restores the saved clipboard only while pFlow's words are still on it, when the text is
///   seen in the field or after 2.0 s (3.0 s for multi-line takes). A second take adopts the
///   waiting take's saved copy.
public sealed class GuardedPasteInserter : IDisposable
{
    public const string PasswordManagerHintMime = "x-kde-passwordManagerHint";
    public const string PasswordManagerHintValue = "secret";
    public const int SingleLineRestoreMs = 2000;
    public const int MultiLineRestoreMs = 3000;

    sealed record PendingRestore(
        LinuxClipboardHold? Hold,
        uint InstalledSequence,
        long PastedAtMs,
        long DelayMs,
        Func<bool>? TextSeenInField,
        string? UnpaddedKeepText);

    readonly IClipboardPasteBackend backend;
    readonly ClipboardHold<ClipboardSnapshot>.Returns pendingReturns = new();
    readonly List<PendingRestore> pendingSteps = [];
    readonly object pendingSync = new();
    readonly SemaphoreSlim clipboardGate = new(1, 1);
    readonly bool autoTick;
    readonly Func<long> clock;
    readonly TroubleshootingLog? log;
    readonly Timer? tickTimer;
    bool disposed;

    public int PendingReturnCount { get { lock (pendingSync) return pendingReturns.Count; } }

    public GuardedPasteInserter(
        IClipboardPasteBackend backend,
        Func<long>? clock = null,
        TroubleshootingLog? log = null,
        bool autoTick = true)
    {
        this.backend = backend;
        this.clock = clock ?? (() => Environment.TickCount64);
        this.log = log;
        this.autoTick = autoTick;
        if (autoTick) {
            tickTimer = new Timer(_ => {
                try { TickPendingReturns(); } catch { }
            }, null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
        }
    }

    public static int RestoreDelayMs(string text) =>
        text.IndexOfAny(['\n', '\r']) >= 0 ? MultiLineRestoreMs : SingleLineRestoreMs;

    public async Task<bool> PutSecretCopyAsync(string text, CancellationToken cancel)
    {
        if (disposed || string.IsNullOrEmpty(text)) return false;
        try {
            uint? seq = await backend.SetSecretTextAsync(text, 0, cancel);
            return seq.HasValue;
        } catch {
            return false;
        }
    }

    internal const string KeyboardLost = UI.LinuxHistoryFormatting.CheckTheField;
    internal const string NoKeyboard = "No keyboard is connected, so pFlow couldn't paste.";
    internal const string AmbiguousTerminalSend = "Check whether your words are there before you paste.";

    public async Task<PasteInsertOutcome> PasteAsync(
        string unpaddedText,
        string paddedText,
        bool keepCopyOnClipboard,
        CancellationToken cancel,
        Func<DeliveryDecision?>? verifyBeforeKey = null,
        Func<bool>? textSeenInField = null,
        bool terminal = false,
        string? originalText = null)
    {
        if (string.IsNullOrEmpty(unpaddedText)) return new PasteInsertOutcome(true);

        await clipboardGate.WaitAsync(cancel);
        try {
            // Last cancellation gate: once pFlow touches the clipboard for this take,
            // finish the paste and Step A put-back cleanly like an uncancelled take.
            cancel.ThrowIfCancellationRequested();

            bool preserve = !keepCopyOnClipboard;

            // Capture (or adopt a waiting take's saved copy if pFlow's words are still on the clipboard).
            var hold = await CaptureHoldAsync(preserve, CancellationToken.None);
            if (hold == null) {
                log?.Append("guarded paste refused: clipboard unavailable");
                return new PasteInsertOutcome(false, DeliveryRefusal.ClipboardUnavailable, DeliveryCard.CopyOnly, Delivery.ClipboardStatus);
            }

            using (hold) {
                if (!await hold.InstallSecretTextAsync(paddedText, CancellationToken.None)) {
                    log?.Append("guarded paste refused: clipboard changed before install");
                    return new PasteInsertOutcome(false, DeliveryRefusal.ClipboardUnavailable, DeliveryCard.CopyOnly, Delivery.ClipboardStatus);
                }

                // Re-check target window right before the shortcut.
                if (verifyBeforeKey != null) {
                    DeliveryDecision? recheck = null;
                    try { recheck = verifyBeforeKey(); } catch {
                        if (terminal) recheck = Delivery.SendFailed(clipboardAvailable: false);
                    }
                    if (recheck is { ShouldSend: false }) {
                        log?.Append($"guarded paste refused before key: {recheck.Refusal}");
                        DeliveryCard card = recheck.Card ?? DeliveryCard.CopyOnly;
                        // Focus can change after installing the text. Replace only our own copy.
                        string? copy = recheck.Status switch {
                            NoTypePlaces.Terminal => TerminalText.Payload(unpaddedText),
                            NoTypePlaces.Remote => originalText ?? unpaddedText,
                            _ => unpaddedText
                        };
                        if (copy != null && (!terminal || keepCopyOnClipboard) &&
                            Delivery.ShouldKeepOnRefusal(recheck, keepCopyOnClipboard)) {
                            if (paddedText != copy) {
                                uint? kept = await backend.SetSecretTextAsync(copy, hold.InstalledSequence, CancellationToken.None);
                                if (kept.HasValue) {
                                    hold.Keep();
                                } else {
                                    hold.Restore();
                                    card = DeliveryCard.CopyOnly;
                                }
                            } else {
                                hold.Keep();
                            }
                        } else {
                            hold.Restore();
                        }
                        return new PasteInsertOutcome(false, recheck.Refusal, card, recheck.Status);
                    }
                }

                PasteDispatch dispatch;
                try {
                    dispatch = await backend.SendPasteAsync(CancellationToken.None, terminal);
                } catch {
                    dispatch = PasteDispatch.Failed;
                }

                if (dispatch == PasteDispatch.NoKeyboard) {
                    log?.Append($"guarded paste refused: no keyboard route={(terminal ? "terminal" : "ordinary")}");
                    if (!keepCopyOnClipboard) hold.Restore();
                    else {
                        hold.Keep();
                        if (paddedText != unpaddedText)
                            await backend.SetSecretTextAsync(unpaddedText, hold.InstalledSequence, CancellationToken.None);
                    }
                    return new(false, DeliveryRefusal.KeysBlocked, DeliveryCard.CopyOnly, NoKeyboard);
                }

                if (dispatch == PasteDispatch.Failed) {
                    log?.Append("guarded paste failed: shortcut dispatch failed");
                    if (terminal) {
                        if (keepCopyOnClipboard) hold.Keep();
                        else hold.Restore();
                        return new PasteInsertOutcome(false, DeliveryRefusal.KeysBlocked, DeliveryCard.CopyOnly,
                            AmbiguousTerminalSend);
                    }
                    bool keptUnpadded = false;
                    if (paddedText != unpaddedText) {
                        uint? seq = await backend.SetSecretTextAsync(unpaddedText, hold.InstalledSequence, CancellationToken.None);
                        keptUnpadded = seq.HasValue;
                    } else {
                        keptUnpadded = true;
                    }
                    if (keptUnpadded) {
                        hold.Keep();
                        var failed = Delivery.SendFailed(clipboardAvailable: true);
                        return new PasteInsertOutcome(false, failed.Refusal, failed.Card, failed.Status);
                    }
                    hold.Restore();
                    var failedNoClip = Delivery.SendFailed(clipboardAvailable: false);
                    return new PasteInsertOutcome(false, failedNoClip.Refusal, failedNoClip.Card, failedNoClip.Status);
                }

                long pastedAt = clock();
                int delayMs = RestoreDelayMs(originalText ?? paddedText);

                // Even if the keyboard vanished, an already sent chord can still read the clipboard.
                if (keepCopyOnClipboard) hold.Keep();
                if (!keepCopyOnClipboard || paddedText != unpaddedText) {
                    lock (pendingSync) {
                        pendingSteps.Add(new PendingRestore(keepCopyOnClipboard ? null : hold,
                            hold.InstalledSequence, pastedAt, delayMs, textSeenInField,
                            keepCopyOnClipboard ? unpaddedText : null));
                    }
                }
                if (dispatch == PasteDispatch.KeyboardLost) {
                    log?.Append($"guarded paste uncertain: keyboard lost route={(terminal ? "terminal" : "ordinary")}");
                    return new(false, DeliveryRefusal.KeysBlocked, DeliveryCard.CopyOnly, KeyboardLost);
                }
                string plan = keepCopyOnClipboard ? "KeepWords" : "StepADefer";
                log?.Append($"guarded paste ok: plan={plan} delayMs={delayMs}");
                return new PasteInsertOutcome(true);
            }
        } finally {
            clipboardGate.Release();
        }
    }

    async Task<LinuxClipboardHold?> CaptureHoldAsync(bool preserve, CancellationToken cancel)
    {
        // Note: ClipboardHold constructor accesses pendingReturns.Waiting synchronously before SnapshotAsync.
        // We synchronize access to pendingReturns by draining moot entries first.
        uint nowSeq = backend.CurrentSequence();
        lock (pendingSync) {
            pendingReturns.Any(nowSeq);
        }
        return await LinuxClipboardHold.CaptureAsync(pendingReturns, backend, preserve, cancel);
    }

    public void TickPendingReturns()
    {
        if (disposed) return;

        bool acquired = false;
        try {
            acquired = clipboardGate.Wait(autoTick ? 0 : Timeout.Infinite);
        } catch (ObjectDisposedException) {
            return;
        }
        if (!acquired) return;

        try {
            if (disposed) return;

            PendingRestore[] snapshot;
            lock (pendingSync) {
                if (pendingSteps.Count == 0 && pendingReturns.Count == 0) return;
                snapshot = [.. pendingSteps];
            }

            uint currentSeq;
            try {
                currentSeq = backend.CurrentSequence();
            } catch {
                return;
            }

            long now = clock();
            foreach (var step in snapshot) {
                if (step.Hold != null) {
                    // If another take already adopted this hold's saved copy, retire the step.
                    if (!step.Hold.HasSavedCopy) {
                        RemoveStep(step);
                        continue;
                    }

                    // If the clipboard moved on (newer user copy), never overwrite it.
                    if (currentSeq != step.InstalledSequence) {
                        lock (pendingSync) pendingReturns.Any(currentSeq);
                        RemoveStep(step);
                        continue;
                    }

                    bool due = (now - step.PastedAtMs >= step.DelayMs) || IsTextSeenSafe(step.TextSeenInField);
                    if (!due) continue;

                    if (step.Hold.Restore()) {
                        lock (pendingSync) pendingReturns.Any(backend.CurrentSequence());
                        RemoveStep(step);
                    }
                } else if (step.UnpaddedKeepText != null) {
                    if (currentSeq != step.InstalledSequence) {
                        RemoveStep(step);
                        continue;
                    }
                    bool due = (now - step.PastedAtMs >= step.DelayMs) || IsTextSeenSafe(step.TextSeenInField);
                    if (!due) continue;
                    try {
                        _ = backend.SetSecretTextAsync(step.UnpaddedKeepText, step.InstalledSequence, CancellationToken.None).GetAwaiter().GetResult();
                    } catch { }
                    RemoveStep(step);
                }
            }
        } finally {
            try { clipboardGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    void RemoveStep(PendingRestore step)
    {
        lock (pendingSync) pendingSteps.Remove(step);
    }

    static bool IsTextSeenSafe(Func<bool>? probe)
    {
        if (probe == null) return false;
        try { return probe(); } catch { return false; }
    }

    public bool HasPendingReturns()
    {
        uint seq = backend.CurrentSequence();
        lock (pendingSync) {
            return pendingReturns.Any(seq);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { tickTimer?.Dispose(); } catch { }
        try {
            long now = clock();
            PendingRestore[] due;
            lock (pendingSync) due = pendingSteps.Where(item =>
                item.Hold is { HasSavedCopy: true } && now - item.PastedAtMs >= item.DelayMs).ToArray();
            // Quit runs on GTK. Wayland pipe reads must not post back to the blocked main loop.
            if (due.Length > 0) Task.Run(() => {
                uint seq = backend.CurrentSequence();
                foreach (var item in due) {
                    if (seq == item.InstalledSequence) item.Hold!.Restore();
                }
            }).GetAwaiter().GetResult();
        } catch { }
        try { clipboardGate.Dispose(); } catch { }
        backend.Dispose();
    }
}
