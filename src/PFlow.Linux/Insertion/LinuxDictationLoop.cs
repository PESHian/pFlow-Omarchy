using System.Diagnostics;
using PFlow.Core;
using PFlow.Linux.Audio;
using PFlow.Linux.Input;
using PFlow.Linux.Speech;

namespace PFlow.Linux.Insertion;

public interface IAudioCaptureSource
{
    bool Complete => true;
    Task<float[]> CaptureAsync(
        string? sourceDevice,
        Action<float>? onRms,
        Action<float[]>? onChunk,
        CancellationToken cancel);
}

public sealed class PulseAudioCaptureSource(TroubleshootingLog? log = null) : IAudioCaptureSource
{
    public bool Complete => recorder.Complete;
    readonly PulseAudioRecorder recorder = new(log != null ? line => log.Append(line) : null);

    public Task<float[]> CaptureAsync(
        string? sourceDevice,
        Action<float>? onRms,
        Action<float[]>? onChunk,
        CancellationToken cancel) =>
        recorder.CaptureAsync(sourceDevice, onRms, onChunk, cancel);
}

/// Connects LinuxKeyTrigger (hold / 300ms double-tap / chord abort) to audio capture,
/// optional live preview recognition, start/stop cue sounds, speech transcription, and single-transport insertion.
/// Never writes to the focused app while talking.
public sealed class LinuxDictationLoop : IDisposable
{
    internal LinuxReports? Reports { get; init; }

    readonly LinuxKeyTrigger trigger;
    readonly IAudioCaptureSource audio;
    readonly Func<float[], Preferences, CancellationToken, Task<DictationResult>> transcribe;
    readonly LinuxInsertionCoordinator inserter;
    readonly LinuxSpeechManager? speech;
    ParakeetPieces? activePieces;
    FinalAttempts attempts = new();
    Preferences? snapshot;
    internal FailedRecordings? Failures { get; }

    readonly Preferences preferences;
    readonly Func<string?> sourceDeviceProvider;
    readonly Func<LiveWindowRequest, string, TimeSpan, CancellationToken, Task<LiveWorkerProtocol.Response>>? liveRecognizerFunc;
    readonly ICueSoundPlayer? cuePlayer;
    readonly TemplateNoticeGate templateNoticeGate = new();
    readonly TroubleshootingLog? log;
    readonly object sync = new();

    CancellationTokenSource? captureCts;
    CancellationTokenSource? activeTakeCts;
    CancellationTokenSource? stopDelayCts;
    Task<float[]>? captureTask;
    Task<(bool Allowed, KeyDownCapture? Capture)>? beginTakeTask;
    LinuxLiveRecognizer? liveRecognizer;
    Stopwatch? takeWatch;
    long takePressedAtMs;
    HeldEditorKeys heldKeys = new();
    void EditorPressed(string key) => heldKeys.Press(key);
    uint nextTakeId;
    uint activeTakeId;
    bool processing;
    bool enabled = true;
    bool disposed;
    internal Func<IDisposable?>? HoldIdle { get; init; }
    IDisposable? idle;

    // Called under sync, before a new take can replace this one.
    void ReleaseIdle()
    {
        idle?.Dispose();
        idle = null;
    }

    async Task WatchCaptureAsync(Task<float[]> capture)
    {
        try { await capture.ConfigureAwait(false); } catch { /* FinishTakeAsync handles failed capture. */ }
        // Normal release detaches captureTask before stopping the microphone.
        // If the microphone stopped on its own, don't wait for another key.
        lock (sync) {
            if (ReferenceEquals(captureTask, capture)) ReleaseIdle();
        }
    }

    void EndSession(CancellationTokenSource session)
    {
        if (!ReferenceEquals(activeTakeCts, session)) return;
        ReleaseIdle();
        activeTakeCts = null;
    }

    public bool Enabled { get { lock (sync) return enabled; } set { lock (sync) enabled = value; } }
    internal bool WhileIdle(Func<bool> action)
    {
        lock (sync) return !IsBusy && (Failures?.WhileIdle(action) ?? action());
    }

    public bool IsBusy
    {
        get {
            lock (sync) {
                return processing || (captureTask != null && !captureTask.IsCompleted);
            }
        }
    }

    public event Action<Phase>? PhaseChanged;
    public event Action<double>? AudioLevelChanged;
    public event Action<string>? LiveTextUpdated;
    public event Action<string>? TemplateNoticeRaised;
    public event Action<DictationResult>? SpeechCompleted;
    public event Action<InsertionOutcome>? TakeFinished;

    public LinuxDictationLoop(
        LinuxKeyTrigger trigger,
        IAudioCaptureSource audio,
        Func<float[], Preferences, CancellationToken, Task<DictationResult>> transcribe,
        LinuxInsertionCoordinator inserter,
        Preferences preferences,
        string? sourceDevice = null,
        TroubleshootingLog? log = null,
        Func<string?>? sourceDeviceProvider = null,
        Func<LiveWindowRequest, string, TimeSpan, CancellationToken, Task<LiveWorkerProtocol.Response>>? liveRecognizerFunc = null,
        ICueSoundPlayer? cuePlayer = null, LinuxSpeechManager? speech = null)
    {
        this.speech = speech;
        if (speech != null) Failures = new(speech, inserter, () => Reports);
        this.trigger = trigger;
        this.audio = audio;
        this.transcribe = transcribe;
        this.inserter = inserter;
        this.preferences = preferences;
        this.sourceDeviceProvider = sourceDeviceProvider ?? (() => sourceDevice);
        this.liveRecognizerFunc = liveRecognizerFunc;
        this.cuePlayer = cuePlayer;
        this.log = log;
        this.trigger.HeldEditor += EditorPressed;
        this.trigger.ActionTriggered += OnTriggerAction;
    }

    public Task? LastWorkTask { get; private set; }

    public void ToggleManualRecording()
    {
        bool recordingNow;
        lock (sync) {
            if (!enabled || processing) return;
            recordingNow = captureTask != null && !captureTask.IsCompleted;
        }
        long now = Environment.TickCount64;
        LastWorkTask = recordingNow
            ? DelayedFinishAsync(now, now)
            : StartRecordingAsync(continuous: true, now);
    }

    public void CancelTake()
    {
        trigger.Reset();
        LastWorkTask = CancelRecordingAsync();
    }

    void OnTriggerAction(TriggerAction action)
    {
        if (!Enabled && action is TriggerAction.Start or TriggerAction.Continuous) {
            trigger.Reset();
            return;
        }
        long actionAtMs = trigger.ActionTimeMs;
        long actionSeenMs = trigger.ActionSeenMs;
        switch (action) {
            case TriggerAction.Start:
                LastWorkTask = StartRecordingAsync(continuous: false, actionAtMs);
                break;
            case TriggerAction.Continuous:
                LastWorkTask = StartRecordingAsync(continuous: true, actionAtMs);
                break;
            case TriggerAction.Stop:
                LastWorkTask = DelayedFinishAsync(actionAtMs, actionSeenMs);
                break;
            case TriggerAction.Cancel:
                LastWorkTask = CancelRecordingAsync();
                break;
        }
    }

    // Templates and spelling entries are mutable. Keep only the settings needed to
    // reproduce this recording, independently of later edits in Settings.
    static Preferences Snapshot(Preferences p)
    {
        var settings = new Preferences {
            SpeechListener = p.SpeechListener, Language = p.Language, Cleanup = p.Cleanup,
            Paragraphs = p.Paragraphs, DictionaryTerms = p.DictionaryTerms,
            DictionaryReplacements = p.DictionaryReplacements, Templates = p.Templates,
            ActiveTemplateId = p.ActiveTemplateId, UseLocalAI = p.UseLocalAI
        };
        return System.Text.Json.JsonSerializer.Deserialize<Preferences>(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(settings))!;
    }

    async Task StartRecordingAsync(bool continuous, long pressedAtMs)
    {
        CancellationTokenSource? canceledStopDelay = null;
        CancellationTokenSource cts;
        Task<(bool Allowed, KeyDownCapture? Capture)> beginTask;
        LinuxLiveRecognizer? live = null;
        string? micSource;
        uint takeId;
        bool alreadyRecording = false;
        bool ignoredBecauseBusy = false;

        lock (sync) {
            if (disposed || !enabled) return;
            // Any press during StopWaitMs cancels the pending stop so the same take keeps recording.
            if (stopDelayCts != null) {
                canceledStopDelay = stopDelayCts;
                stopDelayCts = null;
            }
            if (captureTask != null && !captureTask.IsCompleted) {
                alreadyRecording = true;
                takeId = activeTakeId;
                cts = null!;
                beginTask = null!;
            } else if (processing) {
                ignoredBecauseBusy = true;
                takeId = 0;
                cts = null!;
                beginTask = null!;
            } else {
                heldKeys = new();
                if (!continuous) trigger.Protect(heldKeys);
                takeId = ++nextTakeId;
                activeTakeId = takeId;
                cts = new CancellationTokenSource();
                captureCts = cts;
                var sessionCts = new CancellationTokenSource();
                activeTakeCts = sessionCts;
                takePressedAtMs = pressedAtMs;
                takeWatch = Stopwatch.StartNew();
                micSource = sourceDeviceProvider();

                bool liveEnabled = liveRecognizerFunc != null && LiveTextModes.ShowsPreview(preferences.LiveTextMode);
                uint triggerKeyCode = LinuxActivationKeys.Resolve(preferences.ActivationKey).EvdevCode;
                var beginToken = sessionCts.Token;
                uint liveTakeId = takeId;
                var liveDispatchGate = new SemaphoreSlim(1);

                beginTask = Task.Run(async () => {
                    try {
                        return await inserter.BeginTakeWithCaptureAsync(
                            beginToken,
                            liveEnabled: liveEnabled,
                            triggerEvdevKey: triggerKeyCode,
                            onPreviewText: text => EmitPreviewText(liveTakeId, text),
                            isCurrentTake: () => IsCurrentTake(liveTakeId));
                    } catch {
                        return (!beginToken.IsCancellationRequested, (KeyDownCapture?)null);
                    }
                });
                beginTakeTask = beginTask;

                if (speech != null || liveEnabled) snapshot = Snapshot(preferences);
                if (liveEnabled) {
                    var takeBegin = beginTask;
                    live = new LinuxLiveRecognizer(
                        takeId,
                        liveRecognizerFunc!,
                        snapshot!.Language,
                        preferences: snapshot,
                        onUpdate: update => _ = DispatchLiveUpdateAsync(liveTakeId, update, takeBegin, liveDispatchGate, beginToken));
                    liveRecognizer = live;
                }

                // Open the mic immediately at key-down so early speech is never lost and any
                // release/cancel arriving during the target probe stops capture cleanly.
                Failures?.BeginTake();
                attempts = new();
                var pieces = activePieces = speech?.BeginPieces(preferences, beginToken, attempts);
                captureTask = audio.CaptureAsync(
                    micSource,
                    onRms: rms => AudioLevelChanged?.Invoke(AudioLevels.FromRms(rms)),
                    onChunk: chunk => {
                        live?.AppendFloatSamples(chunk);
                        if (pieces != null) {
                            Span<short> pcm = chunk.Length <= 1024 ? stackalloc short[chunk.Length] : new short[chunk.Length];
                            for (int i = 0; i < chunk.Length; i++)
                                pcm[i] = (short)Math.Clamp(Math.Round(chunk[i] * 32768), short.MinValue, short.MaxValue);
                            pieces.Append(pcm);
                        }
                    },
                    cts.Token);
                ReleaseIdle();
                idle = HoldIdle?.Invoke();
                if (idle != null) _ = WatchCaptureAsync(captureTask);
            }
        }
        if (canceledStopDelay != null) {
            try { canceledStopDelay.Cancel(); } catch { }
        }
        if (alreadyRecording) {
            RaisePhase(takeId, continuous ? Phase.Continuous : Phase.Recording);
            return;
        }
        if (ignoredBecauseBusy) {
            trigger.Reset();
            return;
        }

        if (SoundPreference.ShouldPlay(preferences)) {
            cuePlayer?.Play(start: true);
        }
        RaisePhase(takeId, continuous ? Phase.Continuous : Phase.Recording);
        live?.Start();
        log?.Append($"take started: continuous={(continuous ? 1 : 0)} live={(live != null ? 1 : 0)}");

        var (allowedToStart, _) = await beginTask;
        if (allowedToStart) return;

        // Key-down refused (password field or pFlow's own window): if this take is still
        // recording (including during StopWaitMs), stop and discard capture cleanly.
        Task<float[]>? refusedCapture = null;
        LinuxLiveRecognizer? refusedLive = null;
        CancellationTokenSource? refusedCts = null;
        CancellationTokenSource? refusedSessionCts = null;
        CancellationTokenSource? refusedStopDelay = null;
        lock (sync) {
            if (activeTakeId == takeId && captureCts == cts) {
                refusedCts = captureCts;
                refusedSessionCts = activeTakeCts;
                refusedCapture = captureTask;
                refusedLive = liveRecognizer;
                refusedStopDelay = stopDelayCts;
                captureCts = null;
                ReleaseIdle();
                activeTakeCts = null;
                captureTask = null;
                beginTakeTask = null;
                liveRecognizer = null;
                activePieces = null;
                stopDelayCts = null;
                takeWatch = null;
            }
        }
        if (refusedStopDelay != null) {
            try { refusedStopDelay.Cancel(); } catch { }
        }
        if (refusedCts != null) {
            try { refusedCts.Cancel(); } catch { }
            if (refusedCapture != null) {
                try { await refusedCapture; } catch { }
            }
            refusedCts.Dispose();
            refusedSessionCts?.Dispose();
            if (refusedLive != null) {
                try { await refusedLive.StopAsync(TimeSpan.FromMilliseconds(500)); } catch { }
                refusedLive.Dispose();
            }
            if (IsCurrentTake(takeId)) trigger.Reset();
            RaisePhase(takeId, Phase.Idle);
        }
    }

    bool IsCurrentTake(uint takeId)
    {
        lock (sync) return activeTakeId == takeId;
    }

    void RaisePhase(uint takeId, Phase phase)
    {
        if (!IsCurrentTake(takeId)) return;
        PhaseChanged?.Invoke(phase);
        if (phase is Phase.Canceled or Phase.Idle or Phase.Failed or Phase.Saved or Phase.Inserted)
            Failures?.EndTake();
    }

    void EmitPreviewText(uint takeId, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (IsCurrentTake(takeId)) LiveTextUpdated?.Invoke(text);
    }

    async Task DispatchLiveUpdateAsync(
        uint takeId,
        TranscriptUpdate update,
        Task<(bool Allowed, KeyDownCapture? Capture)> beginTask,
        SemaphoreSlim gate,
        CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(update.Text) || cancel.IsCancellationRequested) return;
        bool entered = false;
        try {
            await gate.WaitAsync(cancel);
            entered = true;
            if (!IsCurrentTake(takeId) || cancel.IsCancellationRequested) return;
            var (allowed, capture) = await beginTask;
            if (!allowed || !IsCurrentTake(takeId) || cancel.IsCancellationRequested) return;
            if (capture?.LiveSession != null) {
                await capture.LiveSession.OnLiveUpdateAsync(update.Text, cancel);
            } else {
                EmitPreviewText(takeId, update.Text);
            }
        } catch {
        } finally {
            if (entered) {
                try { gate.Release(); } catch { }
            }
        }
    }

    async Task CancelRecordingAsync()
    {
        CancellationTokenSource? cts;
        CancellationTokenSource? sessionCts;
        CancellationTokenSource? pendingStopDelay;
        Task<float[]>? running;
        Task<(bool Allowed, KeyDownCapture? Capture)>? pendingBegin;
        LinuxLiveRecognizer? live;
        uint takeId;
        bool wasRecording;
        lock (sync) {
            takeId = activeTakeId;
            cts = captureCts;
            sessionCts = activeTakeCts;
            pendingStopDelay = stopDelayCts;
            running = captureTask;
            pendingBegin = beginTakeTask;
            live = liveRecognizer;
            wasRecording = cts != null || pendingStopDelay != null;
            if (!wasRecording && sessionCts == null) return;
            ReleaseIdle();
            if (wasRecording) {
                captureCts = null;
                activeTakeCts = null;
                stopDelayCts = null;
                captureTask = null;
                beginTakeTask = null;
                liveRecognizer = null;
                activePieces = null;
                takeWatch = null;
            }
        }

        if (sessionCts != null) {
            try { sessionCts.Cancel(); } catch { }
        }
        if (!wasRecording) {
            // Take is already in FinishTakeAsync (recognizing/delivering): canceling sessionCts aborts it cleanly.
            return;
        }
        if (pendingStopDelay != null) {
            try { pendingStopDelay.Cancel(); } catch { }
        }
        if (cts != null) {
            try { cts.Cancel(); } catch { }
            if (running != null) {
                try { await running; } catch { }
            }
            cts.Dispose();
        }
        if (live != null) {
            try { await live.StopAsync(TimeSpan.FromMilliseconds(500)); } catch { }
            live.Dispose();
        }
        KeyDownCapture? capture = null;
        if (pendingBegin != null) {
            try { (_, capture) = await pendingBegin; } catch { }
        }
        sessionCts?.Dispose();
        await inserter.CancelTakeAsync(CancellationToken.None, capture);
        RaisePhase(takeId, Phase.Canceled);
        log?.Append("take canceled");
    }

    async Task DelayedFinishAsync(long releaseAtMs, long releaseSeenMs)
    {
        CancellationTokenSource delay;
        CancellationTokenSource? previousDelay;
        uint takeId;
        lock (sync) {
            if (processing || captureCts == null || captureTask == null) return;
            previousDelay = stopDelayCts;
            delay = new CancellationTokenSource();
            stopDelayCts = delay;
            takeId = activeTakeId;
        }
        if (previousDelay != null) {
            try { previousDelay.Cancel(); } catch { }
        }

        // Match Windows DelayedFinish: keep the mic and live recognizer open through StopWaitMs,
        // counted from the release timestamp. Any press during the wait takes the stop back; a cancel ends the take.
        try {
            int waitMs = TakeStart.FinishWaitMs(releaseSeenMs, Environment.TickCount64);
            if (waitMs > 0) {
                await Task.Delay(waitMs, delay.Token);
            }
        } catch (OperationCanceledException) {
            delay.Dispose();
            return;
        }

        CancellationTokenSource? cts;
        CancellationTokenSource? sessionCts;
        Task<float[]>? running;
        Task<(bool Allowed, KeyDownCapture? Capture)>? pendingBegin;
        LinuxLiveRecognizer? live;
        long pressedAtMs;
        ParakeetPieces? pieces;
        double durationSeconds;
        lock (sync) {
            if (delay.IsCancellationRequested || !ReferenceEquals(stopDelayCts, delay) ||
                processing || captureCts == null || captureTask == null || activeTakeId != takeId) {
                delay.Dispose();
                return;
            }
            stopDelayCts = null;
            cts = captureCts;
            sessionCts = activeTakeCts ?? new CancellationTokenSource();
            activeTakeCts = sessionCts;
            running = captureTask;
            pendingBegin = beginTakeTask;
            live = liveRecognizer;
            pieces = activePieces;
            pressedAtMs = takePressedAtMs;
            durationSeconds = takeWatch?.Elapsed.TotalSeconds ?? 0;
            captureCts = null;
            captureTask = null;
            beginTakeTask = null;
            liveRecognizer = null;
            activePieces = null;
            takeWatch = null;
            processing = true;
        }
        delay.Dispose();

        await FinishTakeAsync(cts, sessionCts, running, pendingBegin, live, pieces, pressedAtMs, releaseAtMs, durationSeconds, takeId);
    }

    async Task FinishTakeAsync(
        CancellationTokenSource cts,
        CancellationTokenSource sessionCts,
        Task<float[]> running,
        Task<(bool Allowed, KeyDownCapture? Capture)>? pendingBegin,
        LinuxLiveRecognizer? live,
        ParakeetPieces? pieces,
        long pressedAtMs,
        long stoppedAtMs,
        double durationSeconds,
        uint takeId)
    {
        bool ownsProcessing = true;
        KeyDownCapture? capture = null;
        try {
            // Stop audio capture immediately when the stop wait expires, before waiting on live stop.
            float[] samples;
            try {
                cts.Cancel();
                samples = await running;
            } catch {
                samples = [];
            } finally {
                cts.Dispose();
            }

            string? draft = null;
            if (live != null) {
                try { draft = await live.StopAsync(TimeSpan.FromSeconds(2)); } catch { }
                live.Dispose();
            }

            bool allowedToStart;
            (allowedToStart, capture) = pendingBegin != null
                ? await pendingBegin
                : (true, (KeyDownCapture?)null);
            sessionCts.Token.ThrowIfCancellationRequested();
            if (!allowedToStart) {
                await inserter.CancelTakeAsync(CancellationToken.None, capture);
                if (IsCurrentTake(takeId)) trigger.Reset();
                RaisePhase(takeId, Phase.Idle);
                return;
            }

            double recordedSeconds = samples.Length / (double)RecordingFormat.SampleRate;
            if (samples.Length == 0 || TakeStart.TooShort(pressedAtMs, stoppedAtMs, recordedSeconds)) {
                await inserter.CancelTakeAsync(CancellationToken.None, capture);
                RaisePhase(takeId, Phase.Canceled);
                return;
            }

            if (SoundPreference.ShouldPlay(preferences) && IsCurrentTake(takeId)) {
                cuePlayer?.Play(start: false);
            }

            RaisePhase(takeId, Phase.Processing);
            async Task<bool> KeepDraftAsync(bool clear)
            {
                if (!audio.Complete || Failures == null || LiveTake.Recoverable(draft) is not { } kept)
                    return false;
                if (clear) {
                    await inserter.CancelTakeAsync(CancellationToken.None, capture);
                    sessionCts.Token.ThrowIfCancellationRequested();
                }
                if (!await inserter.KeepLiveAsync(kept, durationSeconds, capture?.AppName, sessionCts.Token))
                    Failures.KeepUnsaved(kept);
                RaisePhase(takeId, Phase.Saved);
                return true;
            }

            DictationResult speech;
            try {
                speech = this.speech == null ? await transcribe(samples, preferences, sessionCts.Token)
                    : await this.speech.FinishAsync(samples, snapshot!, sessionCts.Token, pieces, attempts);
            } catch (OperationCanceledException) when (sessionCts.IsCancellationRequested || this.speech == null) {
                throw;
            } catch (Exception ex) {
                log?.Append($"speech error: {ex.GetType().Name}");
                await inserter.CancelTakeAsync(CancellationToken.None, capture);
                sessionCts.Token.ThrowIfCancellationRequested();
                if (audio.Complete && Failures != null) {
                    lock (sync) {
                        if (disposed || activeTakeId != takeId) return;
                        ReleaseIdle();
                    }
                    if (await KeepDraftAsync(clear: false)) return;
                    lock (sync) {
                        sessionCts.Token.ThrowIfCancellationRequested();
                        if (attempts.AllFailed && !disposed && activeTakeId == takeId)
                            Failures.Add(samples, snapshot!, capture?.AppName);
                    }
                }
                RaisePhase(takeId, Phase.Failed);
                return;
            }

            sessionCts.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(speech.Text) && await KeepDraftAsync(clear: true)) return;
            SpeechCompleted?.Invoke(speech);
            var (finalText, templateOutcome) = await LinuxReports.ApplyAsync(speech.Text, snapshot ?? preferences, Reports, sessionCts.Token);

            RaisePhase(takeId, Phase.Inserting);
            var outcome = await inserter.FinishTakeAsync(
                finalText,
                preferences,
                sessionCts.Token,
                durationSeconds,
                isTriggerKeyHeld: () => trigger.IsTriggerKeyHeld,
                capture: capture,
                editorKeyUnconfirmed: !heldKeys.Safe(capture?.LiveSession?.PlainKey));

            string? templateNotice = templateNoticeGate.TakeNotice(templateOutcome, delivered: outcome.Inserted);
            if (templateNotice != null) {
                log?.Append("template did not run: plain dictation used");
                TemplateNoticeRaised?.Invoke(templateNotice);
                outcome = outcome with { TemplateNotice = templateNotice };
            }

            lock (sync) {
                EndSession(sessionCts);
                processing = false;
            }
            ownsProcessing = false;
            RaisePhase(takeId, outcome.Inserted ? Phase.Inserted : Phase.Saved);
            TakeFinished?.Invoke(outcome);
        } catch (OperationCanceledException) {
            await inserter.CancelTakeAsync(CancellationToken.None, capture);
            RaisePhase(takeId, Phase.Canceled);
            log?.Append("take canceled");
        } finally {
            lock (sync) {
                EndSession(sessionCts);
                if (ownsProcessing) processing = false;
            }
            sessionCts.Dispose();
        }
    }

    public void Dispose()
    {
        lock (sync) {
            if (disposed) return;
            disposed = true;
            ReleaseIdle();
        }
        Failures?.Dispose();
        trigger.HeldEditor -= EditorPressed;
        trigger.ActionTriggered -= OnTriggerAction;
        try { activeTakeCts?.Cancel(); } catch { }
        try { stopDelayCts?.Cancel(); } catch { }
        try { liveRecognizer?.Dispose(); } catch { }
        try { captureCts?.Cancel(); } catch { }
        captureCts?.Dispose();
    }
}
