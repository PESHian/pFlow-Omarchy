using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using PFlow.Core;
using PFlow.Linux.Audio;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;
using PFlow.Linux.UI;

namespace PFlow.Linux.Tests;

[SupportedOSPlatform("linux")]
static partial class ConsistencyTests
{
    public static async Task RunAllAsync(Action<string, bool, string?> check)
    {
        await TestPasteFocusLoss(check);
        await TestSharedSpeechAsync(check);
        TestLinuxCardStatus(check);
        await TestRecoveryAsync(check);
        await TestListenersAsync(check);
        await TestWhisperEmptyPiecesAsync(check);
        await TestIdleLifetimeAsync(check);
        await TestZeroWritesWhileTalkingAndSlowWindowSurvivalAsync(check);
        await TestSingleDispatchAndNoFallbackAsync(check);
        await TestFocusChangeAtoBRefusesAndNeverRebeginsAsync(check);
        await TestTerminalPasteAsync(check);
        await TestAllSevenRefusalsAndOpenWhenAtSpiMissingAsync(check);
        await TestStepAPutBackTimingOwnershipAndAdoptionAsync(check);
        await TestUnwatchedSpacingAndWordFreeLogAsync(check);
        await TestSettings1257Async(check);
        await TestKeyTapWhileProcessingNeverOverlapsTakesAsync(check);
        await TestMicOpensAtKeyDownAndReleaseDuringSlowProbeEndsTakeAsync(check);
        await TestLateCancelNeverErasesNextTakeCaptureAsync(check);
        await TestSingleClockDoubleTapAsync(check);
        await TestDelayedFinishMatchesWindowsAsync(check);
        await TestCancelDuringRecognitionMatchesWindowsAsync(check);
        await TestCancelBoundaryAtClipboardTouchAsync(check);
        await TestWaylandBackendResyncsAfterCanceledCallAsync(check);
        await TestKeydDisconnectWhileHeldEndsTakeNormallyAsync(check);
        await TestReleaseTimestampStartsStopWaitWithSlowLiveAsync(check);
        await TestPureWaylandGnomeCardTruthAsync(check);
        await TestRepeatedSentenceNotSeenBeforeSecondCopyLandsAsync(check);
    }

    sealed class CountRelease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    sealed class BrokenMic : IAudioCaptureSource
    {
        public Task<float[]> CaptureAsync(string? device, Action<float>? rms, Action<float[]>? chunk, CancellationToken token)
            => Task.FromException<float[]>(new IOException());
    }

    static void TestLinuxCardStatus(Action<string, bool, string?> check)
    {
        var statuses = new[] { typeof(Delivery), typeof(NoTypePlaces) }
            .SelectMany(t => t.GetFields()).Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string?)f.GetRawConstantValue()).Append(null);
        foreach (bool terminal in new[] { false, true }) {
            var capture = new KeyDownCapture(1, 2, null, false, 0, InsertionRoute.GuardedClipboardPaste, TerminalPaste: terminal);
            foreach (var raw in statuses) {
                var status = LinuxInsertionCoordinator.PasteStatus(raw, capture);
                bool clean = !status.Contains("Windows");
                foreach (var card in Enum.GetValues<DeliveryCard>()) {
                    foreach (string source in new[] { status, raw ?? Delivery.KeysBlockedStatus }) {
                        var (title, reason, hint) = UI.CopyCardWindow.CardLines(source, card);
                        clean &= !(title + reason + hint).Contains("Windows");
                    }
                }
                if (raw is null or Delivery.KeysBlockedStatus) {
                    string chord = terminal ? "Ctrl+Shift+V" : "Ctrl+V";
                    var lines = UI.CopyCardWindow.CardLines(status, DeliveryCard.ClipboardPaste);
                    clean &= status == $"pFlow could not paste. Press {chord}." &&
                        lines.Reason == "pFlow could not paste." && lines.Hint == $"Press {chord}";
                }
                check($"Linux delivery status and card match the desktop (terminal={terminal})", clean, null);
            }
        }
    }

    sealed class FixtureCapture(float[] samples) : IAudioCaptureSource
    {
        public async Task<float[]> CaptureAsync(string? device, Action<float>? rms, Action<float[]>? chunk, CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { }
            return samples;
        }
    }

    static async Task TestWhisperEmptyPiecesAsync(Action<string, bool, string?> check)
    {
        foreach (string mode in new[] { "tap", "tail", "middle", "empty", "error1", "error2", "error3", "error4" }) {
            var dir = Directory.CreateTempSubdirectory("pf-whisper-");
            try {
                var store = new StateStore(dir.FullName);
                var log = TroubleshootingLog.Start(dir.FullName, true, new DiagnosticRecorder());
                var samples = new float[mode == "tap" ? 8000 : 55 * 16000];
                // A 200 ms tap alone, or after a pause that cuts the last 200 ms into a separate request.
                if (mode != "tap") Array.Fill(samples, 0.2f, 0, 53 * 16000);
                Array.Fill(samples, 0.2f, samples.Length - 3200, 3200);
                int calls = 0, cards = 0, primary = 0, lastSize = 0;
                using var manager = new LinuxSpeechManager(
                    _ => Task.FromResult<IParakeetEngine>(new Program.FakeParakeet(_ => { primary++; return ""; })),
                    (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((pcm, lang) => {
                        LiveWorkerProtocol.EncodePiece(lang, "", pcm);
                        lastSize = pcm.Length;
                        calls++;
                        if (mode == $"error{calls}") throw new IOException();
                        if (mode is "empty" or "tap" || mode == "tail" && calls == 4 || mode == "middle" && calls == 2) return "";
                        // A list item keeps whitespace through the later cleanup, exposing a doubled join.
                        return new[] { "- First", "second", "third", "last" }[calls - 1];
                    })), "X64", log);
                var keys = new MockKeySource();
                using var trigger = new LinuxKeyTrigger(keys);
                var clip = new MockClipboardBackend();
                using var paste = new GuardedPasteInserter(clip, autoTick: false);
                var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                    new MutableWindowProvider(new ActiveWindowInfo("app", "app", "app", 500, 1001)),
                    new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "app", senderPid: 500)),
                    null, paste, store, _ => cards++);
                using var loop = new LinuxDictationLoop(trigger, new FixtureCapture(samples),
                    (audio, prefs, ct) => manager.TranscribeAsync(audio, prefs, ct), coord,
                    new Preferences { Cleanup = false, Paragraphs = false });
                bool failed = false;
                InsertionOutcome? outcome = null;
                loop.PhaseChanged += phase => failed |= phase == Phase.Failed;
                loop.TakeFinished += value => outcome = value;
                keys.Press(1000);
                await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(3));
                keys.Release(1800);
                await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(5));
                string? expected = mode switch { "tail" => "- First second third", "middle" => "- First third last", _ => null };
                bool error = mode.StartsWith("error");
                check($"Whisper {mode} keeps ordered words only on success", primary == 1 && cards == 0 &&
                    failed == error && (outcome == null) == error && calls == (error ? mode[^1] - '0' : mode == "tap" ? 1 : 4) &&
                    (mode != "tail" || lastSize == 3200) &&
                    (expected == null ? clip.PasteCalls == 0 && store.History.Count == 0 :
                        outcome?.Inserted == true && clip.PasteCalls == 1 && clip.LastPastedText?.Trim() == expected &&
                        store.History.Count == 1 && store.History[0].Text == expected),
                    $"primary={primary} calls={calls} last={lastSize} failed={failed} cards={cards} pastes={clip.PasteCalls}");
                if (mode is "tail" or "empty") {
                    var lines = log.Lines().Where(line => line.Contains("whisper empty voiced")).ToArray();
                    check($"Whisper {mode} logs empty count and duration once", lines.Length == 1 &&
                        lines[0].EndsWith(mode == "tail" ? "pieces=1 totalMs=200" : "pieces=4 totalMs=55000"), null);
                }
            } finally { dir.Delete(true); }
        }
    }

    static async Task TestIdleLifetimeAsync(Action<string, bool, string?> check)
    {
        foreach (string end in new[] { "deliver", "cancel", "refuse", "password", "fail", "mic", "quit" }) {
            var keys = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keys);
            var window = new MutableWindowProvider(new ActiveWindowInfo("app", "app", "app", 500, 1001));
            var field = TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "app", senderPid: 500);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, window,
                new MutableA11yProbe(field with { IsPassword = end == "password" }), null, paste);
            int held = 0, requests = 0;
            bool heldAtPaste = false, failed = false;
            clip.OnAfterSetSecret = () => heldAtPaste = held == 1;
            var releaseCapture = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loop = new LinuxDictationLoop(trigger, end == "quit" ? new GateOnFirstCancelAudioSource(releaseCapture)
                : end == "mic" ? new BrokenMic() : new InstantAudioSource(),
                (_, _, _) => end == "fail" ? throw new IOException() :
                    Task.FromResult(new DictationResult("Example.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 10)),
                coord, new Preferences()) {
                HoldIdle = () => { requests++; held++; return new CountRelease(() => held--); }
            };
            loop.PhaseChanged += phase => failed |= phase == Phase.Failed;
            keys.Press(1000);
            await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(2));
            bool during = held == 1;
            if (end == "quit") {
                loop.Dispose();
                check("quit releases idle lease before capture finishes", held == 0, null);
                releaseCapture.SetResult(true);
            }
            else if (end == "cancel") loop.CancelTake();
            else if (end != "password") {
                if (end == "refuse") window.Current = new ActiveWindowInfo("other", "other", "other", 501, 1002);
                keys.Release(1800);
            }
            await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(3));
            check("idle lease released on " + end, requests == 1 && held == 0 &&
                during == (end is not ("password" or "mic")) && failed == (end == "fail") &&
                (end != "deliver" || heldAtPaste) && clip.PasteCalls == (end == "deliver" ? 1 : 0),
                $"requests={requests} held={held} during={during} paste={clip.PasteCalls}");
        }
        var expired = new TaskCompletionSource();
        using var lease = new IdleInhibitor(new CountRelease(() => expired.SetResult()), TimeSpan.FromMilliseconds(20));
        await expired.Task.WaitAsync(TimeSpan.FromSeconds(2));
        lease.Dispose();
        check("stuck take releases exactly once at ceiling", expired.Task.IsCompletedSuccessfully, null);
    }

    static async Task TestKeyTapWhileProcessingNeverOverlapsTakesAsync(Action<string, bool, string?> check)
    {
        var keySource = new MockKeySource();
        using var trigger = new LinuxKeyTrigger(keySource);
        var clip = new MockClipboardBackend();
        using var paste = new GuardedPasteInserter(clip, autoTick: false);
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            null, paste);

        var transcribeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowTranscribeFinish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int transcribeCalls = 0;

        using var loop = new LinuxDictationLoop(
            trigger,
            new InstantAudioSource(),
            async (_, _, _) => {
                Interlocked.Increment(ref transcribeCalls);
                transcribeStarted.TrySetResult(true);
                await allowTranscribeFinish.Task;
                return new DictationResult("First take.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 10);
            },
            coord,
            new Preferences());

        var finished = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.TakeFinished += o => finished.TrySetResult(o);

        // Start & release Take 1 -> blocks in transcribe().
        keySource.Press(1000);
        keySource.Release(1500);
        await transcribeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Double-tap while Take 1 is still processing -> must NOT clobber processing or start Take 2.
        keySource.Press(2000);
        keySource.Release(2050);
        keySource.Press(2120);
        keySource.Release(2170);
        await Task.Delay(50);

        allowTranscribeFinish.TrySetResult(true);
        var outcome = await finished.Task.WaitAsync(TimeSpan.FromSeconds(2));

        check("PF13: key taps while previous take is processing never clobber processing or overlap takes",
            outcome.Inserted && transcribeCalls == 1 && clip.PasteCalls == 1 && !loop.IsBusy,
            $"inserted={outcome.Inserted} transcribeCalls={transcribeCalls} pastes={clip.PasteCalls}");
    }

    static async Task TestMicOpensAtKeyDownAndReleaseDuringSlowProbeEndsTakeAsync(Action<string, bool, string?> check)
    {
        // (a) Audio from the first 50 ms is captured while a slow (350 ms) AT-SPI probe is still running.
        var keySource = new MockKeySource();
        using var trigger = new LinuxKeyTrigger(keySource);
        var clip = new MockClipboardBackend();
        using var paste = new GuardedPasteInserter(clip, autoTick: false);
        var slowProbe = new DelayedA11yProbe(350, TargetAccessibilitySnapshot.Unavailable("slow"));
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            slowProbe, null, paste);

        var captureOpenedAt = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedAudio = new TimedAudioSource(captureOpenedAt);
        float[]? receivedSamples = null;
        var finished = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loop = new LinuxDictationLoop(
            trigger, timedAudio,
            (samples, _, _) => {
                receivedSamples = samples;
                return Task.FromResult(new DictationResult("Early words.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5));
            },
            coord, new Preferences());
        loop.TakeFinished += o => finished.TrySetResult(o);

        long keyDownTick = Environment.TickCount64;
        keySource.Press(1000);
        long openTick = await captureOpenedAt.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
        // Hold 320 ms (valid take >= TakeStart.MinimumMs) while 350 ms probe is still running.
        await Task.Delay(150);
        keySource.Release(1320);

        var outcome = await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
        bool openedImmediately = (openTick - keyDownTick) < 50;
        bool capturedEarlyAudio = receivedSamples != null && receivedSamples.Length >= 4800 && receivedSamples[0] > 0.2f;
        check("PF13: mic opens at key-down (<50 ms) and captures audio from the first 50 ms during a slow probe",
            openedImmediately && capturedEarlyAudio && outcome.Inserted,
            $"openDelayMs={openTick - keyDownTick} samples={receivedSamples?.Length ?? 0} inserted={outcome.Inserted}");
        check("PF13: release during a 350 ms probe ends capture cleanly with no mic left open",
            !timedAudio.IsCapturing && !loop.IsBusy && timedAudio.StopDelayMs < 100,
            $"capturing={timedAudio.IsCapturing} busy={loop.IsBusy} stopDelayMs={timedAudio.StopDelayMs}");

        // (a2) Accidental 150 ms tap (< TakeStart.MinimumMs) during a 350 ms probe ends capture cleanly AND
        //      is discarded by TakeStart.TooShort without running recognition or pasting.
        var shortProbe = new DelayedA11yProbe(350, TargetAccessibilitySnapshot.Unavailable("slow"));
        var coordShort = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            shortProbe, null, paste);
        var ksShort = new MockKeySource();
        using var trigShort = new LinuxKeyTrigger(ksShort);
        var openShort = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var shortAudio = new TimedAudioSource(openShort);
        int shortTranscribed = 0;
        var shortCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loopShort = new LinuxDictationLoop(
            trigShort, shortAudio,
            (_, _, _) => {
                Interlocked.Increment(ref shortTranscribed);
                return Task.FromResult(new DictationResult("Stray word.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5));
            },
            coordShort, new Preferences());
        loopShort.PhaseChanged += p => { if (p == Phase.Canceled) shortCanceled.TrySetResult(true); };

        ksShort.Press(1000);
        await openShort.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
        await Task.Delay(50);
        ksShort.Release(1150); // 150 ms accidental tap (< TakeStart.MinimumMs = 300 ms)
        await shortCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (loopShort.LastWorkTask != null) await loopShort.LastWorkTask;
        check("PF13: accidental <300 ms tap (no second press) ends capture cleanly and is discarded without recognition (TakeStart.TooShort)",
            !shortAudio.IsCapturing && !loopShort.IsBusy && shortTranscribed == 0,
            $"capturing={shortAudio.IsCapturing} busy={loopShort.IsBusy} transcribed={shortTranscribed}");

        // (b) Chord cancel during a 350 ms probe stops capture cleanly with no mic left open.
        var cancelProbe = new DelayedA11yProbe(350, TargetAccessibilitySnapshot.Unavailable("slow"));
        var coord2 = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            cancelProbe, null, paste);
        var keySource2 = new MockKeySource();
        using var trigger2 = new LinuxKeyTrigger(keySource2);
        var open2 = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedAudio2 = new TimedAudioSource(open2);
        var canceledPhase = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loop2 = new LinuxDictationLoop(
            trigger2, timedAudio2,
            (_, _, _) => Task.FromResult(new DictationResult("Never.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5)),
            coord2, new Preferences());
        loop2.PhaseChanged += p => { if (p == Phase.Canceled) canceledPhase.TrySetResult(true); };

        keySource2.Press(2000);
        await open2.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
        await Task.Delay(60);
        keySource2.AbortChord(2060); // chord cancel while probe still running
        await canceledPhase.Task.WaitAsync(TimeSpan.FromSeconds(2));
        check("PF13: chord cancel during slow probe stops capture and leaves no mic open",
            !timedAudio2.IsCapturing && !loop2.IsBusy,
            $"capturing={timedAudio2.IsCapturing} busy={loop2.IsBusy}");

        // (c) Key-down refusal (password field) during a slow probe discards capture and leaves no mic open.
        var pwProbe = new DelayedA11yProbe(180, new TargetAccessibilitySnapshot(
            Available: true, Confirmed: false, Role: AtSpiRoles.PasswordText,
            Editable: true, ReadOnly: false, IsPassword: true, IsTerminal: false,
            ElementClass: null, AppName: "chromium"));
        var coord3 = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            pwProbe, null, paste);
        var keySource3 = new MockKeySource();
        using var trigger3 = new LinuxKeyTrigger(keySource3);
        var open3 = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedAudio3 = new TimedAudioSource(open3);
        var idlePhase = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int pwTranscribed = 0;
        using var loop3 = new LinuxDictationLoop(
            trigger3, timedAudio3,
            (_, _, _) => {
                Interlocked.Increment(ref pwTranscribed);
                return Task.FromResult(new DictationResult("Secret.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5));
            },
            coord3, new Preferences());
        loop3.PhaseChanged += p => { if (p == Phase.Idle) idlePhase.TrySetResult(true); };

        keySource3.Press(3000);
        await open3.Task.WaitAsync(TimeSpan.FromMilliseconds(200));
        await idlePhase.Task.WaitAsync(TimeSpan.FromSeconds(2));
        keySource3.Release(3500);
        await Task.Delay(50);
        check("PF13: delayed password refusal stops capture cleanly and never transcribes or leaves mic open",
            !timedAudio3.IsCapturing && !loop3.IsBusy && pwTranscribed == 0,
            $"capturing={timedAudio3.IsCapturing} busy={loop3.IsBusy} transcribed={pwTranscribed}");

        // (d) Double-tap (tap 1 60 ms + 80 ms gap + tap 2) promotes cleanly into continuous mode and delivers once!
        var keySource4 = new MockKeySource();
        using var trigger4 = new LinuxKeyTrigger(keySource4);
        var clip4 = new MockClipboardBackend();
        using var paste4 = new GuardedPasteInserter(clip4, autoTick: false);
        var coord4 = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            null, paste4);
        int dtTranscribeCalls = 0;
        var dtFinished = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loop4 = new LinuxDictationLoop(
            trigger4, new InstantAudioSource(),
            (_, _, _) => {
                Interlocked.Increment(ref dtTranscribeCalls);
                return Task.FromResult(new DictationResult("Double tap words.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5));
            },
            coord4, new Preferences());
        loop4.TakeFinished += o => dtFinished.TrySetResult(o);

        keySource4.Press(4000);
        await Task.Delay(50);
        keySource4.Release(4050);
        await Task.Delay(70);
        keySource4.Press(4120);
        await Task.Delay(50);
        keySource4.Release(4170);
        await Task.Delay(120);
        // Stop tap
        keySource4.Press(4290);
        await Task.Delay(50);
        keySource4.Release(4340);

        var dtOutcome = await dtFinished.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check("PF13: double-tap cancels tap-1 short stop, records continuous take, and delivers once",
            dtOutcome.Inserted && dtTranscribeCalls == 1 && clip4.PasteCalls == 1 && !loop4.IsBusy,
            $"inserted={dtOutcome.Inserted} transcribes={dtTranscribeCalls} pastes={clip4.PasteCalls} busy={loop4.IsBusy}");
    }

    static async Task TestLateCancelNeverErasesNextTakeCaptureAsync(Action<string, bool, string?> check)
    {
        // Exact input from review-3-r4 finding 1:
        // Right Ctrl+C (chord cancel) in a slow app A, hold Right Ctrl again within 0.5 s while the
        // old cancel is still finishing, click window B mid-take, release -> MUST refuse FocusChanged
        // with one card and 0 pastes in B (and on GNOME, old cancel must not cancel take 2's IBus take).
        var slowFirstProbe = new FirstCallSlowA11yProbe(delayMs: 320);
        var win = new MutableWindowProvider(new ActiveWindowInfo("soffice.bin", "soffice.bin", "LibreOffice", 500, 1001));
        var clip = new MockClipboardBackend();
        using var paste = new GuardedPasteInserter(clip, autoTick: false);
        var cards = new List<CopyCardOffer>();
        var outcomes = new List<InsertionOutcome>();
        string dir = Path.Combine(Path.GetTempPath(), "pflow-late-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            var store = new StateStore(dir);
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots, win, slowFirstProbe, null, paste, store,
                onCopyCard: o => cards.Add(o));
            var keySource = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keySource);
            using var loop = new LinuxDictationLoop(
                trigger, new InstantAudioSource(),
                (_, _, _) => Task.FromResult(new DictationResult("Must not paste into B.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5)),
                coord, store.Preferences);
            loop.TakeFinished += o => outcomes.Add(o);

            // Take 1: Right Ctrl down in slow app A, then Right Ctrl+C (chord cancel) after 30 ms.
            keySource.Press(1000);
            await Task.Delay(30);
            keySource.AbortChord(1030);
            Task? cancelTask = loop.LastWorkTask;
            keySource.Release(1060);

            // Take 2: hold Right Ctrl again within 0.5 s (60 ms later, while take 1's 320 ms probe/cancel is still in flight!).
            await Task.Delay(60);
            keySource.Press(1200);
            await Task.Delay(120); // take 2 captures Window A fast; wait past take 1's late cancel completion
            if (cancelTask != null) await cancelTask;
            // Click Window B mid-take, then release after >300 ms hold.
            win.Current = new ActiveWindowInfo("gedit", "gedit", "gedit", 600, 2002);
            keySource.Release(1700);
            if (loop.LastWorkTask != null) await loop.LastWorkTask;

            check("PF13: late cancel in slow app never erases next take's key-down window (refuses FocusChanged with 1 card, 0 pastes in B)",
                outcomes.Count == 1 && !outcomes[0].Inserted && outcomes[0].Refusal == DeliveryRefusal.FocusChanged &&
                cards.Count == 1 && clip.PasteCalls == 0,
                $"outcomes={outcomes.Count} inserted={outcomes.FirstOrDefault()?.Inserted} refusal={outcomes.FirstOrDefault()?.Refusal} cards={cards.Count} pastes={clip.PasteCalls}");
        } finally {
            Directory.Delete(dir, recursive: true);
        }

        // GNOME side: take 1 binds IBus first, chord-cancels while its audio stop is still in flight,
        // take 2 starts and binds IBus, and then take 1's late CancelTakeAsync(cap1) runs —
        // it MUST NOT cancel take 2's active IBus take (kills m2 if CancelImeIfOwnedAsync drops ownership check).
        var releaseFirstCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gnomeIme = new MockImeBridge();
        var gnomeCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new MutableWindowProvider(null),
            new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "soffice.bin", senderPid: 500)),
            gnomeIme,
            pasteInserter: null);
        var ksG = new MockKeySource();
        using var trigG = new LinuxKeyTrigger(ksG);
        var gnomeOutcomes = new List<InsertionOutcome>();
        using var loopG = new LinuxDictationLoop(
            trigG, new GateOnFirstCancelAudioSource(releaseFirstCancel),
            (_, _, _) => Task.FromResult(new DictationResult("Stays on GNOME.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5)),
            gnomeCoord, new Preferences());
        loopG.TakeFinished += o => gnomeOutcomes.Add(o);

        ksG.Press(1000);
        await loopG.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(5)); // includes assigning IBus ownership
        ksG.AbortChord(1030);
        Task? gCancel = loopG.LastWorkTask;
        ksG.Release(1060);

        ksG.Press(1200);
        await loopG.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(5)); // includes assigning IBus ownership
        releaseFirstCancel.TrySetResult(true);
        if (gCancel != null) await gCancel;
        bool imeStillActiveAfterLateCancel = gnomeIme.HasActiveTake;
        int imeCancelsAfterLateCancel = gnomeIme.CancelCount;
        ksG.Release(1700);
        if (loopG.LastWorkTask != null) await loopG.LastWorkTask;

        check("PF13 GNOME: late cancel of bound take 1 never cancels take 2's active IBus take",
            gnomeIme.BeginCount == 2 && imeStillActiveAfterLateCancel && imeCancelsAfterLateCancel == 0 &&
            gnomeOutcomes.Count == 1 && gnomeOutcomes[0].Inserted && gnomeIme.CommitCount == 1,
            $"begins={gnomeIme.BeginCount} imeActiveAfterCancel={imeStillActiveAfterLateCancel} cancels={imeCancelsAfterLateCancel} outcomes={gnomeOutcomes.Count} inserted={gnomeOutcomes.FirstOrDefault()?.Inserted} refusal={gnomeOutcomes.FirstOrDefault()?.Refusal} commits={gnomeIme.CommitCount}");
    }

    sealed class GateOnFirstCancelAudioSource(TaskCompletionSource<bool> releaseFirstCancel) : IAudioCaptureSource
    {
        int calls;
        public async Task<float[]> CaptureAsync(string? deviceName, Action<float>? onLevel, Action<float[]>? onChunk, CancellationToken cancel)
        {
            int call = Interlocked.Increment(ref calls);
            try { await Task.Delay(Timeout.Infinite, cancel); } catch (OperationCanceledException) { }
            if (call == 1) {
                await releaseFirstCancel.Task.WaitAsync(TimeSpan.FromSeconds(2));
                return Array.Empty<float>();
            }
            return new float[RecordingFormat.SampleRate];
        }
    }

    sealed class FirstCallSlowA11yProbe(int delayMs) : IAtSpiTargetProbe
    {
        int calls;
        public long WindowActivationGeneration => 0;
        public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = CallDeadline.Default)
        {
            if (Interlocked.Increment(ref calls) == 1) {
                Thread.Sleep(delayMs);
            }
            return TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "soffice.bin", senderPid: 500);
        }
    }

    static async Task TestSingleClockDoubleTapAsync(Action<string, bool, string?> check)
    {
        // 299 ms tap by key timestamps (even when >330 ms wall-clock elapsed) then second press 100 ms later
        // -> continuous take continues the same recording (keeps tap 1's words) and reaches History once!
        string histDirA = Path.Combine(Path.GetTempPath(), "pflow-clock-a-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(histDirA);
        try {
            var storeA = new StateStore(histDirA);
            var keySource = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keySource);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                null, paste, storeA);
            var audio = new PhasedAudioSource(0.21f);
            using var loop = new LinuxDictationLoop(
                trigger,
                audio,
                (samples, _, _) => {
                    bool hasPart1 = samples.Any(s => MathF.Abs(s - 0.21f) < 0.01f);
                    bool hasPart2 = samples.Any(s => MathF.Abs(s - 0.73f) < 0.01f);
                    string text = (hasPart1 && hasPart2) ? "Tap one continuous two." : hasPart2 ? "Only two." : "Only one.";
                    return Task.FromResult(new DictationResult(text, SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5));
                },
                coord,
                storeA.Preferences);

            keySource.Press(1000);
            // Force wall-clock stopwatch past DoubleTapMs (300 ms) while key timestamps are 299 ms apart!
            await Task.Delay(335);
            keySource.Release(1299);
            Task? tap1Stop = loop.LastWorkTask;
            await Task.Delay(40);
            audio.CurrentMarker = 0.73f;
            keySource.Press(1399); // 100 ms after release by key timestamps -> TriggerAction.Continuous
            keySource.Release(1449);
            await Task.Delay(80);
            bool inContinuous = trigger.Continuous;
            // Tap to stop continuous mode.
            keySource.Press(1900);
            keySource.Release(1960);
            Task? finalStop = loop.LastWorkTask;
            if (tap1Stop != null) await tap1Stop;
            if (finalStop != null) await finalStop;

            bool reachedHistory = storeA.History.Count == 1 && storeA.History[0].Text == "Tap one continuous two.";
            check("PF13 single clock + double-tap keeps tap 1 audio: 299 ms tap + press starts continuous take with both parts in one paste",
                inContinuous && audio.CaptureCalls == 1 && reachedHistory && clip.PasteCalls == 1 && clip.LastPastedText == "Tap one continuous two. ",
                $"inContinuous={inContinuous} captures={audio.CaptureCalls} history={storeA.History.Count} pastes={clip.PasteCalls} pasted='{clip.LastPastedText}'");
        } finally {
            Directory.Delete(histDirA, recursive: true);
        }
    }

    static async Task TestDelayedFinishMatchesWindowsAsync(Action<string, bool, string?> check)
    {
        // 1. Tap, press just inside StopWaitMs, hold -> ONE paste holding both parts, ONE History row,
        //    mic stays open through the stop wait (fails if the mic closes at release).
        //    Also verifies a longer hold (450 ms > DoubleTapMs) + re-press inside StopWaitMs continues the same take.
        string dir1 = Path.Combine(Path.GetTempPath(), "pflow-df-1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir1);
        try {
            var store = new StateStore(dir1);
            var keySource = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keySource);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var win = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots, win,
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                null, paste, store);
            var audio = new PhasedAudioSource(0.21f);
            int transcribeCalls = 0;
            using var loop = new LinuxDictationLoop(
                trigger, audio,
                (samples, _, _) => {
                    Interlocked.Increment(ref transcribeCalls);
                    bool p1 = samples.Any(s => MathF.Abs(s - 0.21f) < 0.01f);
                    bool p2 = samples.Any(s => MathF.Abs(s - 0.73f) < 0.01f);
                    string words = (p1 && p2) ? "Yes and part two." : p1 ? "Yes" : "Part two.";
                    return Task.FromResult(new DictationResult(words, SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5));
                },
                coord, store.Preferences);

            // (1a) Short tap 200 ms, then press 305 ms later (> DoubleTapMs, inside StopWaitMs = 310 ms), hold > StopWaitMs of wall time.
            // Holding > 310 ms wall time before emitting part 2 proves the re-press actually took the first stop back (kills mutant k1).
            keySource.Press(1000);
            await Task.Delay(50);
            keySource.Release(1200);
            Task? firstStop = loop.LastWorkTask;
            await Task.Delay(120); // well inside wall-clock StopWaitMs (310 ms)
            bool micStillOpenInWait = audio.IsCapturing;
            keySource.Press(1505); // 305 ms by key timestamps -> TriggerAction.Start (hold-again, not Continuous)
            await Task.Delay(TakeStart.StopWaitMs + 100); // hold past first release's StopWaitMs in real wall time
            bool stillRecordingPastFirstWait = audio.IsCapturing && transcribeCalls == 0;
            audio.CurrentMarker = 0.73f;
            await Task.Delay(60);
            keySource.Release(5505);
            Task? finalStop = loop.LastWorkTask;
            if (firstStop != null) await firstStop;
            if (finalStop != null) await finalStop;

            bool tapThenHoldOk = micStillOpenInWait &&
                stillRecordingPastFirstWait &&
                audio.CaptureCalls == 1 &&
                transcribeCalls == 1 &&
                clip.PasteCalls == 1 &&
                clip.PastedTexts.SequenceEqual(["Yes and part two. "]) &&
                store.History.Count == 1 &&
                store.History[0].Text == "Yes and part two.";

            // (1b) Longer hold (450 ms > DoubleTapMs), release, re-press inside StopWaitMs, hold > StopWaitMs -> ONE paste with both parts
            audio.CurrentMarker = 0.21f;
            keySource.Press(10000);
            await Task.Delay(50);
            keySource.Release(10450);
            Task? holdStop1 = loop.LastWorkTask;
            await Task.Delay(120);
            keySource.Press(10600);
            await Task.Delay(TakeStart.StopWaitMs + 80);
            bool longHoldStillRecording = audio.IsCapturing && transcribeCalls == 1;
            audio.CurrentMarker = 0.73f;
            await Task.Delay(60);
            keySource.Release(12600);
            Task? holdStop2 = loop.LastWorkTask;
            if (holdStop1 != null) await holdStop1;
            if (holdStop2 != null) await holdStop2;

            bool longHoldRepressOk = longHoldStillRecording &&
                audio.CaptureCalls == 2 &&
                transcribeCalls == 2 &&
                clip.PasteCalls == 2 &&
                store.History.Count == 2 &&
                store.History[0].Text == "Yes and part two.";

            check("PF13 DelayedFinish (1): tap + press inside StopWaitMs + hold (and longer-hold re-press) keeps mic open -> one paste with both parts, one History row",
                tapThenHoldOk && longHoldRepressOk,
                $"micOpen={micStillOpenInWait} stillRec1={stillRecordingPastFirstWait} stillRec2={longHoldStillRecording} captures={audio.CaptureCalls} transcribes={transcribeCalls} pastes={clip.PasteCalls} hist={store.History.Count} pasted=[{string.Join("|", clip.PastedTexts)}]");
        } finally {
            Directory.Delete(dir1, recursive: true);
        }

        // 2. Tap in window A, click window B, press inside StopWaitMs -> ONE FocusChanged card, nothing in B
        //    (fails if a second key-down capture replaces the first).
        string dir2 = Path.Combine(Path.GetTempPath(), "pflow-df-2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir2);
        try {
            var store = new StateStore(dir2);
            var keySource = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keySource);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var win = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
            var cards = new List<CopyCardOffer>();
            var outcomes = new List<InsertionOutcome>();
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots, win,
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                null, paste, store,
                onCopyCard: o => cards.Add(o));
            using var loop = new LinuxDictationLoop(
                trigger, new InstantAudioSource(),
                (_, _, _) => Task.FromResult(new DictationResult("Stays refused in B.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5)),
                coord, store.Preferences);
            loop.TakeFinished += o => outcomes.Add(o);

            keySource.Press(1000);
            await Task.Delay(60); // allow Window A capture at first key-down
            keySource.Release(1200);
            Task? firstStop = loop.LastWorkTask;
            await Task.Delay(100); // inside StopWaitMs
            win.Current = new ActiveWindowInfo("gedit", "gedit", "gedit", 600, 2002); // click Window B
            keySource.Press(1505); // re-press inside wait while B is focused -> must keep Window A capture!
            await Task.Delay(80);
            keySource.Release(3505);
            Task? finalStop = loop.LastWorkTask;
            if (firstStop != null) await firstStop;
            if (finalStop != null) await finalStop;

            check("PF13 DelayedFinish (2): tap in A, switch to B, press inside StopWaitMs -> one FocusChanged card, nothing in B",
                outcomes.Count == 1 && !outcomes[0].Inserted && outcomes[0].Refusal == DeliveryRefusal.FocusChanged &&
                cards.Count == 1 && clip.PasteCalls == 0 && store.History.Count == 1,
                $"outcomes={outcomes.Count} refusal={outcomes.FirstOrDefault()?.Refusal} cards={cards.Count} pastes={clip.PasteCalls} hist={store.History.Count}");
        } finally {
            Directory.Delete(dir2, recursive: true);
        }

        // 3. Tap, press inside StopWaitMs, cancel chord -> nothing pasted, key stays held until physical key-up,
        //    loop is not busy, and a later take works.
        string dir3 = Path.Combine(Path.GetTempPath(), "pflow-df-3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir3);
        try {
            var store = new StateStore(dir3);
            var keySource = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keySource);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                null, paste, store);
            using var loop = new LinuxDictationLoop(
                trigger, new InstantAudioSource(),
                (_, _, _) => Task.FromResult(new DictationResult("Later take works.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5)),
                coord, store.Preferences);

            keySource.Press(1000);
            await Task.Delay(40);
            keySource.Release(1200);
            Task? stop1 = loop.LastWorkTask;
            await Task.Delay(100);
            keySource.Press(1450); // inside StopWaitMs
            await Task.Delay(40);
            keySource.AbortChord(1490); // cancel chord while key is STILL physically held down
            Task? cancelTask = loop.LastWorkTask;
            bool heldAfterChord = trigger.IsTriggerKeyHeld;
            if (cancelTask != null) await cancelTask;
            if (stop1 != null) await stop1;
            bool stillHeldBeforeKeyUp = trigger.IsTriggerKeyHeld;
            keySource.Release(1550);
            bool upAfterKeyUp = !trigger.IsTriggerKeyHeld;
            bool cleanAfterCancel = clip.PasteCalls == 0 && store.History.Count == 0 && !loop.IsBusy;

            // Later take must work cleanly
            keySource.Press(3000);
            await Task.Delay(40);
            keySource.Release(3500);
            if (loop.LastWorkTask != null) await loop.LastWorkTask;

            check("PF13 DelayedFinish (3): tap + press inside wait + cancel chord -> nothing pasted, key never marked up while down, later take works",
                heldAfterChord && stillHeldBeforeKeyUp && upAfterKeyUp && cleanAfterCancel &&
                clip.PasteCalls == 1 && store.History.Count == 1 && !loop.IsBusy,
                $"heldChord={heldAfterChord} heldBeforeUp={stillHeldBeforeKeyUp} upAfter={upAfterKeyUp} clean={cleanAfterCancel} pastes={clip.PasteCalls} hist={store.History.Count} busy={loop.IsBusy}");
        } finally {
            Directory.Delete(dir3, recursive: true);
        }

        // 4. Tap, press AFTER StopWaitMs ran out while tap 1 is still being delivered -> press ignored,
        //    key stays held until physical key-up, one paste, and a later take works.
        string dir4 = Path.Combine(Path.GetTempPath(), "pflow-df-4-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir4);
        try {
            var store = new StateStore(dir4);
            var keySource = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keySource);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                null, paste, store);
            var transcribeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowTranscribe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int seq = 0;
            using var loop = new LinuxDictationLoop(
                trigger, new InstantAudioSource(),
                async (_, _, _) => {
                    int n = Interlocked.Increment(ref seq);
                    if (n == 1) {
                        transcribeStarted.TrySetResult(true);
                        await allowTranscribe.Task;
                        return new DictationResult("First take only.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5);
                    }
                    return new DictationResult("Second take later.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5);
                },
                coord, store.Preferences);

            keySource.Press(1000);
            await Task.Delay(40);
            keySource.Release(1400);
            Task? tap1Task = loop.LastWorkTask;
            // Wait until StopWaitMs expires and tap 1 is actively being processed/delivered
            await transcribeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            // Press while tap 1 is delivering -> must be ignored and keep IsTriggerKeyHeld true until physical key-up
            keySource.Press(2000);
            await Task.Delay(30);
            bool heldDuringIgnoredPress = trigger.IsTriggerKeyHeld;
            keySource.Release(2100);
            bool upAfterIgnoredRelease = !trigger.IsTriggerKeyHeld;

            allowTranscribe.TrySetResult(true);
            if (tap1Task != null) await tap1Task;
            bool afterFirstOk = seq == 1 && clip.PasteCalls == 1 && store.History.Count == 1 && !loop.IsBusy;

            // Later take works cleanly
            keySource.Press(4000);
            await Task.Delay(40);
            keySource.Release(4500);
            if (loop.LastWorkTask != null) await loop.LastWorkTask;

            check("PF13 DelayedFinish (4): press after StopWaitMs while delivering is ignored (key stays held until up), one paste, later take works",
                heldDuringIgnoredPress && upAfterIgnoredRelease && afterFirstOk &&
                seq == 2 && clip.PasteCalls == 2 && store.History.Count == 2 && !loop.IsBusy,
                $"held={heldDuringIgnoredPress} up={upAfterIgnoredRelease} afterFirst={afterFirstOk} seq={seq} pastes={clip.PasteCalls} hist={store.History.Count}");
        } finally {
            Directory.Delete(dir4, recursive: true);
        }
    }

    static async Task TestCancelDuringRecognitionMatchesWindowsAsync(Action<string, bool, string?> check)
    {
        // Turning pFlow off (Enabled = false + CancelTake) OR clicking Cancel in the tray while words
        // are being recognized cancels recognition: nothing pasted, nothing written to History, no card,
        // Phase.Canceled emitted, and a later take works once enabled again.
        string dir = Path.Combine(Path.GetTempPath(), "pflow-cancel-rec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            var store = new StateStore(dir);
            var keySource = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keySource);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var cards = new List<CopyCardOffer>();
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                null, paste, store,
                onCopyCard: o => cards.Add(o));

            var recStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var canceledPhase = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int seq = 0;
            bool tokenCanceledDuringTranscribe = false;

            using var loop = new LinuxDictationLoop(
                trigger, new InstantAudioSource(),
                async (_, _, ct) => {
                    int n = Interlocked.Increment(ref seq);
                    if (n == 1) {
                        recStarted.TrySetResult(true);
                        try {
                            await Task.Delay(5000, ct);
                        } catch (OperationCanceledException) {
                            tokenCanceledDuringTranscribe = true;
                            throw;
                        }
                        return new DictationResult("Must never paste.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5);
                    }
                    return new DictationResult("Recovered after cancel.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5);
                },
                coord, store.Preferences);
            loop.PhaseChanged += p => { if (p == Phase.Canceled) canceledPhase.TrySetResult(true); };

            // Take 1: enters recognition, then pFlow is turned off from tray (Enabled = false; CancelTake()).
            keySource.Press(1000);
            await Task.Delay(40);
            keySource.Release(1500);
            Task? take1 = loop.LastWorkTask;
            await recStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            loop.Enabled = false;
            loop.CancelTake();
            await canceledPhase.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (take1 != null) await take1;

            bool canceledCleanly = tokenCanceledDuringTranscribe &&
                clip.PasteCalls == 0 &&
                store.History.Count == 0 &&
                cards.Count == 0 &&
                !loop.IsBusy;

            // Re-enable and run a normal take -> must paste and save to History.
            loop.Enabled = true;
            keySource.Press(3000);
            await Task.Delay(40);
            keySource.Release(3500);
            if (loop.LastWorkTask != null) await loop.LastWorkTask;

            check("PF13: turning pFlow off / tray Cancel during recognition aborts take (0 pastes, 0 History rows, 0 cards) and next take works",
                canceledCleanly && clip.PasteCalls == 1 && store.History.Count == 1 && !loop.IsBusy,
                $"tokenCanceled={tokenCanceledDuringTranscribe} pastes={clip.PasteCalls} hist={store.History.Count} cards={cards.Count} busy={loop.IsBusy}");
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    static async Task TestCancelBoundaryAtClipboardTouchAsync(Action<string, bool, string?> check)
    {
        // Rule: a cancel is honored only up to the moment pFlow first touches the clipboard for this take.
        // Before that moment: pastes nothing, never touches the clipboard, shows no card.
        // From that moment: runs to completion like an uncancelled take (1 paste, Step A put-back, 0 card).

        // (a) Cancel before touching clipboard (pre-canceled PasteAsync + FinishTakeAsync canceled in key-up wait).
        long nowMs = 1_000;
        var clipPre = new MockClipboardBackend { HonorCancellation = true };
        clipPre.Seed("User prior copy before cancel.");
        using var pastePre = new GuardedPasteInserter(clipPre, () => nowMs, autoTick: false);
        var preCards = new List<CopyCardOffer>();
        var coordPre = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            null, pastePre,
            onCopyCard: o => preCards.Add(o));

        using var preCts = new CancellationTokenSource();
        preCts.Cancel();
        bool pasteThrewBeforeTouch = false;
        try {
            await pastePre.PasteAsync("Must not touch.", "Must not touch.", keepCopyOnClipboard: false, preCts.Token);
        } catch (OperationCanceledException) {
            pasteThrewBeforeTouch = true;
        }

        using var waitCts = new CancellationTokenSource(40);
        bool coordThrewInKeyWait = false;
        try {
            await coordPre.FinishTakeAsync(
                "Must not touch either.",
                new Preferences(),
                waitCts.Token,
                isTriggerKeyHeld: () => true);
        } catch (OperationCanceledException) {
            coordThrewInKeyWait = true;
        }

        check("PF13: cancel before first clipboard touch aborts cleanly (0 clipboard ops, 0 pastes, 0 cards, prior copy intact)",
            pasteThrewBeforeTouch && coordThrewInKeyWait &&
            clipPre.TotalSetSecretCalls == 0 && clipPre.PasteCalls == 0 && preCards.Count == 0 &&
            clipPre.CurrentText() == "User prior copy before cancel.",
            $"pasteThrew={pasteThrewBeforeTouch} coordThrew={coordThrewInKeyWait} sets={clipPre.TotalSetSecretCalls} pastes={clipPre.PasteCalls} cards={preCards.Count}");

        // (b) Probe B: cancel right after SetSecretTextAsync (inside verifyBeforeKey) for BOTH unpadded and padded takes.
        long clockB = 2_000;
        var clipB = new MockClipboardBackend { HonorCancellation = true };
        clipB.Seed("User prior copy Probe B.");
        using var pasteB = new GuardedPasteInserter(clipB, () => clockB, autoTick: false);

        using var ctsUnpadded = new CancellationTokenSource();
        var resUnpadded = await pasteB.PasteAsync(
            "Split second.", "Split second.", keepCopyOnClipboard: false, ctsUnpadded.Token,
            verifyBeforeKey: () => { ctsUnpadded.Cancel(); return null; });
        clockB += GuardedPasteInserter.RestoreDelayMs("Split second.") + 50;
        pasteB.TickPendingReturns();
        bool unpaddedRestored = clipB.CurrentText() == "User prior copy Probe B.";

        using var ctsPadded = new CancellationTokenSource();
        var resPadded = await pasteB.PasteAsync(
            "Second part.", " Second part.", keepCopyOnClipboard: false, ctsPadded.Token,
            verifyBeforeKey: () => { ctsPadded.Cancel(); return null; });
        clockB += GuardedPasteInserter.RestoreDelayMs(" Second part.") + 50;
        pasteB.TickPendingReturns();
        bool paddedRestored = clipB.CurrentText() == "User prior copy Probe B.";

        // (c) End-to-end through LinuxDictationLoop: tray Cancel fires right after SetSecretTextAsync, right before Ctrl+V.
        long clockLoop = 5_000;
        var clipLoop = new MockClipboardBackend { HonorCancellation = true };
        clipLoop.Seed("User prior copy loop.");
        using var pasteLoop = new GuardedPasteInserter(clipLoop, () => clockLoop, autoTick: false);
        var loopCards = new List<CopyCardOffer>();
        var loopOutcomes = new List<InsertionOutcome>();
        var coordLoop = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            null, pasteLoop,
            onCopyCard: o => loopCards.Add(o));
        var ksLoop = new MockKeySource();
        using var trigLoop = new LinuxKeyTrigger(ksLoop);
        using var loop = new LinuxDictationLoop(
            trigLoop, new InstantAudioSource(),
            (_, _, _) => Task.FromResult(new DictationResult("Arrives after clipboard touch.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5)),
            coordLoop, new Preferences());
        loop.TakeFinished += o => loopOutcomes.Add(o);
        clipLoop.OnAfterSetSecret = () => loop.CancelTake();

        ksLoop.Press(1000);
        await Task.Delay(40);
        ksLoop.Release(1500);
        if (loop.LastWorkTask != null) await loop.LastWorkTask;
        clockLoop += GuardedPasteInserter.RestoreDelayMs("Arrives after clipboard touch.") + 50;
        pasteLoop.TickPendingReturns();
        bool loopRestored = clipLoop.CurrentText() == "User prior copy loop.";

        check("PF13: cancel after first clipboard touch finishes paste cleanly (unpadded, padded, and loop: 1 paste, 0 card, Step A restores prior copy)",
            resUnpadded.Inserted && resUnpadded.Card == null && unpaddedRestored &&
            resPadded.Inserted && resPadded.Card == null && paddedRestored && clipB.PasteCalls == 2 &&
            loopOutcomes.Count == 1 && loopOutcomes[0].Inserted && loopOutcomes[0].CopyCard == null &&
            loopCards.Count == 0 && clipLoop.PasteCalls == 1 && loopRestored && !loop.IsBusy,
            $"unpadded={resUnpadded.Inserted}/{unpaddedRestored} padded={resPadded.Inserted}/{paddedRestored} bPastes={clipB.PasteCalls} loopOut={loopOutcomes.Count}/{loopOutcomes.FirstOrDefault()?.Inserted} loopCards={loopCards.Count} loopPastes={clipLoop.PasteCalls} loopRestored={loopRestored}");
    }

    static async Task TestWaylandBackendResyncsAfterCanceledCallAsync(Action<string, bool, string?> check)
    {
        // Probe C: a canceled mid-reply call on WaylandClipboardBackend must never leave the helper pipe
        // one answer behind; the next sequence read and full guarded paste take must succeed cleanly.
        string dir = Path.Combine(Path.GetTempPath(), "pflow-wl-resync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string scriptPath = Path.Combine(dir, "fake-wl-helper.py");
        try {
            File.WriteAllText(scriptPath, """
                #!/usr/bin/env python3
                import sys, time
                sys.stdout.buffer.write(b"READY\n")
                sys.stdout.buffer.flush()
                seq = 13
                while True:
                    line = sys.stdin.buffer.readline()
                    if not line:
                        break
                    cmd = line.decode("ascii", "replace").strip()
                    if cmd == "QUIT":
                        break
                    elif cmd == "SEQ":
                        sys.stdout.buffer.write(f"SEQ {seq}\n".encode("ascii"))
                        sys.stdout.buffer.flush()
                    elif cmd == "SNAPSHOT":
                        sys.stdout.buffer.write(f"SNAP {seq} 0\n".encode("ascii"))
                        sys.stdout.buffer.flush()
                    elif cmd.startswith("SET_SECRET "):
                        parts = cmd.split()
                        n = int(parts[2])
                        if n > 0:
                            sys.stdin.buffer.read(n)
                        seq += 1
                        sys.stdout.buffer.write(f"OK {seq}\n".encode("ascii"))
                        sys.stdout.buffer.flush()
                    elif cmd == "PASTE":
                        sys.stdout.buffer.write(b"O")
                        sys.stdout.buffer.flush()
                        time.sleep(0.25)
                        sys.stdout.buffer.write(b"K\n")
                        sys.stdout.buffer.flush()
                """);
            File.SetUnixFileMode(scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using var backend = await WaylandClipboardBackend.StartAsync(scriptPath, CancellationToken.None);
            uint seqBefore = backend.CurrentSequence();

            using var midCts = new CancellationTokenSource(80);
            bool threwCanceled = false;
            try {
                await backend.SendPasteAsync(midCts.Token);
            } catch (OperationCanceledException) {
                threwCanceled = true;
            }

            // Immediately run PASTE, then a full normal paste take + SEQ after the interrupted call.
            bool immediatePasteOk = await backend.SendPasteAsync(CancellationToken.None) == PasteDispatch.Sent;
            using var paste = new GuardedPasteInserter(backend, autoTick: false);
            var normalTake = await paste.PasteAsync("After interrupted helper call.", "After interrupted helper call.", keepCopyOnClipboard: false, CancellationToken.None);
            uint seqAfter = backend.CurrentSequence();

            check("PF13 Hyprland: WaylandClipboardBackend never stays one reply behind after a mid-call cancel",
                seqBefore == 13 && threwCanceled && immediatePasteOk && normalTake.Inserted && seqAfter == 14,
                $"seqBefore={seqBefore} threw={threwCanceled} immediatePaste={immediatePasteOk} inserted={normalTake.Inserted} refusal={normalTake.Refusal} seqAfter={seqAfter}");
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    static async Task TestKeydDisconnectWhileHeldEndsTakeNormallyAsync(Action<string, bool, string?> check)
    {
        // Real Unix socket test: if pflow-keyd restarts/disconnects while the activation key is held,
        // KeydClient synthesizes key-up so the take finishes normally, IsTriggerKeyHeld clears, and mic does not stay on.
        string sockPath = Path.Combine(Path.GetTempPath(), "pflow-keyd-drop-" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        string dir = Path.Combine(Path.GetTempPath(), "pflow-keyd-drop-hist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using var server = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        try {
            if (File.Exists(sockPath)) File.Delete(sockPath);
            server.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(sockPath));
            server.Listen(2);

            var acceptTask = server.AcceptAsync();
            using var client = new KeydClient(sockPath);
            using var trigger = new LinuxKeyTrigger(client);
            var store = new StateStore(dir);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                null, paste, store);
            var audio = new PhasedAudioSource(0.3f);
            var finished = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var loop = new LinuxDictationLoop(
                trigger, audio,
                (_, _, _) => Task.FromResult(new DictationResult("Ended on keyd drop.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 5)),
                coord, store.Preferences);
            loop.TakeFinished += o => finished.TrySetResult(o);

            var startTask = client.StartAsync(LinuxActivationKeys.KeyRightCtrl, hasAltGr: false, CancellationToken.None);
            using var peer = await acceptTask.WaitAsync(TimeSpan.FromSeconds(2));
            // Read initial set_key command and reply ok
            var buf = new byte[128];
            int r = await peer.ReceiveAsync(buf, System.Net.Sockets.SocketFlags.None).WaitAsync(TimeSpan.FromSeconds(2));
            await peer.SendAsync(Encoding.ASCII.GetBytes("ok key 97\n"), System.Net.Sockets.SocketFlags.None);
            await startTask.WaitAsync(TimeSpan.FromSeconds(2));

            // Key down over the real Unix socket -> mic opens and key is held
            await peer.SendAsync(Encoding.ASCII.GetBytes("down 5000\n"), System.Net.Sockets.SocketFlags.None);
            for (int i = 0; i < 40 && !audio.IsCapturing; i++) await Task.Delay(15);
            bool startedOk = audio.IsCapturing && trigger.IsTriggerKeyHeld;

            // Hold past TakeStart.MinimumMs (300 ms), then drop the socket (simulating pflow-keyd restart) with NO "up" event!
            await Task.Delay(340);
            peer.Shutdown(System.Net.Sockets.SocketShutdown.Both);
            peer.Close();

            var outcome = await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
            check("PF13: lost pflow-keyd connection while key is held synthesizes key-up and finishes take normally",
                startedOk && !trigger.IsTriggerKeyHeld && !audio.IsCapturing && !loop.IsBusy &&
                outcome.Inserted && clip.PasteCalls == 1 && store.History.Count == 1,
                $"started={startedOk} held={trigger.IsTriggerKeyHeld} cap={audio.IsCapturing} busy={loop.IsBusy} inserted={outcome.Inserted} pastes={clip.PasteCalls}");
        } finally {
            try { if (File.Exists(sockPath)) File.Delete(sockPath); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    static async Task TestReleaseTimestampStartsStopWaitWithSlowLiveAsync(Action<string, bool, string?> check)
    {
        var keySource = new MockKeySource();
        using var trigger = new LinuxKeyTrigger(keySource);
        var clip = new MockClipboardBackend();
        using var paste = new GuardedPasteInserter(clip, autoTick: false);
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            null, paste);

        var liveInFlight = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowLiveDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var feedAfterWait = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        float[] captured = [];
        int transcribeCalls = 0;

        var audio = new PostReleaseAudioSource(feedAfterWait.Task);
        using var loop = new LinuxDictationLoop(
            trigger,
            audio,
            (samples, _, _) => {
                Interlocked.Increment(ref transcribeCalls);
                captured = samples;
                return Task.FromResult(new DictationResult("Pre release words.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 10));
            },
            coord,
            new Preferences { LiveTextMode = LiveTextModes.Show, Sounds = false },
            liveRecognizerFunc: async (req, _, _, _) => {
                liveInFlight.TrySetResult(true);
                await allowLiveDone.Task;
                return new LiveWorkerProtocol.Response(req.Session, req.Sequence, [new WhisperWindowSegment(0, 1000, "Pre release", 0.0)], null, 5.0);
            });

        keySource.Press(1000);
        // Wait until live recognizer is actively mid-request (~1.2s of audio accumulated).
        var liveWait = await Task.WhenAny(liveInFlight.Task, Task.Delay(3000));
        bool liveStarted = liveWait == liveInFlight.Task;

        // Release while live worker is still busy (slow live stop).
        keySource.Release(1500);
        Task? stopTask = loop.LastWorkTask;

        // Right after StopWaitMs elapses from the release timestamp (while slow live stop is STILL blocked!),
        // the mic must already be stopped, post-wait audio must not enter the take, and a late press must be ignored.
        await Task.Delay(TakeStart.StopWaitMs + 70);
        feedAfterWait.TrySetResult(true);
        await Task.Delay(40);
        bool captureCanceledBeforeLiveFinished = audio.CaptureCanceled;

        // Late press while slow live stop is still in flight -> ignored because StopWaitMs started at release, not live-stop!
        keySource.Press(2500);
        await Task.Delay(20);
        keySource.Release(2550);

        allowLiveDone.TrySetResult(true);
        if (stopTask != null) await stopTask;

        bool hasPreRelease = captured.Any(s => MathF.Abs(s - 0.25f) < 0.01f);
        bool hasPostWait = captured.Any(s => MathF.Abs(s - 0.90f) < 0.01f);
        check("PF13: release timestamp (not slow live stop) starts StopWaitMs; mic stops before live worker finishes, post-wait audio rejected, late press ignored",
            liveStarted && captureCanceledBeforeLiveFinished && hasPreRelease && !hasPostWait && transcribeCalls == 1 && clip.PasteCalls == 1,
            $"liveStarted={liveStarted} canceledBeforeLive={captureCanceledBeforeLiveFinished} hasPre={hasPreRelease} hasPost={hasPostWait} transcribes={transcribeCalls} pastes={clip.PasteCalls}");
    }

    sealed class PhasedAudioSource(float initialMarker) : IAudioCaptureSource
    {
        public volatile float CurrentMarker = initialMarker;
        public int CaptureCalls { get; private set; }
        public volatile bool IsCapturing;

        public async Task<float[]> CaptureAsync(string? sourceDevice, Action<float>? onRms, Action<float[]>? onChunk, CancellationToken cancel)
        {
            CaptureCalls++;
            IsCapturing = true;
            var total = new List<float>();
            try {
                while (!cancel.IsCancellationRequested) {
                    var chunk = new float[800];
                    Array.Fill(chunk, CurrentMarker);
                    total.AddRange(chunk);
                    onRms?.Invoke(CurrentMarker);
                    onChunk?.Invoke(chunk);
                    try { await Task.Delay(20, cancel); } catch (OperationCanceledException) { break; }
                }
            } finally {
                IsCapturing = false;
            }
            return total.ToArray();
        }
    }

    sealed class PostReleaseAudioSource(Task postReleaseSignal) : IAudioCaptureSource
    {
        public volatile bool CaptureCanceled;

        public async Task<float[]> CaptureAsync(string? sourceDevice, Action<float>? onRms, Action<float[]>? onChunk, CancellationToken cancel)
        {
            var preChunk = new float[1600];
            Array.Fill(preChunk, 0.25f);
            var postChunk = new float[1600];
            Array.Fill(postChunk, 0.90f);
            var total = new List<float>();

            // Feed enough initial chunks to cross the live recognizer window threshold quickly.
            for (int i = 0; i < 16 && !cancel.IsCancellationRequested; i++) {
                total.AddRange(preChunk);
                onRms?.Invoke(0.25f);
                onChunk?.Invoke(preChunk);
                try { await Task.Delay(10, cancel); } catch (OperationCanceledException) { break; }
            }

            while (!cancel.IsCancellationRequested) {
                if (postReleaseSignal.IsCompleted) {
                    // If capture is still running after release, post-release audio leaks in!
                    total.AddRange(postChunk);
                    onChunk?.Invoke(postChunk);
                }
                try { await Task.Delay(10, cancel); } catch (OperationCanceledException) { break; }
            }
            CaptureCanceled = cancel.IsCancellationRequested;
            return total.ToArray();
        }
    }

    sealed class FakeCopyCardNotifier(bool deliver = true) : UI.ICopyCardNotifier
    {
        public event Action<string?>? OpenCardRequested;
        public event Action? NotificationClosed;
        public List<(string Title, string Body)> Sent { get; } = [];
        public int CloseCalls { get; private set; }
        public Dictionary<string, Action> Buttons { get; private set; } = [];
        public Task<bool> NotifyActionsAsync(string title, string body, Dictionary<string, Action> actions)
        {
            Buttons = actions;
            Sent.Add((title, body));
            return Task.FromResult(deliver);
        }

        public Task<bool> NotifyKeptWordsAsync(string title, string body, CancellationToken cancel = default)
        {
            if (!deliver) return Task.FromResult(false);
            Sent.Add((title, body));
            return Task.FromResult(true);
        }

        public Task CloseAsync(CancellationToken cancel = default)
        {
            CloseCalls++;
            return Task.CompletedTask;
        }

        public void TapAction(string? activationToken = null) => OpenCardRequested?.Invoke(activationToken);
        public void SimulateClosed() => NotificationClosed?.Invoke();
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    static async Task TestPureWaylandGnomeCardTruthAsync(Action<string, bool, string?> check)
    {
        // Exercise the REAL PFlowLinuxApp.TryCopySecretClipboardAsync -> LinuxInsertionCoordinator -> CopyCardWindow path
        // on pure-Wayland GNOME (DISPLAY unset, XWayland off).
        string? gdkClipboard = null;
        Task<bool> TryGdk(string t) { gdkClipboard = t; return Task.FromResult(true); }

        var win = new MutableWindowProvider(null);
        var a11y = new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "chromium", senderPid: 700));
        var ime = new MockImeBridge();
        CopyCardOffer? offer = null;
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            win, a11y, ime,
            onCopyCard: o => offer = o,
            copySecretToClipboard: (t, _) => UI.PFlowLinuxApp.TryCopySecretClipboardAsync(
                LinuxSessionKind.GnomeWayland,
                displayEnv: null,
                tryWayland: null,
                tryX11: null,
                tryGdk: TryGdk,
                text: t,
                windowIsFocused: false));

        await coord.BeginTakeAsync(CancellationToken.None);
        a11y.Current = TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "firefox", senderPid: 800);
        ime.SimulateFocusMove();
        var res = await coord.FinishTakeAsync("Fictional pure wayland words.", new Preferences(), CancellationToken.None);
        var (title, _, hint) = InsertionPrompt.CardLines(offer!.Reason, offer.Card);
        check("PF13 pure-Wayland GNOME: unfocused background copy returns false -> CopyOnly card, never falsely claims clipboard",
            !res.Inserted && offer.Card == DeliveryCard.CopyOnly && gdkClipboard == null &&
            !title.Contains("clipboard", StringComparison.OrdinalIgnoreCase) &&
            !hint.Contains("Ctrl+V", StringComparison.OrdinalIgnoreCase),
            $"card={offer.Card} gdkClip={gdkClipboard} title='{title}' hint='{hint}'");

        // When no X11 display is available AND no notifier exists, ShowWordsAsync must return false (nothing shown).
        using var silentCard = new UI.CopyCardWindow(
            tryShowX11Overlay: _ => false,
            showRequestedGtkCard: (_, _, _, _, _) => { },
            hideRequestedGtkCard: () => { },
            copyToClipboard: _ => Task.FromResult(false),
            copyFocusedToClipboard: _ => Task.FromResult(false),
            notifier: new FakeCopyCardNotifier(deliver: false));
        bool silentShown = await silentCard.ShowWordsAsync(offer.Text, offer.Reason, offer.Card);
        check("PF13 pure-Wayland GNOME: fails honestly (returns false) when no X display and notification cannot be shown",
            !silentShown && !silentCard.IsVisible && !silentCard.HasActiveNotification,
            $"shown={silentShown} visible={silentCard.IsVisible}");

        // With org.freedesktop.Notifications available:
        // 1) Refusal sends a word-free desktop notification without opening a focus-stealing card unasked.
        // 2) Tapping the notification opens the focusable GTK card with the kept words and forwards ActivationToken.
        // 3) Clicking Copy on that focused card writes the words to the GDK Wayland clipboard and closes the card.
        using var notifier = new FakeCopyCardNotifier(deliver: true);
        int gtkShownCount = 0;
        string? gtkShownWords = null;
        string? gtkActivationToken = null;
        int gtkHideCount = 0;
        using var card = new UI.CopyCardWindow(
            tryShowX11Overlay: _ => false,
            showRequestedGtkCard: (_, _, words, _, token) => { gtkShownCount++; gtkShownWords = words; gtkActivationToken = token; },
            hideRequestedGtkCard: () => { gtkHideCount++; },
            copyToClipboard: t => UI.PFlowLinuxApp.TryCopySecretClipboardAsync(
                LinuxSessionKind.GnomeWayland, null, null, null, TryGdk, t, windowIsFocused: false),
            copyFocusedToClipboard: t => UI.PFlowLinuxApp.TryCopySecretClipboardAsync(
                LinuxSessionKind.GnomeWayland, null, null, null, TryGdk, t, windowIsFocused: true),
            notifier: notifier);

        bool notified = await card.ShowWordsAsync(offer.Text, offer.Reason, offer.Card);
        bool sentWordFreeNotice = notified &&
            notifier.Sent.Count == 1 &&
            gtkShownCount == 0 &&
            !card.IsVisible &&
            card.HasActiveNotification &&
            notifier.Sent[0].Body.Contains("History", StringComparison.OrdinalIgnoreCase) &&
            !notifier.Sent[0].Title.Contains("wayland", StringComparison.OrdinalIgnoreCase) &&
            !notifier.Sent[0].Body.Contains("wayland", StringComparison.OrdinalIgnoreCase);

        // User taps the notification -> focusable card opens with the kept words and the activation token.
        notifier.TapAction("xdg-activation-token-42");
        bool openedOnTap = gtkShownCount == 1 &&
            gtkShownWords == "Fictional pure wayland words." &&
            gtkActivationToken == "xdg-activation-token-42" &&
            card.IsVisible &&
            !card.HasActiveNotification;

        // User clicks Copy on the focused card -> writes to GDK clipboard and dismisses card.
        bool copied = await card.CopyWordsAsync();
        bool copiedAndClosed = copied &&
            gdkClipboard == "Fictional pure wayland words." &&
            !card.IsVisible &&
            gtkHideCount >= 1;

        check("PF13 pure-Wayland GNOME: refusal sends word-free notification (no focus steal), tap opens card, Copy puts words on clipboard",
            sentWordFreeNotice && openedOnTap && copiedAndClosed,
            $"notice={sentWordFreeNotice} tap={openedOnTap} copy={copiedAndClosed} clip='{gdkClipboard}'");

        // Persistent notification: never marked transient (stays in GNOME notification list / DND until tapped or next take starts)
        // and MUST NOT schedule the 3-minute auto-expiry timer (unlike an overlay card).
        var hints = UI.DesktopNotificationBridge.BuildNotificationHints();
        bool nonTransient = !hints.ContainsKey("transient") &&
            hints.TryGetValue("urgency", out byte urgency) && urgency == 1 &&
            UI.DesktopNotificationBridge.ExpireTimeoutMs == 0;
        int closeBefore = notifier.CloseCalls;
        bool resent = await card.ShowWordsAsync(offer.Text, offer.Reason, offer.Card);
        bool noExpiryOnNotification = !card.ExpiryTimerScheduled;
        card.Dismiss(); // Simulates next take starting
        bool closedOnNextTake = resent && !card.HasActiveNotification && notifier.CloseCalls == closeBefore + 1;

        using var overlayCard = new UI.CopyCardWindow(
            tryShowX11Overlay: _ => true,
            showRequestedGtkCard: (_, _, _, _, _) => { },
            hideRequestedGtkCard: () => { },
            copyToClipboard: _ => Task.FromResult(true),
            copyFocusedToClipboard: _ => Task.FromResult(true),
            notifier: null);
        bool overlayShown = await overlayCard.ShowWordsAsync(offer.Text, offer.Reason, offer.Card);
        bool expiryOnOverlay = overlayShown && overlayCard.ExpiryTimerScheduled;

        check("PF13 pure-Wayland GNOME: notification omits transient hint, schedules no 3-minute auto-expiry, and closes on next take",
            nonTransient && noExpiryOnNotification && expiryOnOverlay && closedOnNextTake,
            $"nonTransient={nonTransient} noExpiryNotif={noExpiryOnNotification} expiryOverlay={expiryOnOverlay} closedOnNextTake={closedOnNextTake}");

        // NotificationClosed signal: user clearing notification drops kept words from memory;
        // NotificationClosed arriving after user tapped "Show words" does NOT drop words from the open GTK card.
        bool shownForClear = await card.ShowWordsAsync(offer.Text, offer.Reason, offer.Card);
        int shownCountBeforeClear = gtkShownCount;
        notifier.SimulateClosed();
        bool wordsDroppedOnClear = shownForClear && !card.HasActiveNotification && !(await card.CopyWordsAsync());
        notifier.TapAction("late-token");
        bool tapIgnoredAfterClear = gtkShownCount == shownCountBeforeClear;

        // Now tap -> card opens -> NotificationClosed arrives -> words remain copyable on the open GTK card.
        gdkClipboard = null;
        await card.ShowWordsAsync(offer.Text, offer.Reason, offer.Card);
        notifier.TapAction("open-token");
        notifier.SimulateClosed();
        bool copyStillWorksAfterTapClose = await card.CopyWordsAsync() && gdkClipboard == "Fictional pure wayland words.";
        check("PF13 pure-Wayland GNOME: NotificationClosed drops kept words when cleared, but never wipes a tapped open card",
            wordsDroppedOnClear && tapIgnoredAfterClear && copyStillWorksAfterTapClose,
            $"dropped={wordsDroppedOnClear} tapIgnored={tapIgnoredAfterClear} copyAfterTap={copyStillWorksAfterTapClose}");

        // Quit (Dispose): CopyCardWindow disposes its notifier once (no double CloseAsync),
        // and DesktopNotificationBridge.Dispose closes its active notification once.
        using var quitNotifier = new FakeCopyCardNotifier(deliver: true);
        var quitCard = new UI.CopyCardWindow(
            tryShowX11Overlay: _ => false,
            showRequestedGtkCard: (_, _, _, _, _) => { },
            hideRequestedGtkCard: () => { },
            copyToClipboard: _ => Task.FromResult(false),
            copyFocusedToClipboard: _ => Task.FromResult(false),
            notifier: quitNotifier);
        await quitCard.ShowWordsAsync(offer.Text, offer.Reason, offer.Card);
        int quitCloseBefore = quitNotifier.CloseCalls;
        quitCard.Dispose();
        bool cardDisposedNotifierWithoutExtraClose = quitNotifier.Disposed && quitNotifier.CloseCalls == quitCloseBefore;

        int bridgeOpenedAfterDispose = 0;
        var quitBridge = new UI.DesktopNotificationBridge();
        quitBridge.OpenCardRequested += _ => bridgeOpenedAfterDispose++;
        quitBridge.RecordNotificationId(77);
        quitBridge.Dispose(); // calls CloseAsync() which clears active notification id before disconnecting
        quitBridge.HandleActionInvoked(77, "show-words"); // would still fire if Dispose skipped CloseAsync()
        check("PF13 pure-Wayland GNOME: quitting pFlow disposes notifier once without double close, and DesktopNotificationBridge.Dispose closes its notification",
            cardDisposedNotifierWithoutExtraClose && bridgeOpenedAfterDispose == 0,
            $"disposed={quitNotifier.Disposed} extraCloses={quitNotifier.CloseCalls - quitCloseBefore} afterDispose={bridgeOpenedAfterDispose}");

        // ActivationToken + NotificationClosed signal correlation in DesktopNotificationBridge:
        // a wrong-id token sent AFTER the right-id token must NEVER overwrite it, wrong-id token alone yields null,
        // consumed token is cleared, and NotificationClosed matches only the active id.
        using var bridge = new UI.DesktopNotificationBridge();
        var receivedTokens = new List<string?>();
        int closedSignals = 0;
        bridge.OpenCardRequested += token => receivedTokens.Add(token);
        bridge.NotificationClosed += () => closedSignals++;
        bridge.RecordNotificationId(42);
        bridge.HandleActivationToken(42, "gnome-xdg-token-77");
        bridge.HandleActivationToken(99, "wrong-id-token"); // sent AFTER right token: must NOT overwrite!
        bridge.HandleActionInvoked(99, "show-words");       // wrong id ignored
        bridge.HandleActionInvoked(42, "show-words");       // receives gnome-xdg-token-77 and clears it
        bridge.HandleActivationToken(99, "wrong-only");     // wrong id alone: must NOT be accepted!
        bridge.HandleActionInvoked(42, "default");          // receives null (wrong-only ignored, prior cleared)
        bridge.HandleNotificationClosed(99, 2);             // wrong id ignored
        int closedAfterWrong = closedSignals;
        bridge.HandleNotificationClosed(42, 2);             // active id fires NotificationClosed and clears active id
        bridge.HandleActionInvoked(42, "show-words");       // ignored after NotificationClosed cleared active id
        check("PF13 pure-Wayland GNOME: DesktopNotificationBridge rejects wrong-id ActivationToken (even sent last), clears after use, and handles NotificationClosed by id",
            receivedTokens.Count == 2 && receivedTokens[0] == "gnome-xdg-token-77" && receivedTokens[1] == null &&
            closedAfterWrong == 0 && closedSignals == 1,
            $"tokens=[{string.Join(",", receivedTokens.Select(t => t ?? "<null>"))}] closedWrong={closedAfterWrong} closed={closedSignals}");
    }

    static async Task TestRepeatedSentenceNotSeenBeforeSecondCopyLandsAsync(Action<string, bool, string?> check)
    {
        long nowMs = 10_000;
        var clip = new MockClipboardBackend();
        clip.Seed("User prior clipboard");
        using var paste = new GuardedPasteInserter(clip, clock: () => nowMs, autoTick: false);

        var win = new MutableWindowProvider(new ActiveWindowInfo("gedit", "gedit", "gedit", 900, 505));
        var a11y = new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(
            AtSpiRoles.Text, "gedit", caretText: new FieldState(0, 0, "gedit", "", 0, 0)));
        var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win, a11y, null, paste);
        var prefs = new Preferences { CopyDictationToClipboard = false };

        // Take 1: "Thanks." into empty box -> once field shows "Thanks. ", early put-back is allowed.
        await coord.BeginTakeAsync(CancellationToken.None);
        var r1 = await coord.FinishTakeAsync("Thanks.", prefs, CancellationToken.None);
        a11y.Current = TargetAccessibilitySnapshot.ConfirmedEditableText(
            AtSpiRoles.Text, "gedit", caretText: new FieldState(0, 0, "gedit", "Thanks. ", 8, 0));
        nowMs += 100;
        paste.TickPendingReturns();
        check("PF13: first take seen in previously empty field restores clipboard early",
            r1.Inserted && clip.CurrentText() == "User prior clipboard",
            $"inserted={r1.Inserted} clip='{clip.CurrentText()}'");

        // Take 2: "Thanks." again while field STILL only holds the first "Thanks. " (paste hasn't landed yet!).
        await coord.BeginTakeAsync(CancellationToken.None);
        var r2 = await coord.FinishTakeAsync("Thanks.", prefs, CancellationToken.None);
        nowMs += 100;
        paste.TickPendingReturns();
        bool heldAt100Ms = clip.CurrentText() != "User prior clipboard";
        nowMs += 1899; // 1999 ms total since Take 2
        paste.TickPendingReturns();
        bool heldAt1999Ms = clip.CurrentText() != "User prior clipboard";
        check("PF13: repeated sentence already left of caret NEVER triggers early put-back before 2.0 s",
            r2.Inserted && heldAt100Ms && heldAt1999Ms,
            $"held100={heldAt100Ms} held1999={heldAt1999Ms} clip='{clip.CurrentText()}'");

        // Now second copy actually lands in the field -> early put-back succeeds!
        a11y.Current = TargetAccessibilitySnapshot.ConfirmedEditableText(
            AtSpiRoles.Text, "gedit", caretText: new FieldState(0, 0, "gedit", "Thanks. Thanks. ", 16, 0));
        paste.TickPendingReturns();
        check("PF13: once second copy of repeated sentence lands, put-back restores prior clipboard",
            clip.CurrentText() == "User prior clipboard",
            $"clip='{clip.CurrentText()}'");

        // Unreadable before paste -> timer alone decides even if post-paste read contains the text.
        a11y.Current = TargetAccessibilitySnapshot.Unavailable("no-caret");
        await coord.BeginTakeAsync(CancellationToken.None);
        var r3 = await coord.FinishTakeAsync("Another.", prefs, CancellationToken.None);
        a11y.Current = TargetAccessibilitySnapshot.ConfirmedEditableText(
            AtSpiRoles.Text, "gedit", caretText: new FieldState(0, 0, "gedit", "Another. ", 9, 0));
        nowMs += 1999;
        paste.TickPendingReturns();
        bool unreadableWaited = clip.CurrentText() != "User prior clipboard";
        nowMs += 1;
        paste.TickPendingReturns();
        check("PF13: unreadable pre-paste field lets the 2.0 s timer decide even if post-paste read has text",
            r3.Inserted && unreadableWaited && clip.CurrentText() == "User prior clipboard",
            $"waited={unreadableWaited} clip='{clip.CurrentText()}'");

        // ATK/AT-SPI2 embedded-object placeholders (U+FFFC):
        // - Far from the caret ("See \uFFFC and" with caret at end) -> usable, gives a leading space before next take.
        // - Adjacent to caret or all-placeholder+whitespace -> unreadable (null).
        var inlineLinkField = DBusAtSpiTransport.BuildCaretFieldState("/obj", "See \uFFFC and", 9);
        var inlinePrepared = InsertionSpacing.PrepareForDelivery("thanks.", null, inlineLinkField, null, BeforeCaret.Unknown, SpacingFactMode.Unwatched);
        check("PF13: U+FFFC far from caret stays usable and adds space before next take; adjacent or all-placeholder U+FFFC is unreadable",
            inlineLinkField != null &&
            inlinePrepared.Text == " thanks." &&
            DBusAtSpiTransport.BuildCaretFieldState("/obj", "\uFFFC\uFFFC\uFFFC\uFFFC", 4) == null &&
            DBusAtSpiTransport.BuildCaretFieldState("/obj", " \uFFFC  ", 4) == null &&
            DBusAtSpiTransport.BuildCaretFieldState("/obj", "hi\uFFFC", 3) == null &&
            DBusAtSpiTransport.BuildCaretFieldState("/obj", "hi\uFFFCx", 2) == null &&
            DBusAtSpiTransport.BuildCaretFieldState("/obj", "", 0)?.Text == "" &&
            DBusAtSpiTransport.BuildCaretFieldState("/obj", "Hello.", 6)?.Text == "Hello.",
            $"inlineField={(inlineLinkField != null)} prepared='{inlinePrepared.Text}'");
    }

    sealed class DelayedA11yProbe(int delayMs, TargetAccessibilitySnapshot snap) : IAtSpiTargetProbe
    {
        public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = 300)
        {
            Thread.Sleep(delayMs);
            return snap;
        }
        public void Dispose() { }
    }

    sealed class TimedAudioSource(TaskCompletionSource<long> openedAt) : IAudioCaptureSource
    {
        volatile bool capturing;
        long cancelAt;
        public bool IsCapturing => capturing;
        public long StopDelayMs { get; private set; }

        public async Task<float[]> CaptureAsync(string? sourceDevice, Action<float>? onRms, Action<float[]>? onChunk, CancellationToken cancel)
        {
            capturing = true;
            openedAt.TrySetResult(Environment.TickCount64);
            // Emit first-50 ms marker samples immediately on open plus enough audio (>=300 ms) for valid holds.
            var samples = new List<float>();
            var early = new float[800];
            Array.Fill(early, 0.42f);
            samples.AddRange(early);
            onChunk?.Invoke(early);
            var body = new float[5600];
            Array.Fill(body, 0.2f);
            samples.AddRange(body);
            using var reg = cancel.Register(() => cancelAt = Environment.TickCount64);
            try {
                await Task.Delay(Timeout.Infinite, cancel);
            } catch (OperationCanceledException) {
            } finally {
                capturing = false;
                StopDelayMs = cancelAt > 0 ? Environment.TickCount64 - cancelAt : 0;
            }
            return samples.ToArray();
        }
    }

    static async Task TestZeroWritesWhileTalkingAndSlowWindowSurvivalAsync(Action<string, bool, string?> check)
    {
        // Live recognizer must never write to app and must survive slow/failing windows without stopping.
        int calls = 0;
        var seenUpdates = new List<string>();
        var keySource = new MockKeySource();
        using var trigger = new LinuxKeyTrigger(keySource);
        var clip = new MockClipboardBackend();
        using var paste = new GuardedPasteInserter(clip, autoTick: false);
        var win = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
        var a11y = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("missing"));
        var ime = new MockImeBridge();
        var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win, a11y, ime, paste);
        var prefs = new Preferences { LiveTextMode = LiveTextModes.Show, Sounds = false };

        var audioGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loop = new LinuxDictationLoop(
            trigger,
            new StreamingAudioSource(audioGate.Task),
            (_, _, _) => Task.FromResult(new DictationResult("Final words.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 15)),
            coord,
            prefs,
            liveRecognizerFunc: (req, _, _, _) => {
                calls++;
                if (calls <= 2) {
                    // Simulate slow/failed windows: live words must NOT stop for the take.
                    return Task.FromResult(new LiveWorkerProtocol.Response(req.Session, req.Sequence, null, "slow-timeout", 4000));
                }
                return Task.FromResult(new LiveWorkerProtocol.Response(
                    req.Session, req.Sequence, [new WhisperWindowSegment(0, 1000, "live preview phrase", 0.0)], null, 20));
            });

        loop.LiveTextUpdated += text => seenUpdates.Add(text);
        var finished = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.TakeFinished += o => finished.TrySetResult(o);

        keySource.Press(1000);
        // Wait for live windows to run while talking.
        var waitLive = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < waitLive && seenUpdates.Count == 0) await Task.Delay(50);

        int pastesWhileTalking = clip.PasteCalls;
        int imeCommitsWhileTalking = ime.CommitCount;
        int imeBeginsWhileTalking = ime.BeginCount;

        keySource.Release(2500);
        audioGate.TrySetResult(true);
        var outcome = await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));

        check("PF13: zero writes to app while talking (0 pastes, 0 IME calls on Hyprland)",
            pastesWhileTalking == 0 && imeCommitsWhileTalking == 0 && imeBeginsWhileTalking == 0,
            $"pastes={pastesWhileTalking} imeCommits={imeCommitsWhileTalking} imeBegins={imeBeginsWhileTalking}");
        check("PF13: live words survive slow/failed windows and show in preview",
            calls >= 3 && seenUpdates.Count >= 1 && seenUpdates[^1].Contains("live preview phrase", StringComparison.Ordinal),
            $"calls={calls} updates={seenUpdates.Count}");
        check("PF13: single paste dispatched only on release",
            outcome.Inserted && clip.PasteCalls == 1 && ime.CommitCount == 0,
            $"inserted={outcome.Inserted} pastes={clip.PasteCalls} ime={ime.CommitCount}");
    }

    static async Task TestSingleDispatchAndNoFallbackAsync(Action<string, bool, string?> check)
    {
        // Hyprland paste failure sends Ctrl+V at most once and never retries or falls back to IME.
        var clip = new MockClipboardBackend { FailSendCtrlV = true };
        clip.Seed("Prior clip");
        using var paste = new GuardedPasteInserter(clip, autoTick: false);
        var ime = new MockImeBridge();
        var win = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
        var a11y = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none"));
        var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win, a11y, ime, paste);
        var prefs = new Preferences();

        check("PF13: Hyprland key-down succeeds", await coord.BeginTakeAsync(CancellationToken.None), null);
        var res = await coord.FinishTakeAsync("Fictional single dispatch.", prefs, CancellationToken.None);
        check("PF13: failed Ctrl+V dispatches at most once, never retries, never touches IME, puts words on clipboard",
            !res.Inserted && res.Refusal == DeliveryRefusal.KeysBlocked &&
            res.CopyCard?.Card == DeliveryCard.ClipboardPaste &&
            clip.PasteCalls == 1 && ime.BeginCount == 0 && ime.CommitCount == 0 &&
            clip.CurrentText() == "Fictional single dispatch.",
            $"pastes={clip.PasteCalls} ime={ime.CommitCount} clip={clip.CurrentText()}");

        // GNOME commit failure commits at most once and never retries or falls back to paste.
        var clipGnome = new MockClipboardBackend();
        using var pasteGnome = new GuardedPasteInserter(clipGnome, autoTick: false);
        var failingIme = new MockImeBridge { CommitResult = new ImeAck(false, "timeout") };
        var gnomeCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new MutableWindowProvider(null),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            failingIme,
            pasteGnome,
            copySecretToClipboard: (t, _) => { clipGnome.Seed(t); return Task.FromResult(true); });

        check("PF13: GNOME key-down binds IBus take once", await gnomeCoord.BeginTakeAsync(CancellationToken.None), null);
        var gnomeRes = await gnomeCoord.FinishTakeAsync("Fictional gnome take.", prefs, CancellationToken.None);
        check("PF13: GNOME failed commit dispatches once, never retries, never pastes",
            !gnomeRes.Inserted && failingIme.BeginCount == 1 && failingIme.CommitCount == 1 && clipGnome.PasteCalls == 0,
            $"begins={failingIme.BeginCount} commits={failingIme.CommitCount} pastes={clipGnome.PasteCalls}");
    }

    static async Task TestFocusChangeAtoBRefusesAndNeverRebeginsAsync(Action<string, bool, string?> check)
    {
        // 1. Hyprland: A -> B app switch mid-take refuses with FocusChanged (ClipboardPaste), 0 pastes.
        var clip1 = new MockClipboardBackend();
        clip1.Seed("Prior A");
        using var paste1 = new GuardedPasteInserter(clip1, autoTick: false);
        var win1 = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
        var a11y1 = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none"));
        var coord1 = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win1, a11y1, null, paste1);

        await coord1.BeginTakeAsync(CancellationToken.None);
        win1.Current = new ActiveWindowInfo("gedit", "gedit", "gedit", 600, 2002);
        var res1 = await coord1.FinishTakeAsync("Fictional focus switch.", new Preferences(), CancellationToken.None);
        check("PF13: Hyprland A->B app switch refuses FocusChanged with words on clipboard and 0 pastes",
            !res1.Inserted && res1.Refusal == DeliveryRefusal.FocusChanged &&
            res1.CopyCard?.Card == DeliveryCard.ClipboardPaste &&
            clip1.PasteCalls == 0 && clip1.CurrentText() == "Fictional focus switch.",
            $"refusal={res1.Refusal} pastes={clip1.PasteCalls} clip={clip1.CurrentText()}");

        // 1b. Hyprland: when window identity cannot be read (WindowId == 0), app change alone still refuses FocusChanged!
        var clip1b = new MockClipboardBackend();
        using var paste1b = new GuardedPasteInserter(clip1b, autoTick: false);
        var win1b = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, WindowId: 0));
        var coord1b = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win1b, a11y1, null, paste1b);
        await coord1b.BeginTakeAsync(CancellationToken.None);
        win1b.Current = new ActiveWindowInfo("gedit", "gedit", "gedit", 600, WindowId: 0);
        var res1b = await coord1b.FinishTakeAsync("Fictional app-only switch.", new Preferences(), CancellationToken.None);
        check("PF13: when window identity is unreadable, app change alone refuses FocusChanged",
            !res1b.Inserted && res1b.Refusal == DeliveryRefusal.FocusChanged && clip1b.PasteCalls == 0,
            $"refusal={res1b.Refusal} pastes={clip1b.PasteCalls}");

        // 2. Hyprland: same app, different top-level window (WindowId 1001 -> 1002) refuses FocusChanged!
        var clip2 = new MockClipboardBackend();
        using var paste2 = new GuardedPasteInserter(clip2, autoTick: false);
        var win2 = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
        var coord2 = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win2, a11y1, null, paste2);
        await coord2.BeginTakeAsync(CancellationToken.None);
        win2.Current = new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1002);
        var res2 = await coord2.FinishTakeAsync("Fictional window switch.", new Preferences(), CancellationToken.None);
        check("PF13: same app different top-level window refuses FocusChanged",
            !res2.Inserted && res2.Refusal == DeliveryRefusal.FocusChanged && clip2.PasteCalls == 0,
            $"refusal={res2.Refusal} pastes={clip2.PasteCalls}");

        // 3. Hyprland: window switches right before Ctrl+V (during clipboard install) -> pre-key recheck blocks Ctrl+V!
        var win3 = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
        var clip3 = new MockClipboardBackend {
            OnAfterSetSecret = () => win3.Current = new ActiveWindowInfo("gedit", "gedit", "gedit", 600, 2002),
        };
        clip3.Seed("Before race");
        using var paste3 = new GuardedPasteInserter(clip3, autoTick: false);
        var coord3 = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win3, a11y1, null, paste3);
        await coord3.BeginTakeAsync(CancellationToken.None);
        var res3 = await coord3.FinishTakeAsync("Fictional race switch.", new Preferences(), CancellationToken.None);
        check("PF13: window switch right before Ctrl+V is caught by pre-key recheck (0 pastes)",
            !res3.Inserted && res3.Refusal == DeliveryRefusal.FocusChanged &&
            res3.CopyCard?.Card == DeliveryCard.ClipboardPaste && clip3.PasteCalls == 0 &&
            clip3.CurrentText() == "Fictional race switch.",
            $"refusal={res3.Refusal} pastes={clip3.PasteCalls} clip={clip3.CurrentText()}");

        // 4. GNOME Wayland: A -> B focus change mid-take invalidates IBus take -> refuses and NEVER re-begins!
        var gnomeIme = new MockImeBridge();
        string? gnomeClipboard = null;
        var gnomeCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new MutableWindowProvider(null),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            gnomeIme,
            pasteInserter: null,
            copySecretToClipboard: (t, _) => { gnomeClipboard = t; return Task.FromResult(true); });
        await gnomeCoord.BeginTakeAsync(CancellationToken.None);
        // Simulate IBus focus moving from A to B: active take cleared & focus generation bumped.
        gnomeIme.SimulateFocusMove();
        var gnomeRes = await gnomeCoord.FinishTakeAsync("Fictional gnome switch.", new Preferences(), CancellationToken.None);
        check("PF13: GNOME A->B focus move refuses FocusChanged, never re-begins, 0 commits",
            !gnomeRes.Inserted && gnomeRes.Refusal == DeliveryRefusal.FocusChanged &&
            gnomeRes.CopyCard?.Card == DeliveryCard.ClipboardPaste &&
            gnomeIme.BeginCount == 1 && gnomeIme.CommitCount == 0 &&
            gnomeClipboard == "Fictional gnome switch.",
            $"refusal={gnomeRes.Refusal} begins={gnomeIme.BeginCount} commits={gnomeIme.CommitCount} clip={gnomeClipboard}");

        // 5. GNOME Wayland (same-window tolerance side A): AT-SPI positively identifies the same window at BOTH
        //    key-down and paste time with no top-level window activation change -> mid-take blur/refocus commits
        //    cleanly and preserves spacing.
        var resetIme = new MockImeBridge();
        var sameWinA11y = new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "chromium", senderPid: 700));
        var originalWindow = new WindowActivation(":1.1", "/window/1", 1);
        sameWinA11y.Current = sameWinA11y.Current with { Activation = originalWindow };
        var resetCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new MutableWindowProvider(null),
            sameWinA11y,
            resetIme,
            pasteInserter: null);
        await resetCoord.BeginTakeAsync(CancellationToken.None);
        var firstResetTake = await resetCoord.FinishTakeAsync("first phrase", new Preferences(), CancellationToken.None);
        await resetCoord.BeginTakeAsync(CancellationToken.None);
        // Same window explicitly reactivated after the blur.
        resetIme.SimulateSameWindowReset();
        sameWinA11y.Current = sameWinA11y.Current with { Activation = originalWindow with { Order = 3 } };
        var resetRes = await resetCoord.FinishTakeAsync("fictional reset survived", new Preferences(), CancellationToken.None);
        string? resetCommitted = resetIme.LastCommitted;
        await resetCoord.BeginTakeAsync(CancellationToken.None);
        var followUpRes = await resetCoord.FinishTakeAsync("third phrase", new Preferences(), CancellationToken.None);
        check("PF13: GNOME same-window reset commits and preserves spacing when AT-SPI positively proves same window",
            firstResetTake.Inserted && resetRes.Inserted && followUpRes.Inserted &&
            resetIme.BeginCount == 3 && resetIme.CommitCount == 3 &&
            resetCommitted == " fictional reset survived" &&
            resetIme.LastCommitted == " third phrase" &&
            resetRes.SpacingLog != null && resetRes.SpacingLog.Contains("fact=Gap", StringComparison.Ordinal),
            $"first={firstResetTake.Inserted} reset={resetRes.Inserted} follow={followUpRes.Inserted} log='{resetRes.SpacingLog}' resetCommitted='{resetCommitted}' last='{resetIme.LastCommitted}'");

        foreach (var observed in new WindowActivation?[] {
            null, originalWindow, originalWindow with { Order = 2 },
            originalWindow with { Order = 3, Path = "/window/2" },
            originalWindow with { Order = 3, Sender = ":1.2" }
        }) {
            sameWinA11y.Current = sameWinA11y.Current with { Activation = originalWindow };
            await resetCoord.BeginTakeAsync(CancellationToken.None);
            resetIme.SimulateSameWindowReset();
            sameWinA11y.Current = sameWinA11y.Current with { Activation = observed };
            var denied = await resetCoord.FinishTakeAsync("Fictional return.", new Preferences(), CancellationToken.None);
            check("GNOME same PID without fresh matching window activation refuses",
                !denied.Inserted && denied.Refusal == DeliveryRefusal.FocusChanged &&
                resetIme.CommitCount == 3 && denied.CopyCard?.Text == "Fictional return.", null);
        }

        // 5b. GNOME Wayland (strict side B — Wine/XIM or missing AT-SPI at key-down OR release):
        //     missing AT-SPI identity NEVER allows same-window tolerance across an IBus focus/engine change.
        {
            // B1: No AT-SPI at key-down or release (e.g. Wine/XIM A -> Wine/XIM B), IBus focusGen bumps -> refuses FocusChanged!
            var ximIme = new MockImeBridge();
            var ximCoord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new MutableWindowProvider(null),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("wine-no-a11y")),
                ximIme,
                pasteInserter: null,
                copySecretToClipboard: (_, _) => Task.FromResult(true));
            await ximCoord.BeginTakeAsync(CancellationToken.None);
            ximIme.SimulateSameWindowReset();
            var ximRes = await ximCoord.FinishTakeAsync("Wine switch refused.", new Preferences(), CancellationToken.None);

            // B2: AT-SPI missing at key-down, appears at release after IBus focusGen bump -> still refuses FocusChanged!
            var appearIme = new MockImeBridge();
            var appearA11y = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none"));
            var appearCoord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new MutableWindowProvider(null),
                appearA11y,
                appearIme,
                pasteInserter: null,
                copySecretToClipboard: (_, _) => Task.FromResult(true));
            await appearCoord.BeginTakeAsync(CancellationToken.None);
            appearA11y.Current = TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "chromium", senderPid: 700);
            appearIme.SimulateSameWindowReset();
            var appearRes = await appearCoord.FinishTakeAsync("Missing key-down a11y refused.", new Preferences(), CancellationToken.None);

            // B3: AT-SPI present at key-down, missing at release after IBus focusGen bump -> still refuses FocusChanged!
            var dropIme = new MockImeBridge();
            var dropA11y = new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "chromium", senderPid: 700));
            var dropCoord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new MutableWindowProvider(null),
                dropA11y,
                dropIme,
                pasteInserter: null,
                copySecretToClipboard: (_, _) => Task.FromResult(true));
            await dropCoord.BeginTakeAsync(CancellationToken.None);
            dropA11y.Current = TargetAccessibilitySnapshot.Unavailable("missing-at-release");
            dropIme.SimulateSameWindowReset();
            var dropRes = await dropCoord.FinishTakeAsync("Missing release a11y refused.", new Preferences(), CancellationToken.None);

            // B4: Normal take in Wine/XIM (no AT-SPI, NO mid-take focus change) still goes ahead!
            var wineOkIme = new MockImeBridge();
            var wineOkCoord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new MutableWindowProvider(null),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("wine-no-a11y")),
                wineOkIme,
                pasteInserter: null);
            await wineOkCoord.BeginTakeAsync(CancellationToken.None);
            var wineOkRes = await wineOkCoord.FinishTakeAsync("Steady Wine take.", new Preferences(), CancellationToken.None);

            check("PF13: GNOME IBus focus/engine change refuses FocusChanged whenever AT-SPI lacks positive identity (missing read never allows)",
                !ximRes.Inserted && ximRes.Refusal == DeliveryRefusal.FocusChanged && ximIme.CommitCount == 0 && !ximIme.HasActiveTake &&
                !appearRes.Inserted && appearRes.Refusal == DeliveryRefusal.FocusChanged && appearIme.CommitCount == 0 &&
                !dropRes.Inserted && dropRes.Refusal == DeliveryRefusal.FocusChanged && dropIme.CommitCount == 0 &&
                wineOkRes.Inserted && wineOkIme.CommitCount == 1,
                $"xim={ximRes.Refusal} appear={appearRes.Refusal} drop={dropRes.Refusal} wineOk={wineOkRes.Inserted}");
        }

        // 6. GNOME Wayland: different app/window in front at release refuses FocusChanged even if IBus take is alive!
        var switchIme = new MockImeBridge();
        var switchA11y = new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "chromium", senderPid: 700));
        var switchCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new MutableWindowProvider(null),
            switchA11y,
            switchIme,
            pasteInserter: null,
            copySecretToClipboard: (_, _) => Task.FromResult(true));
        await switchCoord.BeginTakeAsync(CancellationToken.None);
        switchA11y.Current = TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "firefox", senderPid: 800);
        switchIme.SimulateSameWindowReset();
        var switchRes = await switchCoord.FinishTakeAsync("Fictional window changed.", new Preferences(), CancellationToken.None);
        check("PF13: GNOME window change A->B refuses FocusChanged and cancels IBus take",
            !switchRes.Inserted && switchRes.Refusal == DeliveryRefusal.FocusChanged &&
            switchIme.BeginCount == 1 && switchIme.CommitCount == 0 && !switchIme.HasActiveTake,
            $"refusal={switchRes.Refusal} commits={switchIme.CommitCount} active={switchIme.HasActiveTake}");

        // 6b. GNOME Wayland: top-level AT-SPI window:activate/deactivate mid-take refuses FocusChanged even when
        //     key-down AT-SPI was Unavailable (e.g. window A was already focused before pFlow started)!
        var winActIme = new MockImeBridge();
        var winActA11y = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("already-focused-before-start"));
        var winActCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new MutableWindowProvider(null),
            winActA11y,
            winActIme,
            pasteInserter: null,
            copySecretToClipboard: (_, _) => Task.FromResult(true));
        await winActCoord.BeginTakeAsync(CancellationToken.None);
        winActA11y.WindowActivationGeneration++;
        winActA11y.Current = TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "gboxb", senderPid: 901);
        winActIme.SimulateSameWindowReset();
        var winActRes = await winActCoord.FinishTakeAsync("Fictional new window opened.", new Preferences(), CancellationToken.None);
        check("PF13: GNOME mid-take window activation refuses FocusChanged even when key-down AT-SPI was Unavailable",
            !winActRes.Inserted && winActRes.Refusal == DeliveryRefusal.FocusChanged &&
            winActIme.BeginCount == 1 && winActIme.CommitCount == 0 && !winActIme.HasActiveTake,
            $"refusal={winActRes.Refusal} commits={winActIme.CommitCount} active={winActIme.HasActiveTake}");
    }

    internal static async Task TestTerminalPasteAsync(Action<string, bool, string?> check)
    {
        var prefs = new Preferences { CopyDictationToClipboard = false };
        const string words = "Silver clouds.\n\nYellow garden.\r\n\n";
        const string line = "Silver clouds.  Yellow garden.  ";
        {
            var backend = new MockClipboardBackend { Dispatch = PasteDispatch.KeyboardLost };
            backend.Seed("Original");
            long now = 0;
            using var sender = new GuardedPasteInserter(backend, clock: () => now, autoTick: false);
            await sender.PasteAsync(words, words, false, default);
            backend.ExternalUserCopy("Newer");
            now = 4000;
            sender.TickPendingReturns();
            check("keyboard loss preserves a newer copy", backend.CurrentText() == "Newer", null);
        }
        {
            var backend = new MockClipboardBackend { Dispatch = PasteDispatch.NoKeyboard };
            backend.Seed("Original");
            using var sender = new GuardedPasteInserter(backend, autoTick: false);
            var refused = await sender.PasteAsync(words, " " + words, true, default);
            check("No keyboard keeps the unpadded copy after a previous take",
                !refused.Inserted && backend.CurrentText() == words, null);
        }
        foreach (var dispatch in new[] { PasteDispatch.Sent, PasteDispatch.KeyboardLost })
        foreach (bool newer in new[] { false, true }) {
            long now = 0;
            var backend = new MockClipboardBackend { Dispatch = dispatch };
            backend.Seed("Original");
            using var sender = new GuardedPasteInserter(backend, clock: () => now, autoTick: false);
            await sender.PasteAsync(words, " " + words, true, default);
            bool paddedDuringPaste = backend.CurrentText() == " " + words;
            if (newer) backend.ExternalUserCopy("Newer");
            now = 4000;
            sender.TickPendingReturns();
            check($"{dispatch} removes paste padding without replacing a newer copy (newer={newer})",
                paddedDuringPaste && backend.CurrentText() == (newer ? "Newer" : words), null);
        }
        foreach (var dispatch in new[] { PasteDispatch.NoKeyboard, PasteDispatch.KeyboardLost })
        foreach (bool saved in new[] { false, true })
        foreach (bool copy in new[] { false, true })
        foreach (string app in new[] { "foot", "gedit" }) {
            var dir = Directory.CreateTempSubdirectory();
            try {
                var store = new StateStore(dir.FullName);
                long now = 0;
                var clip = new MockClipboardBackend { Dispatch = dispatch };
                clip.Seed("Original");
                var log = TroubleshootingLog.Start(dir.FullName, true, new DiagnosticRecorder());
                using var paste = new GuardedPasteInserter(clip, clock: () => now, log: log, autoTick: false);
                var window = new MutableWindowProvider(new ActiveWindowInfo(app, app, app, 601, 1002));
                CopyCardOffer? offer = null;
                var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, window,
                    new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("missing")), null, paste, store, x => offer = x,
                    runHistoryWrite: write => Task.FromResult(saved && write()));
                await coord.BeginTakeAsync(default);
                var outcome = await coord.FinishTakeAsync(words, new Preferences { CopyDictationToClipboard = copy }, default);
                bool lost = dispatch == PasteDispatch.KeyboardLost;
                string why = lost ? "Check whether your words are there before you paste." : "No keyboard is connected, so pFlow couldn't paste.";
                string text = app == "foot" ? line : words;
                string name = $"{dispatch} {app} Copy={copy} Saved={saved}";
                check(name + " keeps words without claiming insertion", !outcome.Inserted && offer?.Text == text &&
                    offer.Reason == (lost ? "Check the field" : why) && store.History.Count == (saved ? 1 : 0) &&
                    (!saved || (store.History.Single().Text == words &&
                    LinuxHistoryFormatting.Status(store.History.Single().InsertionStatus) == (lost ? "Check the field" : "Kept"))), null);
                if (offer == null) continue;
                check(name + " offers no paste shortcut after Copy", offer.AfterCopy == (app == "foot" ? "" : null), null);
                var lines = CopyCardWindow.CardLines(offer.Reason, offer.Card, offer.AfterCopy != null, offer.Saved);
                string hint = saved ? "Saved in History" : "Kept until pFlow quits (History can't be saved now)";
                check(name + " card", offer.Saved == saved &&
                    lines == (lost ? "Check the field" : InsertionPrompt.Title, why, hint), null);
                string message = lost ? "uncertain: keyboard lost" : "refused: no keyboard";
                string route = app == "foot" ? "terminal" : "ordinary";
                string[] entries = File.Exists(Path.Combine(log.Folder, TroubleshootingLog.FileName))
                    ? File.ReadAllLines(Path.Combine(log.Folder, TroubleshootingLog.FileName)) : [];
                check(name + " logs one word-free outcome", entries.Length == 1 &&
                    entries[0].EndsWith($" guarded paste {message} route={route}", StringComparison.Ordinal), null);
                check(name + " clipboard at return", clip.CurrentText() == (lost || copy ? text : "Original"), null);
                clip.Dispatch = PasteDispatch.Sent;
                window.Current = new ActiveWindowInfo("other", "other", "other", 602, 1003);
                now = 4000;
                paste.TickPendingReturns();
                check(name + " never sends late into another window", clip.PasteCalls == 1 && clip.CurrentText() == (copy ? text : "Original"), null);
            } finally { dir.Delete(true); }
        }
        foreach (bool copy in new[] { false, true })
        foreach (string app in new[] { "foot", "remote-viewer" }) {
            var clip = new MockClipboardBackend();
            clip.Seed("Original");
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var probe = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("missing"));
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo(app, app, app, 601, 1002)), probe, null, paste);
            await coord.BeginTakeAsync(default);
            if (app == "foot") probe.Current = new TargetAccessibilitySnapshot(true, false, AtSpiRoles.PasswordText, true, false, true, false, null, app);
            var refused = await coord.FinishTakeAsync(words, new Preferences { CopyDictationToClipboard = copy }, default);
            check($"Refusal clipboard {app} Copy={copy}", !refused.Inserted && clip.PasteCalls == 0 &&
                refused.Refusal == (app == "foot" ? DeliveryRefusal.Password : DeliveryRefusal.TerminalOrRemote) &&
                clip.CurrentText() == (!copy ? "Original" : app == "foot" ? line : words), null);
        }
        foreach (var target in new[] { "foot", "xterm", "remote-viewer", "late foot", "late remote", "foot to remote" }) {
            long now = 0;
            var clip = new MockClipboardBackend();
            clip.Seed("Original");
            using var paste = new GuardedPasteInserter(clip, clock: () => now, autoTick: false);
            static ActiveWindowInfo Window(string name, long id) => new(name, name, name, 601, id);
            string start = target.StartsWith("late") ? "gedit" : target == "foot to remote" ? "foot" : target;
            var window = new MutableWindowProvider(Window(start, 1002));
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, window,
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("missing")), null, paste);
            await coord.BeginTakeAsync(default);
            if (start != target) clip.OnAfterSetSecret = () => window.Current = Window(target == "late foot" ? "foot" : "remote-viewer", 1003);
            var result = await coord.FinishTakeAsync(words, new Preferences { CopyDictationToClipboard = true }, default);
            now = 4000;
            paste.TickPendingReturns();
            string expected = target.Contains("remote") ? words : line;
            check($"Copy on keeps the right clipboard after {target}", clip.CurrentText() == expected &&
                (target == "foot" ? result.Inserted && clip.PasteCalls == 1 : !result.Inserted &&
                    result.CopyCard?.Text == expected && clip.PasteCalls == 0), null);
        }
        foreach (var (status, reason) in new[] { (Delivery.PasswordStatus, "Dictation is off in password fields."),
            ("Focus changed. Your text is in History.", "Focus changed.") }) {
            var card = UI.CopyCardWindow.CardLines(status, DeliveryCard.CopyOnly, true, false);
            check("Unsaved terminal card " + reason, card.Reason == reason &&
                card.Hint == "Kept until pFlow quits (History can't be saved now)", null);
        }
        {
            long now = 0;
            var clip = new MockClipboardBackend();
            clip.Seed("Original");
            using var paste = new GuardedPasteInserter(clip, clock: () => now, autoTick: false);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo("foot", "foot", "foot", 601, 1002)),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("missing")), null, paste);
            await coord.BeginTakeAsync(default);
            await coord.FinishTakeAsync("One line.", prefs, default);
            now = 1999; paste.TickPendingReturns();
            bool held = clip.CurrentText() == "One line.";
            now = 2000; paste.TickPendingReturns();
            check("Single-line terminal restores at two seconds", held && clip.CurrentText() == "Original", null);
        }
        foreach (var session in new[] { LinuxSessionKind.HyprlandWlroots, LinuxSessionKind.X11 }) {
            foreach (var app in new[] { "foot", "footclient", "kitty", "Alacritty", "ghostty", "com.mitchellh.ghostty" }) {
                if (session == LinuxSessionKind.X11 && app.StartsWith("foot")) continue;
                long now = 0;
                var clip = new MockClipboardBackend();
                clip.Seed("Original");
                using var paste = new GuardedPasteInserter(clip, clock: () => now, autoTick: false);
                var window = new MutableWindowProvider(new ActiveWindowInfo(app, app, app, 601, 1002));
                var coord = new LinuxInsertionCoordinator(session, window, new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("missing")), null, paste);
                await coord.BeginTakeAsync(CancellationToken.None);
                var result = await coord.FinishTakeAsync(words, prefs, CancellationToken.None);
                now = 2999;
                paste.TickPendingReturns();
                check($"{session} {app} keeps one line until the terminal read deadline",
                    clip.CurrentText() == "Silver clouds.  Yellow garden.  ", null);
                now = 3000;
                paste.TickPendingReturns();
                check($"{session} {app} pastes one line once with Shift, no trailing Enter, then restores",
                    result.Inserted && clip.TerminalShortcut && clip.PasteCalls == 1 &&
                    clip.LastPastedText == "Silver clouds.  Yellow garden.  " && clip.CurrentText() == "Original", result.CopyCard?.Reason);
            }
        }

        foreach (var app in new[] { "xterm", "remote-viewer", "foot" }) {
            var window = new ActiveWindowInfo(app, app, app, 601, app == "foot" ? 0 : 1002);
            check($"terminal exception requires a known compatible window ({app})",
                !LinuxTargetGuard.SupportsTerminalPaste(LinuxSessionKind.HyprlandWlroots, window), null);
        }
        var knownFoot = new ActiveWindowInfo("foot", "foot", "foot", 601, 1002);
        check("Foot needs the Wayland helper", !LinuxTargetGuard.SupportsTerminalPaste(LinuxSessionKind.X11, knownFoot) &&
            !LinuxTargetGuard.SupportsTerminalPaste(LinuxSessionKind.GnomeWayland, knownFoot), null);

        var failedCheck = new MockClipboardBackend();
        failedCheck.Seed("Original");
        using (var paste = new GuardedPasteInserter(failedCheck, autoTick: false)) {
            var result = await paste.PasteAsync(words, words.TrimEnd(), false, CancellationToken.None,
                verifyBeforeKey: () => throw new IOException(), terminal: true);
            check("terminal shortcut requires a successful last check", !result.Inserted && failedCheck.PasteCalls == 0 &&
                failedCheck.CurrentText() == "Original", null);
        }

        foreach (var reason in new[] { "switch", "late switch", "password", "missing", "send", "remote", "web" }) {
            var clip = new MockClipboardBackend { FailSendCtrlV = reason == "send" };
            clip.Seed("Original");
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var foot = new ActiveWindowInfo("foot", "foot", "foot", 601, 1002);
            var window = new MutableWindowProvider(foot);
            var probe = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("missing"));
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, window, probe, null, paste);
            await coord.BeginTakeAsync(CancellationToken.None);
            switch (reason) {
                case "switch": window.Current = foot with { WindowId = 1003 }; break;
                case "late switch": clip.OnAfterSetSecret = () => window.Current = foot with { Pid = 602 }; break;
                case "missing": window.Current = null; break;
                case "password": clip.OnAfterSetSecret = () => probe.Current =
                    TargetAccessibilitySnapshot.ConfirmedEditableText() with { IsPassword = true }; break;
                case "web": probe.Current = TargetAccessibilitySnapshot.ConfirmedEditableText() with { ElementClass = "xterm-helper-textarea" }; break;
                case "remote": window.Current = foot with { WindowClass = "TscShellContainerClass" }; break;
            }
            var result = await coord.FinishTakeAsync(words, prefs, CancellationToken.None);
            check($"terminal {reason} keeps the right card without a retry", !result.Inserted &&
                result.CopyCard is { Card: DeliveryCard.CopyOnly } && result.CopyCard.Text == (reason == "remote" ? words : line) && clip.CurrentText() == "Original" &&
                clip.PasteCalls == (reason == "send" ? 1 : 0), result.Refusal?.ToString());
            string expectedHint = reason is "password" or "send" or "remote" ? "" :
                "Check the prompt first. To paste, press Ctrl+Shift+V.";
            var offer = result.CopyCard!;
            var lines = UI.CopyCardWindow.CardLines(offer.Reason, offer.Card, true);
            check($"terminal {reason} card and after-copy advice", lines.Title == "Not put in" &&
                offer.AfterCopy == expectedHint &&
                (lines.Reason + lines.Hint).Split("History").Length == 2 &&
                (reason != "send" || lines.Reason == "Check whether your words are there before you paste.") &&
                (reason != "remote" || lines.Reason == NoTypePlaces.Remote), null);
        }

        foreach (string app in new[] { "xterm", "remote-viewer", "foot", "editor" }) {
            var clip = new MockClipboardBackend();
            clip.Seed("Original");
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var window = new MutableWindowProvider(new ActiveWindowInfo(app, app, app, 601, 1002));
            var probe = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("missing"));
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, window, probe, null, paste);
            await coord.BeginTakeAsync(default);
            if (app == "foot") probe.Current = TargetAccessibilitySnapshot.ConfirmedEditableText() with { IsPassword = true };
            else window.Current = new ActiveWindowInfo("editor", "editor", "editor", 601, 1002);
            var result = await coord.FinishTakeAsync(words, prefs, default);
            if (app == "editor") {
                check("ordinary editor retains paragraphs", result.Inserted && clip.PasteCalls == 1 &&
                    !clip.TerminalShortcut && clip.LastPastedText!.Contains("clouds.\n\nYellow"), null);
                continue;
            }
            var offer = result.CopyCard!;
            string? copied = null;
            using var card = new UI.CopyCardWindow(title => title == "Not put in", (_, _, _, _, _) => throw new Exception(),
                () => {}, value => { copied = value; return Task.FromResult(true); }, _ => Task.FromResult(false));
            bool shown = await card.ShowWordsAsync(offer.Text, offer.Reason, offer.Card, offer.AfterCopy, offer.Saved);
            check($"terminal {app} refusal survives a change and Copy uses safe text",
                shown && !result.Inserted && clip.PasteCalls == 0 && clip.CurrentText() == "Original" &&
                offer.AfterCopy == (app == "xterm" ? "Use the terminal’s Paste menu when it is safe." : "") &&
                await card.CopyWordsAsync() && copied == (app == "remote-viewer" ? words : line) &&
                UI.CopyCardWindow.CardLines(offer.Reason, offer.Card, true, false).Hint ==
                    "Kept until pFlow quits (History can't be saved now)", null);
        }
    }

    static async Task TestAllSevenRefusalsAndOpenWhenAtSpiMissingAsync(Action<string, bool, string?> check)
    {
        var prefs = new Preferences { CopyDictationToClipboard = false };
        var winA = new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001);
        var a11yNone = TargetAccessibilitySnapshot.Unavailable("missing");

        // Unreadable/missing AT-SPI and non-confirmed/non-editable AT-SPI go ahead!
        {
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var nonEditablePanel = new TargetAccessibilitySnapshot(true, Confirmed: false, AtSpiRoles.Panel, Editable: false, ReadOnly: false, false, false, null, "chromium");
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(winA), new MutableA11yProbe(nonEditablePanel), null, paste);
            await coord.BeginTakeAsync(CancellationToken.None);
            var res = await coord.FinishTakeAsync("Fictional panel take.", prefs, CancellationToken.None);
            check("PF13: AT-SPI non-confirmed/non-editable panel goes ahead without refusal or card",
                res.Inserted && res.CopyCard == null && clip.PasteCalls == 1 && !clip.TerminalShortcut, res.CopyCard?.Reason);
        }

        // Exception-throwing window and AT-SPI providers count as unknown (fine) and do not crash!
        {
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new ThrowingWindowProvider(), new ThrowingA11yProbe(), null, paste);
            await coord.BeginTakeAsync(CancellationToken.None);
            var res = await coord.FinishTakeAsync("Fictional safe take.", prefs, CancellationToken.None);
            check("PF13: throwing window/AT-SPI reads count as unknown (fine)",
                res.Inserted && res.CopyCard == null && clip.PasteCalls == 1, res.CopyCard?.Reason);
        }

        // Refusal 1: Password field -> CopyOnly, automatic copying follows the setting.
        foreach (bool copy in new[] { false, true })
        {
            var clip = new MockClipboardBackend();
            clip.Seed("Untouched clip");
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var a11y = new MutableA11yProbe(a11yNone);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(winA), a11y, null, paste);
            await coord.BeginTakeAsync(CancellationToken.None);
            a11y.Current = new TargetAccessibilitySnapshot(true, false, AtSpiRoles.PasswordText, true, false, true, false, null, "chromium");
            var r1 = await coord.FinishTakeAsync("Password refusal.", new Preferences { CopyDictationToClipboard = copy }, CancellationToken.None);
            check($"PF13 refusal 1 (Password, copy={copy}): CopyOnly card, clipboard follows setting, 0 pastes",
                !r1.Inserted && r1.Refusal == DeliveryRefusal.Password && r1.CopyCard?.Card == DeliveryCard.CopyOnly &&
                clip.PasteCalls == 0 && clip.CurrentText() == (copy ? "Password refusal." : "Untouched clip"),
                $"refusal={r1.Refusal} card={r1.CopyCard?.Card} pastes={clip.PasteCalls}");

            // Key-down directly in password field refuses to start.
            bool keyDownPw = await coord.BeginTakeAsync(CancellationToken.None);
            check($"PF13 refusal 1 (Password at key-down, copy={copy}): refuses to start recording", !keyDownPw, null);
        }

        // Refusal 2: Terminal / remote viewer -> CopyOnly, clipboard untouched when Copy-off.
        {
            var clip = new MockClipboardBackend();
            clip.Seed("Untouched term");
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var winTerm = new ActiveWindowInfo("xterm", "XTerm", "xterm", 700, 3003);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(winTerm), new MutableA11yProbe(a11yNone), null, paste);
            await coord.BeginTakeAsync(CancellationToken.None);
            var r2 = await coord.FinishTakeAsync("Terminal refusal.", prefs, CancellationToken.None);
            check("PF13 refusal 2 (Terminal): CopyOnly card, clipboard untouched, 0 pastes",
                !r2.Inserted && r2.Refusal == DeliveryRefusal.TerminalOrRemote && r2.CopyCard?.Card == DeliveryCard.CopyOnly &&
                clip.PasteCalls == 0 && clip.CurrentText() == "Untouched term",
                $"refusal={r2.Refusal} card={r2.CopyCard?.Card}");
        }

        // Refusal 3: Focus changed -> ClipboardPaste, words on clipboard.
        {
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var win = new MutableWindowProvider(winA);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win, new MutableA11yProbe(a11yNone), null, paste);
            await coord.BeginTakeAsync(CancellationToken.None);
            win.Current = new ActiveWindowInfo("firefox", "firefox", "firefox", 800, 4004);
            var r3 = await coord.FinishTakeAsync("Focus refusal.", prefs, CancellationToken.None);
            check("PF13 refusal 3 (FocusChanged): ClipboardPaste card, words on clipboard",
                !r3.Inserted && r3.Refusal == DeliveryRefusal.FocusChanged && r3.CopyCard?.Card == DeliveryCard.ClipboardPaste &&
                clip.PasteCalls == 0 && clip.CurrentText() == "Focus refusal.",
                $"refusal={r3.Refusal} card={r3.CopyCard?.Card}");
        }

        // Refusal 4: Keys still held past 2 s wait -> KeysBlocked, ClipboardPaste, words on clipboard.
        {
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(winA), new MutableA11yProbe(a11yNone),
                null, paste, keyWaitLimitMs: 30);
            await coord.BeginTakeAsync(CancellationToken.None);
            var r4 = await coord.FinishTakeAsync("Held key refusal.", prefs, CancellationToken.None, isTriggerKeyHeld: () => true);
            check("PF13 refusal 4 (KeysBlocked / key held): ClipboardPaste card, words on clipboard",
                !r4.Inserted && r4.Refusal == DeliveryRefusal.KeysBlocked && r4.CopyCard?.Card == DeliveryCard.ClipboardPaste &&
                clip.PasteCalls == 0 && clip.CurrentText() == "Held key refusal.",
                $"refusal={r4.Refusal} card={r4.CopyCard?.Card}");
        }

        // Refusal 5: Clipboard unavailable/locked -> ClipboardUnavailable, CopyOnly, clipboard untouched.
        {
            var clip = new MockClipboardBackend { FailSnapshot = true };
            clip.Seed("Locked clip");
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(winA), new MutableA11yProbe(a11yNone), null, paste);
            await coord.BeginTakeAsync(CancellationToken.None);
            var r5 = await coord.FinishTakeAsync("Clipboard refusal.", prefs, CancellationToken.None);
            check("PF13 refusal 5 (ClipboardUnavailable): CopyOnly card, clipboard untouched",
                !r5.Inserted && r5.Refusal == DeliveryRefusal.ClipboardUnavailable && r5.CopyCard?.Card == DeliveryCard.CopyOnly &&
                clip.PasteCalls == 0 && clip.CurrentText() == "Locked clip",
                $"refusal={r5.Refusal} card={r5.CopyCard?.Card}");
        }

        // Refusal 6: Composing mid-word -> Composing, ClipboardPaste, words on clipboard.
        {
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(winA), new MutableA11yProbe(a11yNone),
                null, paste, isComposing: () => true);
            await coord.BeginTakeAsync(CancellationToken.None);
            var r6 = await coord.FinishTakeAsync("Composing refusal.", prefs, CancellationToken.None);
            check("PF13 refusal 6 (Composing): ClipboardPaste card, words on clipboard",
                !r6.Inserted && r6.Refusal == DeliveryRefusal.Composing && r6.CopyCard?.Card == DeliveryCard.ClipboardPaste &&
                clip.PasteCalls == 0 && clip.CurrentText() == "Composing refusal.",
                $"refusal={r6.Refusal} card={r6.CopyCard?.Card}");
        }

        // Refusal 7: Positively read-only box AND open menu -> NotEditable, ClickAndPaste, words on clipboard.
        {
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var readOnlySnap = new TargetAccessibilitySnapshot(true, false, AtSpiRoles.Text, false, ReadOnly: true, false, false, null, "chromium");
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(winA), new MutableA11yProbe(readOnlySnap), null, paste);
            await coord.BeginTakeAsync(CancellationToken.None);
            var r7Ro = await coord.FinishTakeAsync("Readonly refusal.", prefs, CancellationToken.None);
            check("PF13 refusal 7a (ReadOnly): ClickAndPaste card, words on clipboard",
                !r7Ro.Inserted && r7Ro.Refusal == DeliveryRefusal.NotEditable && r7Ro.CopyCard?.Card == DeliveryCard.ClickAndPaste &&
                clip.PasteCalls == 0 && clip.CurrentText() == "Readonly refusal.",
                $"refusal={r7Ro.Refusal} card={r7Ro.CopyCard?.Card}");

            var clipM = new MockClipboardBackend();
            using var pasteM = new GuardedPasteInserter(clipM, autoTick: false);
            var menuSnap = new TargetAccessibilitySnapshot(true, false, AtSpiRoles.MenuItem, false, false, false, false, null, "chromium", IsMenu: true);
            var coordM = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(winA), new MutableA11yProbe(menuSnap), null, pasteM);
            await coordM.BeginTakeAsync(CancellationToken.None);
            var r7Menu = await coordM.FinishTakeAsync("Menu refusal.", prefs, CancellationToken.None);
            check("PF13 refusal 7b (MenuOpen): ClickAndPaste card, words on clipboard",
                !r7Menu.Inserted && r7Menu.Refusal == DeliveryRefusal.NotEditable && r7Menu.CopyCard?.Card == DeliveryCard.ClickAndPaste &&
                clipM.PasteCalls == 0 && clipM.CurrentText() == "Menu refusal.",
                $"refusal={r7Menu.Refusal} card={r7Menu.CopyCard?.Card}");
        }
    }

    static async Task TestStepAPutBackTimingOwnershipAndAdoptionAsync(Action<string, bool, string?> check)
    {
        // 1. Single-line never restores before 2.0 s unless seen; restores at 2.0 s.
        long now = 10_000;
        var clip1 = new MockClipboardBackend();
        clip1.Seed("Prior sentence.");
        using var paste1 = new GuardedPasteInserter(clip1, clock: () => now, autoTick: false);
        await paste1.PasteAsync("Take one.", "Take one.", false, CancellationToken.None, textSeenInField: () => false);
        now += 1999;
        paste1.TickPendingReturns();
        check("PF13 put-back: single-line never restores before 2.0 s when unseen",
            clip1.CurrentText() == "Take one." && paste1.PendingReturnCount == 1, clip1.CurrentText());
        now += 1;
        paste1.TickPendingReturns();
        check("PF13 put-back: single-line restores at 2.0 s while owned",
            clip1.CurrentText() == "Prior sentence." && paste1.PendingReturnCount == 0, clip1.CurrentText());

        // 2. Multi-line waits 3.0 s unless seen.
        long nowMulti = 10_000;
        var clipMulti = new MockClipboardBackend();
        clipMulti.Seed("Prior multi.");
        using var pasteMulti = new GuardedPasteInserter(clipMulti, clock: () => nowMulti, autoTick: false);
        await pasteMulti.PasteAsync("Line 1\nLine 2", "Line 1\nLine 2", false, CancellationToken.None, textSeenInField: () => false);
        nowMulti += 2999;
        pasteMulti.TickPendingReturns();
        check("PF13 put-back: multi-line never restores before 3.0 s when unseen",
            clipMulti.CurrentText() == "Line 1\nLine 2" && pasteMulti.PendingReturnCount == 1, clipMulti.CurrentText());
        nowMulti += 1;
        pasteMulti.TickPendingReturns();
        check("PF13 put-back: multi-line restores at 3.0 s while owned",
            clipMulti.CurrentText() == "Prior multi." && pasteMulti.PendingReturnCount == 0, clipMulti.CurrentText());

        // 3. Restores early when text IS seen in the field (timer only).
        long nowSeen = 10_000;
        bool seen = false;
        var clipSeen = new MockClipboardBackend();
        clipSeen.Seed("Prior seen.");
        using var pasteSeen = new GuardedPasteInserter(clipSeen, clock: () => nowSeen, autoTick: false);
        await pasteSeen.PasteAsync("Visible soon.", "Visible soon.", false, CancellationToken.None, textSeenInField: () => seen);
        nowSeen += 200;
        pasteSeen.TickPendingReturns();
        check("PF13 put-back: waits while textSeenInField is false", clipSeen.CurrentText() == "Visible soon.", clipSeen.CurrentText());
        seen = true;
        nowSeen += 100;
        pasteSeen.TickPendingReturns();
        check("PF13 put-back: restores immediately once text is seen in the field",
            clipSeen.CurrentText() == "Prior seen." && pasteSeen.PendingReturnCount == 0, clipSeen.CurrentText());

        // 4. Only restores when owned: external copy wins and is never overwritten.
        long nowExt = 10_000;
        var clipExt = new MockClipboardBackend();
        clipExt.Seed("Old clip");
        using var pasteExt = new GuardedPasteInserter(clipExt, clock: () => nowExt, autoTick: false);
        await pasteExt.PasteAsync("Dictated.", "Dictated.", false, CancellationToken.None);
        clipExt.ExternalUserCopy("User copied newer");
        nowExt += 2500;
        pasteExt.TickPendingReturns();
        check("PF13 put-back: never overwrites a newer user copy",
            clipExt.CurrentText() == "User copied newer" && pasteExt.PendingReturnCount == 0, clipExt.CurrentText());

        // 5. Second take while first waits adopts first take's saved copy (never snapshots Take 1's words!).
        long nowChain = 10_000;
        var clipChain = new MockClipboardBackend();
        clipChain.Seed("Original before Take 1");
        using var pasteChain = new GuardedPasteInserter(clipChain, clock: () => nowChain, autoTick: false);
        await pasteChain.PasteAsync("First take.", "First take.", false, CancellationToken.None);
        nowChain += 500;
        await pasteChain.PasteAsync("Second take.", "Second take.", false, CancellationToken.None);
        nowChain += 1600; // 2100 ms after Take 1, only 1600 ms after Take 2 -> must NOT restore yet!
        pasteChain.TickPendingReturns();
        check("PF13 put-back adoption: Take 1 retired when Take 2 adopts saved copy",
            clipChain.CurrentText() == "Second take." && pasteChain.PendingReturnCount == 1, clipChain.CurrentText());
        nowChain += 500; // 2100 ms after Take 2 -> restores ORIGINAL before Take 1!
        pasteChain.TickPendingReturns();
        check("PF13 put-back adoption: restores original user copy from before Take 1",
            clipChain.CurrentText() == "Original before Take 1" && pasteChain.PendingReturnCount == 0, clipChain.CurrentText());

        // 6. Secret hint present on every clipboard write.
        check("PF13 secret hint stays on every clipboard write",
            clipChain.SecretWrites == clipChain.TotalSetSecretCalls && clipChain.SecretWrites >= 2,
            $"secret={clipChain.SecretWrites} total={clipChain.TotalSetSecretCalls}");
    }

    static async Task TestUnwatchedSpacingAndWordFreeLogAsync(Action<string, bool, string?> check)
    {
        string logDir = Path.Combine(Path.GetTempPath(), $"pflow-spacing-log-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(logDir);
        try {
            var diag = new DiagnosticRecorder();
            var log = TroubleshootingLog.Start(logDir, on: true, diag, clearAgainAfter: TimeSpan.FromMilliseconds(20));
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var win = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
            var a11y = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none"));
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, win, a11y, null, paste, log: log);
            var prefs = new Preferences();

            // Take 1 (unreadable): "Secret phrase" -> no leading space, sets fact=Gap.
            await coord.BeginTakeAsync(CancellationToken.None);
            var t1 = await coord.FinishTakeAsync("Secret phrase", prefs, CancellationToken.None);
            string pasted1 = clip.LastPastedText ?? "";

            // Take 2 (still unreadable, same window): uses Unwatched fact=Gap -> " next word." -> adds trailing sentence-end space!
            await coord.BeginTakeAsync(CancellationToken.None);
            var t2 = await coord.FinishTakeAsync("next word.", prefs, CancellationToken.None);
            string pasted2 = clip.LastPastedText ?? "";

            // Take 3 (usable read ending in word "Edited" even though fact is Space from Take 2's trailing space!):
            // Unwatched means usable read outranks stale Space fact -> adds leading space!
            a11y.Current = TargetAccessibilitySnapshot.ConfirmedEditableText(
                AtSpiRoles.Text, "chromium", caretText: new FieldState(0, 0, "box", "Edited", 6, 0));
            await coord.BeginTakeAsync(CancellationToken.None);
            var t3 = await coord.FinishTakeAsync("again", prefs, CancellationToken.None);
            string pasted3 = clip.LastPastedText ?? "";

            // Take 4 (window changes -> fact reset to Unknown, unreadable -> no leading space).
            win.Current = new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 2002);
            a11y.Current = TargetAccessibilitySnapshot.Unavailable("none");
            await coord.BeginTakeAsync(CancellationToken.None);
            var t4 = await coord.FinishTakeAsync("fresh", prefs, CancellationToken.None);
            string pasted4 = clip.LastPastedText ?? "";

            check("PF13 Unwatched spacing: take 1 unpadded, take 2 uses fact, take 3 usable read overrides stale fact, take 4 resets on window switch",
                pasted1 == "Secret phrase" && pasted2 == " next word. " && pasted3 == " again" && pasted4 == "fresh",
                $"1='{pasted1}' 2='{pasted2}' 3='{pasted3}' 4='{pasted4}'");

            string logged = string.Join('\n', log.Lines());
            check("PF13 spacing log is word-free and records read/fact/decided per take",
                t1.SpacingLog == "spacing: read=none len=0 fact=Unknown decided=none" &&
                t2.SpacingLog == "spacing: read=none len=0 fact=Gap decided=fact:Gap" &&
                t3.SpacingLog == "spacing: read=usable len=6 fact=Space decided=read" &&
                t4.SpacingLog == "spacing: read=none len=0 fact=Unknown decided=none" &&
                logged.Contains("spacing: read=usable len=6 fact=Space decided=read", StringComparison.Ordinal) &&
                !logged.Contains("Secret", StringComparison.OrdinalIgnoreCase) &&
                !logged.Contains("Edited", StringComparison.OrdinalIgnoreCase),
                $"{t1.SpacingLog} | {t2.SpacingLog} | {t3.SpacingLog} | {t4.SpacingLog}");

            await log.Switch(false);
        } finally {
            Directory.Delete(logDir, recursive: true);
        }
    }

    static async Task TestSettings1257Async(Action<string, bool, string?> check)
    {
        // Setting 1: "Start and stop sounds", ticked = on, actually invokes cue player on start & stop; unticked = silent.
        var prefs = new Preferences();
        SoundPreference.Apply(prefs, true);
        check("PF13 setting 1: SoundPreference label is 'Start and stop sounds' and ticking turns sound on",
            SoundPreference.Label == "Play a sound when recording starts and ends" && SoundPreference.ShouldPlay(prefs), SoundPreference.Label);

        var cuesOn = new List<bool>();
        var keySource = new MockKeySource();
        using var trigger = new LinuxKeyTrigger(keySource);
        var clip = new MockClipboardBackend();
        using var paste = new GuardedPasteInserter(clip, autoTick: false);
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001)),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            null, paste);
        using var loop = new LinuxDictationLoop(
            trigger,
            new InstantAudioSource(),
            (_, _, _) => Task.FromResult(new DictationResult("Sound test.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 10)),
            coord,
            prefs,
            cuePlayer: new RecordingCuePlayer(cuesOn));

        var done1 = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.TakeFinished += o => done1.TrySetResult(o);
        keySource.Press(1000);
        keySource.Release(1500);
        await done1.Task.WaitAsync(TimeSpan.FromSeconds(2));
        check("PF13 setting 1: sounds ON plays start (true) and stop (false) cues",
            cuesOn.SequenceEqual([true, false]), string.Join(",", cuesOn));

        cuesOn.Clear();
        SoundPreference.Apply(prefs, false);
        var done2 = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        loop.TakeFinished += o => done2.TrySetResult(o);
        keySource.Press(3000);
        keySource.Release(3500);
        await done2.Task.WaitAsync(TimeSpan.FromSeconds(2));
        check("PF13 setting 1: sounds OFF plays zero cues", cuesOn.Count == 0, cuesOn.Count.ToString());

        // Setting 2: Live text "Off" / "Show words while I talk", saved type or preview reads as Show, one true note.
        check("PF13 setting 2: LiveTextModes labels, preview/type migration, and true note",
            LiveTextModes.All.Count == 2 &&
            LiveTextModes.All[0].Title == "Off" &&
            LiveTextModes.All[1].Title == "Show words while I talk" &&
            LiveTextModes.Resolve("type") == LiveTextModes.Show &&
            LiveTextModes.Resolve("preview") == LiveTextModes.Show &&
            LiveTextModes.ShowsPreview("preview") &&
            LiveTextModes.ShowsPreview("type") &&
            !LiveTextModes.ShowsPreview("off") &&
            LiveTextModes.Note("type").Contains("preview", StringComparison.OrdinalIgnoreCase), null);

        // Setting 5: "Copy dictation to clipboard" honored on GNOME Wayland (unpadded) as well as Hyprland/X11.
        var gnomeIme = new MockImeBridge();
        string? gnomeCopied = null;
        var gnomeCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new MutableWindowProvider(null),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            gnomeIme,
            pasteInserter: null,
            copySecretToClipboard: (t, _) => { gnomeCopied = t; return Task.FromResult(true); });
        var copyPrefs = new Preferences { CopyDictationToClipboard = true };
        await gnomeCoord.BeginTakeAsync(CancellationToken.None);
        var gnomeOut = await gnomeCoord.FinishTakeAsync("Hello GNOME.", copyPrefs, CancellationToken.None);
        check("PF13 setting 5: Copy dictation to clipboard honored on GNOME Wayland (unpadded)",
            gnomeOut.Inserted && gnomeIme.LastCommitted == "Hello GNOME. " && gnomeCopied == "Hello GNOME.",
            $"committed='{gnomeIme.LastCommitted}' copied='{gnomeCopied}'");

        // Setting 7 (a, b, c): Core TemplateAvailability rule on Linux (no text model).
        var aiTpl = DictationTemplate.GeneralNotes();
        var plainTpl = new DictationTemplate {
            Name = "Plain log",
            Title = "Daily log",
            Sections = [new() { Title = "Narrative", IncludeFullDictation = true }],
        };
        check("PF13 setting 7a: NeedsAI template cannot be chosen on Linux and has one-line core reason; non-AI can be chosen",
            !TemplateAvailability.CanChoose(aiTpl, default) &&
            !string.IsNullOrWhiteSpace(TemplateAvailability.UnavailableReason(aiTpl, default)) &&
            TemplateAvailability.CanChoose(plainTpl, default) &&
            TemplateAvailability.UnavailableReason(plainTpl, default) == null,
            null);

        // 7b: a missing model restores plain dictation without removing the report; no notice after takes.
        string cfgDir = Path.Combine(Path.GetTempPath(), "pflow-tpl-clear-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cfgDir);
        try {
            var seedStore = new StateStore(cfgDir);
            seedStore.Preferences.Templates = [aiTpl, plainTpl];
            seedStore.Preferences.ActiveTemplateId = aiTpl.Id;
            LinuxSettingsStore.SavePreferences(seedStore);

            var reloaded = LinuxSettingsStore.Open(cfgDir);
            var reloadedAgain = new StateStore(cfgDir);
            check("PF13 setting 7b: a missing model restores plain dictation without removing the report",
                reloaded.Preferences.ActiveTemplateId == null && reloadedAgain.Preferences.ActiveTemplateId == null &&
                reloadedAgain.Preferences.Templates.Any(t => t.Id == aiTpl.Id),
                $"reloaded={reloaded.Preferences.ActiveTemplateId} disk={reloadedAgain.Preferences.ActiveTemplateId}");
        } finally {
            Directory.Delete(cfgDir, recursive: true);
        }

        // 7c: end-to-end loop tests for saved unavailable (no notice), spoken delivered (DidNotRunNotice),
        // spoken refused (NO notice), and non-AI saved template (renders cleanly, no notice).
        {
            var tClip = new MockClipboardBackend();
            using var tPaste = new GuardedPasteInserter(tClip, autoTick: false);
            var tWin = new MutableWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001));
            var tA11y = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none"));
            var tCoord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, tWin, tA11y, null, tPaste);
            var tKeySrc = new MockKeySource();
            using var tTrig = new LinuxKeyTrigger(tKeySrc);
            var tPrefs = new Preferences { Templates = [aiTpl, plainTpl], ActiveTemplateId = aiTpl.Id };
            string nextSpeech = "Call Sam about the roof.";
            var notices = new List<string>();
            InsertionOutcome? lastOutcome = null;
            using var tLoop = new LinuxDictationLoop(
                tTrig,
                new InstantAudioSource(),
                (_, _, _) => Task.FromResult(new DictationResult(nextSpeech, SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 10)),
                tCoord,
                tPrefs);
            tLoop.TemplateNoticeRaised += n => notices.Add(n);
            tLoop.TakeFinished += o => lastOutcome = o;

            async Task RunTakeAsync(long t0, long t1, string spoken)
            {
                nextSpeech = spoken;
                lastOutcome = null;
                tKeySrc.Press(t0);
                tKeySrc.Release(t1);
                if (tLoop.LastWorkTask != null) await tLoop.LastWorkTask;
            }

            // 1. Saved unavailable AI template -> plain dictation lands, ZERO notice.
            await RunTakeAsync(1000, 1400, "Call Sam about the roof.");
            bool savedSilent = lastOutcome is { Inserted: true, TemplateNotice: null } &&
                notices.Count == 0 &&
                tClip.LastPastedText == "Call Sam about the roof. ";

            // 2. Spoken AI template on delivered take -> plain body lands AND raises DidNotRunNotice.
            tPrefs.ActiveTemplateId = null;
            await RunTakeAsync(2000, 2400, "Template General notes. Call Sam about the roof.");
            bool spokenNotified = lastOutcome is { Inserted: true, TemplateNotice: TemplateAvailability.DidNotRunNotice } &&
                notices.Count == 1 && notices[0] == TemplateAvailability.DidNotRunNotice;

            // 3. Spoken AI template on REFUSED take (terminal) -> ZERO notice!
            tWin.Current = new ActiveWindowInfo("xterm", "XTerm", "xterm", 600, 2002);
            await RunTakeAsync(3000, 3400, "Template General notes. Do not notify on refusal.");
            bool refusedSilent = lastOutcome is { Inserted: false, Refusal: DeliveryRefusal.TerminalOrRemote, TemplateNotice: null } &&
                notices.Count == 1;

            // 4. Non-AI saved template on delivered take -> renders template cleanly, ZERO notice.
            tWin.Current = new ActiveWindowInfo("chromium", "chromium", "chromium", 500, 1001);
            tPrefs.ActiveTemplateId = plainTpl.Id;
            await RunTakeAsync(4000, 4400, "Fictional entry about the garden.");
            bool nonAiWorked = lastOutcome is { Inserted: true, TemplateNotice: null } &&
                notices.Count == 1 &&
                tClip.LastPastedText != null &&
                tClip.LastPastedText.Contains("Daily log", StringComparison.Ordinal) &&
                tClip.LastPastedText.Contains("Narrative", StringComparison.Ordinal);

            check("PF13 setting 7c: saved unavailable silent, spoken delivered notifies DidNotRunNotice, refused never notifies, non-AI works",
                savedSilent && spokenNotified && refusedSilent && nonAiWorked,
                $"savedSilent={savedSilent} spokenNotified={spokenNotified} refusedSilent={refusedSilent} nonAiWorked={nonAiWorked} notices={notices.Count} pasted='{tClip.LastPastedText}'");
        }
    }

    sealed class RecordingCuePlayer(List<bool> played) : ICueSoundPlayer
    {
        public void Play(bool start) => played.Add(start);
    }

    sealed class MockKeySource : IActivationKeySource
    {
        public event Action<long>? KeyDown;
        public event Action<long>? KeyUp;
        public event Action<long>? ChordAborted;
        public Task StartAsync(uint initialEvdevCode, bool hasAltGr, CancellationToken cancel) => Task.CompletedTask;
        public Task<bool> SetKeyAsync(uint evdevCode, bool hasAltGr, CancellationToken cancel) => Task.FromResult(true);
        public Task<LearnKeyResult> LearnOneKeyAsync(bool hasAltGr, CancellationToken cancel) =>
            Task.FromResult(new LearnKeyResult(LearnKeyStatus.Canceled));
        public Task CancelLearnAsync(CancellationToken cancel) => Task.CompletedTask;
        public void Press(long ms) => KeyDown?.Invoke(ms);
        public void Release(long ms) => KeyUp?.Invoke(ms);
        public void AbortChord(long ms) => ChordAborted?.Invoke(ms);
        public void Dispose() { }
    }

    sealed class StreamingAudioSource(Task releaseGate) : IAudioCaptureSource
    {
        public async Task<float[]> CaptureAsync(string? sourceDevice, Action<float>? onRms, Action<float[]>? onChunk, CancellationToken cancel)
        {
            var chunk = new float[1600]; // 100 ms of loud speech-like samples
            Array.Fill(chunk, 0.2f);
            var total = new List<float>();
            while (!cancel.IsCancellationRequested && !releaseGate.IsCompleted) {
                onRms?.Invoke(0.2f);
                onChunk?.Invoke(chunk);
                total.AddRange(chunk);
                try { await Task.Delay(30, cancel); } catch (OperationCanceledException) { break; }
            }
            return total.Count > 0 ? total.ToArray() : chunk;
        }
    }

    sealed class InstantAudioSource : IAudioCaptureSource
    {
        public async Task<float[]> CaptureAsync(string? sourceDevice, Action<float>? onRms, Action<float[]>? onChunk, CancellationToken cancel)
        {
            try { await Task.Delay(Timeout.Infinite, cancel); } catch (OperationCanceledException) { }
            return new float[8000];
        }
    }

    static async Task TestPasteFocusLoss(Action<string, bool, string?> check)
    {
        check("Hyprland observes another address and an empty workspace, not a repeat or a title",
            HyprlandFocusWatch.Changed("activewindowv2>>beef", 16) &&
            HyprlandFocusWatch.Changed("activewindowv2>>", 16) &&
            !HyprlandFocusWatch.Changed("activewindowv2>>0x10", 16) &&
            !HyprlandFocusWatch.Changed("activewindow>>other", 16), null);
        // Exercise the compositor stream, including a fragmented address and
        // a return to the original window before the final window query.
        var runtime = Directory.CreateTempSubdirectory();
        string? oldDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        string? oldInstance = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        try {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", runtime.FullName);
            Environment.SetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE", "test");
            string folder = Directory.CreateDirectory(Path.Combine(runtime.FullName, "hypr", "test")).FullName;
            using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(Path.Combine(folder, ".socket2.sock")));
            server.Listen(1);
            var keyboard = new MockClipboardBackend();
            using var sender = new GuardedPasteInserter(keyboard, autoTick: false);
            var coordinator = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo("editor", "editor", "editor", 601, 16)),
                new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")), null, sender);
            var (_, start) = await coordinator.BeginTakeWithCaptureAsync(default);
            if (start?.WindowWatch != null) {
                using var peer = await server.AcceptAsync();
                peer.Send("activewindowv2>>10\nactivewindowv2>>b"u8);
                peer.Send("eef\nactivewindowv2>>10\n"u8);
                SpinWait.SpinUntil(() => start.WindowWatch.Lost, 2000);
            }
            var outcome = await coordinator.FinishTakeAsync("The blue sky.", new Preferences(), default, capture: start);
            check("Hyprland away and back without input method or accessibility still sends no key",
                outcome.Refusal == DeliveryRefusal.FocusChanged && keyboard.PasteCalls == 0, null);
        } finally {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", oldDir);
            Environment.SetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE", oldInstance);
            runtime.Delete(true);
        }
        foreach (string change in new[] { "blur", "disconnect", "context away and back", "window away and back", "accessible blur", "unchanged", "unknown" })
        foreach (bool late in new[] { false, true })
        foreach (string app in new[] { "foot", "electron" }) {
            var dir = Directory.CreateTempSubdirectory();
            try {
                var store = new StateStore(dir.FullName);
                var clip = new MockClipboardBackend();
                clip.Seed("Original");
                using var paste = new GuardedPasteInserter(clip, autoTick: false);
                var window = new MutableWindowProvider(new ActiveWindowInfo(app, app, app, 601, 1002));
                var probe = new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("none") with {
                    Field = new AccessibleField(), Activation = new WindowActivation("app", "/window", 1)
                });
                var ime = new MockImeBridge { FocusState = change == "unknown" ? ImeFocusState.Disconnected :
                    new(true, "fcitx5", true, false, false, app, "", "") };
                CopyCardOffer? offer = null;
                var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, window, probe,
                    ime, paste, store, x => offer = x);
                await coord.BeginTakeAsync(default);
                void Change()
                {
                    switch (change) {
                        case "blur": ime.FocusState = ime.FocusState with { Focused = false }; break;
                        case "disconnect": ime.FocusState = ImeFocusState.Disconnected; break;
                        case "context away and back": ime.SimulateFocusMove(); break;
                        case "accessible blur": probe.Current.Field!.Lost = true; break;
                        case "window away and back": probe.WindowActivationGeneration += 2; break;
                    }
                }
                if (late) clip.OnAfterSetSecret = Change;
                else Change();
                const string words = "The green garden.";
                var outcome = await coord.FinishTakeAsync(words, new Preferences(), default);
                string name = $"{app} {change} during clipboard install={late}";
                if (change is "unchanged" or "unknown") {
                    check(name + " sends once", outcome.Inserted && clip.PasteCalls == 1 && offer == null, null);
                    continue;
                }
                check(name + " sends no key and offers Copy", clip.PasteCalls == 0 && !outcome.Inserted &&
                    outcome.Refusal == DeliveryRefusal.FocusChanged && offer?.Text == words &&
                    CopyCardWindow.CardLines(offer.Reason, offer.Card, app == "foot").Reason == "Focus changed.", null);
                if (late) check(name + " restores the prior clipboard with Copy off", clip.CurrentText() == "Original", null);
                check(name + " keeps one History row", store.History.Count == 1 && store.History[0].Text == words &&
                    LinuxHistoryFormatting.Status(store.History[0].InsertionStatus) == "Kept", null);
            } finally { dir.Delete(true); }
        }
    }

    sealed class MutableWindowProvider(ActiveWindowInfo? initial) : IActiveWindowProvider
    {
        public ActiveWindowInfo? Current { get; set; } = initial;
        public ActiveWindowInfo? GetActiveWindow() => Current;
    }

    sealed class ThrowingWindowProvider : IActiveWindowProvider
    {
        public ActiveWindowInfo? GetActiveWindow() => throw new InvalidOperationException("simulated window read error");
    }

    sealed class MutableA11yProbe(TargetAccessibilitySnapshot initial) : IAtSpiTargetProbe
    {
        public TargetAccessibilitySnapshot Current { get; set; } = initial;
        public long WindowActivationGeneration { get; set; }
        public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = CallDeadline.Default) => Current;
    }

    sealed class ThrowingA11yProbe : IAtSpiTargetProbe
    {
        public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = CallDeadline.Default) =>
            throw new InvalidOperationException("simulated at-spi error");
    }

    sealed class MockImeBridge : IImeBridge
    {
        public ImeFocusState FocusState { get; set; } = new(true, "ibus", true, false, false, "chromium", "", "");
        public bool HasActiveTake { get; private set; }
        public long FocusGeneration { get; private set; } = 1;
        public int BeginCount { get; private set; }
        public int CommitCount { get; private set; }
        public int CancelCount { get; private set; }
        public string? LastCommitted { get; private set; }
        public ImeAck CommitResult { get; set; } = new(true, null);

        string? activeNonce;
        public Task<ImeAck> BeginTakeAsync(uint triggerEvdevKey, CancellationToken cancel)
        {
            int n = ++BeginCount;
            HasActiveTake = true;
            activeNonce = $"c{n}";
            return Task.FromResult(new ImeAck(true, null, Nonce: activeNonce));
        }

        public Task<ImeAck> UpdatePreeditAsync(uint seq, string text, string takeNonce, CancellationToken cancel) =>
            Task.FromResult(new ImeAck(false, "unsupported"));

        public Task<ImeAck> ClearPreeditAsync(string takeNonce, CancellationToken cancel) =>
            Task.FromResult(new ImeAck(false, "unsupported"));

        public Task<ImeAck> CommitAsync(string text, string takeNonce, CancellationToken cancel)
        {
            if (takeNonce != activeNonce) return Task.FromResult(new ImeAck(false, "no_take"));
            CommitCount++;
            LastCommitted = text;
            HasActiveTake = false;
            activeNonce = null;
            return Task.FromResult(CommitResult);
        }

        public Task CancelTakeAsync(string takeNonce, CancellationToken cancel)
        {
            if (takeNonce != activeNonce) return Task.CompletedTask;
            CancelCount++;
            HasActiveTake = false;
            activeNonce = null;
            return Task.CompletedTask;
        }

        public void SimulateFocusMove()
        {
            HasActiveTake = false;
            FocusGeneration++;
        }

        public long LastFocusLoss => 2;

        public void SimulateSameWindowReset()
        {
            FocusGeneration++;
        }

        public void Dispose() { }
    }

    internal sealed class MockClipboardBackend : IClipboardPasteBackend
    {
        public uint Seq { get; private set; } = 1;
        public List<ClipboardMimeItem> Current { get; private set; } = [];
        public int PasteCalls { get; private set; }
        public int TotalSetSecretCalls { get; private set; }
        public int SecretWrites { get; private set; }
        public string? LastInstalled { get; private set; }
        public string? LastPastedText { get; private set; }
        public List<string> PastedTexts { get; } = [];
        public bool FailSnapshot { get; set; }
        public PasteDispatch Dispatch = PasteDispatch.Sent;
        public bool TerminalShortcut { get; private set; }
        public bool FailSendCtrlV { get; set; }
        public bool HonorCancellation { get; set; }
        public Action? OnAfterSetSecret { get; set; }

        public void Seed(string text)
        {
            Current = [new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes(text))];
            Seq++;
        }

        public void ExternalUserCopy(string text) => Seed(text);

        public string CurrentText()
        {
            var item = Current.FirstOrDefault(i => i.MimeType.StartsWith("text/plain", StringComparison.Ordinal));
            return item == null ? "" : Encoding.UTF8.GetString(item.Data);
        }

        public uint CurrentSequence() => Seq;

        public Task<(ClipboardSnapshot Snapshot, uint Sequence)?> SnapshotAsync(CancellationToken cancel)
        {
            if (HonorCancellation) cancel.ThrowIfCancellationRequested();
            if (FailSnapshot) return Task.FromResult<(ClipboardSnapshot, uint)?>(null);
            var copy = Current.Select(x => new ClipboardMimeItem(x.MimeType, x.Data.ToArray())).ToList();
            return Task.FromResult<(ClipboardSnapshot, uint)?>((new ClipboardSnapshot(copy), Seq));
        }

        public Task<uint?> SetSecretTextAsync(string text, uint expectedSequence, CancellationToken cancel)
        {
            if (HonorCancellation) cancel.ThrowIfCancellationRequested();
            LastInstalled = text;
            TotalSetSecretCalls++;
            if (expectedSequence != 0 && Seq != expectedSequence) return Task.FromResult<uint?>(null);
            Current = [
                new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes(text)),
                new ClipboardMimeItem(GuardedPasteInserter.PasswordManagerHintMime, Encoding.ASCII.GetBytes(GuardedPasteInserter.PasswordManagerHintValue)),
            ];
            SecretWrites++;
            Seq++;
            OnAfterSetSecret?.Invoke();
            return Task.FromResult<uint?>(Seq);
        }

        public Task<(bool? Restored, uint CurrentSequence)> RestoreAsync(ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken cancel)
        {
            if (HonorCancellation) cancel.ThrowIfCancellationRequested();
            if (Seq != expectedSequence) return Task.FromResult<(bool?, uint)>((null, Seq));
            Current = snapshot.Items.Select(x => new ClipboardMimeItem(x.MimeType, x.Data.ToArray())).ToList();
            Seq++;
            return Task.FromResult<(bool?, uint)>((true, Seq));
        }

        public Task<PasteDispatch> SendPasteAsync(CancellationToken cancel, bool terminal = false)
        {
            if (HonorCancellation) cancel.ThrowIfCancellationRequested();
            TerminalShortcut = terminal;
            PasteCalls++;
            if (Dispatch != PasteDispatch.Sent) return Task.FromResult(Dispatch);
            if (FailSendCtrlV) return Task.FromResult(PasteDispatch.Failed);
            LastPastedText = CurrentText();
            PastedTexts.Add(LastPastedText);
            return Task.FromResult(PasteDispatch.Sent);
        }

        public void Dispose() { }
    }
}
