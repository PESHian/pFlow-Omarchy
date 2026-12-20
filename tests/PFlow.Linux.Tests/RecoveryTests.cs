using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;
using PFlow.Linux.UI;

namespace PFlow.Linux.Tests;

static partial class ConsistencyTests
{
    sealed record Request(string Listener, string Result, string[]? Pieces);
    sealed record Scenario(string Name, Request[] Listeners, bool Card, bool Cancelled, bool CaptureIncomplete, bool Quit, bool LiveWordsKept);
    sealed class RecoveryAudio(float[] samples, bool complete = true) : IAudioCaptureSource
    {
        public bool Complete => complete;
        public async Task<float[]> CaptureAsync(string? device, Action<float>? rms, Action<float[]>? chunk, CancellationToken token)
        {
            chunk?.Invoke(samples);
            try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { }
            return samples;
        }
    }

    internal static async Task TestRecoveryAsync(Action<string, bool, string?> check)
    {
        var exceptions = new Dictionary<string,string> {
            ["GPU empty then CPU error"] = "No GPU Whisper on Linux",
            ["lost worker retry answers"] = "No automatic second Whisper pass on Linux",
            ["lost worker retry empty"] = "No automatic second Whisper pass on Linux",
        };
        using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "failed-recordings.json")));
        var cases = json.RootElement.GetProperty("cases").Deserialize<Scenario[]>(JsonSerializerOptions.Web)!;
        var ran = new HashSet<string>();
        var unsaved = cases.Single(x => x.Name == "Whisper error with live words kept") with { Name = "unsaved live words" };
        var empty = cases.Single(x => x.Name == "Whisper empty with live words kept");
        var note = cases.Single(x => x.Name == "Whisper note only with live words kept");
        // Also exercise an incomplete capture that reaches a final empty reply after showing a mark.
        var incomplete = cases.Single(x => x.Name == "capture incomplete") with {
            Name = "capture incomplete with live words", Listeners = [new("whisper", "empty", null)]
        };
        foreach (var scenario in cases.Append(incomplete).Append(unsaved).Append(new("partial capture and error", [new("whisper", "error", null)], false, false, true, false, false))) {
            var listeners = scenario.Listeners;
            var route = listeners.Select(x => x.Listener).ToArray();
            string? unavailable = route switch {
                ["whisperGpu", "whisper"] => "No GPU Whisper on Linux",
                ["whisper", "whisper"] => "No automatic second Whisper pass on Linux",
                [] or ["whisper"] or ["parakeet"] or ["parakeet", "whisper"] => null,
                _ => throw new InvalidDataException(scenario.Name)
            };
            if (exceptions.Remove(scenario.Name, out var reason)) {
                check("PF18 counter only on unavailable route " + scenario.Name, reason == unavailable, null);
                // Exercise the ordered outcomes against the real counter. These
                // Windows routes do not exist in the Linux microphone loop.
                var attempts = new FinalAttempts();
                int replies = 0;
                foreach (var listener in listeners) {
                    using var pass = new LinuxSpeechManager(_ => throw new IOException(),
                        (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => {
                            replies++;
                            return listener.Result switch {
                                "error" => throw new IOException(), "empty" => "", "words" => "Example.",
                                _ => throw new InvalidDataException()
                            };
                        })), "X64");
                    try { await pass.FinishAsync(new float[32000], new Preferences { SpeechListener = "whisper" }, default, null, attempts); }
                    catch (IOException) when (listener.Result == "error") { }
                }
                check("PF18 ordered outcomes " + scenario.Name, replies == listeners.Length &&
                    attempts.Started && attempts.AllFailed == scenario.Card, null);
                continue;
            }
            if (unavailable != null || !ran.Add(scenario.Name)) throw new InvalidDataException(scenario.Name);
            if (scenario.Name == "no listener started") {
                using var idle = new LinuxSpeechManager(_ => throw new Exception(), (_, _) => throw new Exception(), "X64");
                var attempts = new FinalAttempts();
                await idle.FinishAsync([], new Preferences(), default, null, attempts);
                check("PF18 no started listener cannot lose an answer", !attempts.Started && !attempts.Answered &&
                    attempts.AllFailed == scenario.Card, null);
            }
            var dir = Directory.CreateTempSubdirectory();
            try {
                var store = new StateStore(dir.FullName);
                var keys = new MockKeySource();
                using var trigger = new LinuxKeyTrigger(keys);
                var clip = new MockClipboardBackend();
                using var paste = new GuardedPasteInserter(clip, autoTick: false);
                var cards = new List<CopyCardOffer>();
                // Drive the input independently of the table's expected liveWordsKept outcome.
                bool emptyCase = scenario == empty || scenario == note;
                bool atCursor = emptyCase || scenario == incomplete;
                using var ime = atCursor ? new LiveCursorTests.RecordingImeBridge {
                    State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true)
                } : null;
                var coord = atCursor ? new LinuxInsertionCoordinator(LinuxSessionKind.GnomeWayland,
                    new MutableWindowProvider(null),
                    new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 500)),
                    ime, paste, store, cards.Add, isFocusFollowsPointer: () => false,
                    armL5: (_, _, _) => Task.FromResult(true), disarmL5: _ => Task.FromResult(true))
                    : new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                    new MutableWindowProvider(new ActiveWindowInfo("app", "app", "app", 500, 1001)),
                    new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "app", senderPid: 500)),
                    null, paste, scenario == unsaved ? null : store, cards.Add);
                var pieces = listeners.FirstOrDefault()?.Pieces;
                int primary = 0, backup = 0;
                LinuxDictationLoop? active = null;
                string Answer(string reply)
                {
                    if (scenario.Cancelled) active!.CancelTake();
                    if (scenario.Quit) active!.Dispose();
                    return reply switch {
                        "noteOnly" => "[noise]",
                        "empty" or "emptyWithoutSpeech" => "",
                        "words" => "Example.",
                        "error" => throw new IOException(),
                        "timedOut" => throw new OperationCanceledException(),
                        _ => throw new InvalidDataException()
                    };
                }
                using var manager = new LinuxSpeechManager(
                    _ => {
                        if (listeners[0].Result == "cannotStart") { primary++; throw new IOException(); }
                        return Task.FromResult<IParakeetEngine>(new Program.FakeParakeet(pcm => {
                            primary++;
                            return Answer(pieces == null ? listeners[0].Result : pieces[pcm.Length > 160000 ? 0 : 1]);
                        }));
                    },
                    (_, _) => {
                        if (listeners.LastOrDefault()?.Result == "cannotStart") { backup++; throw new IOException(); }
                        if (route.LastOrDefault() != "whisper") throw new IOException();
                        return Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => {
                            backup++;
                            return Answer(listeners.Last().Result);
                        }));
                    }, "X64");
                // No requests means no listener was tried. A worker that throws
                // while starting now counts as an attempt, tested separately.
                var samples = listeners.Length == 0 && !scenario.CaptureIncomplete
                    ? Array.Empty<float>() : new float[pieces == null ? 32000 : 32 * 16000];
                bool showLive = scenario.LiveWordsKept || atCursor;
                if (showLive || scenario.Name == "tap") Array.Fill(samples, .2f, 0, showLive ? samples.Length : 3200);
                var prefs = new Preferences { SpeechListener = route.FirstOrDefault() ?? "whisper", Sounds = false,
                    DictionaryTerms = ["[WIP]"], LiveTextMode = showLive ? LiveTextModes.Show : LiveTextModes.Off };
                string draft = emptyCase ? "Hello there" : "Example [WIP]";
                using var loop = active = new LinuxDictationLoop(trigger, new RecoveryAudio(samples, !scenario.CaptureIncomplete),
                    (_, _, _) => throw new InvalidOperationException(), coord, prefs, speech: manager,
                    liveRecognizerFunc: (req, _, _, _) => Task.FromResult(new LiveWorkerProtocol.Response(req.Session, req.Sequence,
                        [new WhisperWindowSegment(0, 1000, draft + " [noise]", 0)], null, 5)));
                using var card = new CopyCardWindow(_ => true, (_, _, _, _, _) => throw new Exception(),
                    () => {}, _ => Task.FromResult(true), _ => Task.FromResult(false));
                card.Bind(loop.Failures!);
                var notifications = new List<string>();
                PFlowLinuxApp.BindSpeech(loop, action => action(), notifications.Add, _ => {});
                var live = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                loop.LiveTextUpdated += _ => live.TrySetResult();
                keys.Press(1000);
                await loop.LastWorkTask!;
                if (showLive) await (ime?.MarkShown.Task ?? live.Task).WaitAsync(TimeSpan.FromSeconds(4));
                keys.Release(1900);
                await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(6));
                if (ime != null) {
                    check("PF18 clears cursor mark without committing it: " + scenario.Name,
                        ime.PreeditTexts.LastOrDefault() == draft && ime.CallOrder.LastIndexOf("clear") > ime.CallOrder.LastIndexOf("preedit") &&
                        !ime.HasActiveTake && ime.CommitTexts.Count == 0, null);
                }
                if (scenario == incomplete) {
                    ran.Remove(scenario.Name);
                    check("PF18 incomplete recording with empty final discards live words, no History, paste or retry card",
                        scenario.CaptureIncomplete && !scenario.Card && backup == 1 && store.History.Count == 0 &&
                        cards.Count == 0 && card.DisplayedRetry == null && loop.Failures!.Current == null && clip.PasteCalls == 0, null);
                    continue;
                }
                if (scenario == unsaved) {
                    var first = card.DisplayedRetry;
                    loop.Failures!.BeginTake();
                    card.Dismiss();
                    loop.Failures.EndTake();
                    check("PF18 unsaved live words survive key-down without a timer or recording",
                        first is { UnsavedLive: true, Words.Length: > 0, CanTry: false } &&
                        card.DisplayedRetry?.Words == first.Words && !card.ExpiryTimerScheduled &&
                        clip.PasteCalls == 0 && cards.Count == 0, null);
                    check("PF18 Copy retires unsaved live words", await card.CopyWordsAsync() && loop.Failures.Current == null, null);
                    continue;
                }
                int expectedPrimary = pieces == null ? (route.FirstOrDefault() == "parakeet" ? 1 : 0)
                    : pieces.Length + pieces.Count(x => x == "error");
                int expectedBackup = route.Count(x => x == "whisper");
                // A complete empty 32 s fallback requires two requests within the same pass.
                if (pieces != null && listeners.Last() is { Listener: "whisper", Result: "empty" }) expectedBackup = 2;
                bool kept = cards.Count == 1 && cards[0].Reason == LiveTake.KeptStatus && store.History.Count == 1 &&
                    store.History[0].InsertionStatus == LiveTake.KeptStatus && cards[0].Text == draft && cards[0].Text == store.History[0].Text &&
                    clip.PasteCalls == 0 && loop.Failures!.Current == null;
                if (emptyCase) {
                    check("PF18 live final reply " + scenario.Name,
                        listeners is [{ Listener: "whisper", Result: var reply }] &&
                        reply == (scenario == empty ? "empty" : "noteOnly") &&
                        backup == 1 && notifications.Count == 0 && kept == scenario.LiveWordsKept, null);
                } else if (listeners is [{ Listener: "whisper", Result: "empty" }]) {
                    check("PF18 no speech without a draft " + scenario.Name,
                        cards.Count == 0 && store.History.Count == 0 && clip.PasteCalls == 0 &&
                        notifications is ["No speech was found. Check the microphone and try again."], null);
                }
                check("PF18 shared " + scenario.Name, primary == expectedPrimary && backup == expectedBackup &&
                    (card.DisplayedRetry != null) == scenario.Card && !card.ExpiryTimerScheduled &&
                    (scenario.LiveWordsKept ? kept : cards.Count == 0) &&
                    (!scenario.Card || (store.History.Count == 0 && clip.PasteCalls == 0)),
                    $"primary={primary} backup={backup} card={card.DisplayedRetry != null} copy={cards.Count}");
            } finally { dir.Delete(true); }
        }
        check("PF18 accounts for every shared case", exceptions.Count == 0 && ran.Remove(unsaved.Name) && ran.Remove("partial capture and error") &&
            cases.Length == 31 && ran.Count == cases.Length - 3 && ran.Contains(empty.Name) && ran.Contains(note.Name), null);
        check("PF18 layer card has no keyboard or focus", CopyCardWindow.InputPolicy(true) == (false, 0), null);
        await TestDeleteGuardsAsync(check);
        await TestRetryLifetimeAsync(check);
        await TestRetryActionsAsync(check);
        await TestRetryHandoffAsync(check);
        await TestRetryReplayAsync(check);
        await TestRetryNotificationAsync(check);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static WeakReference QueueSamples(FailedRecordings queue)
    {
        var data = new float[32000];
        queue.Add(data, new Preferences { SpeechListener = "whisper" }, null);
        return new WeakReference(data);
    }

    internal static async Task TestDeleteGuardsAsync(Action<string, bool, string?> check)
    {
        var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(null),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("test")));
        using var manager = new LinuxSpeechManager(_ => throw new IOException(),
            (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "Example.")), "X64");
        using var queue = new FailedRecordings(manager, coord);
        QueueSamples(queue);
        queue.KeepUnsaved("Example.");
        var unsaved = queue.Current!;
        queue.Delete(unsaved.Version);
        queue.CloseResult(queue.Current!.Version);
        check("Delete on unsaved words cannot consume a recording", queue.Current?.CanTry == true, null);
        QueueSamples(queue);
        var button = queue.Current!;
        await queue.TryAsync(button.Version);
        var result = queue.Current!;
        queue.Delete(result.Version);
        queue.CloseResult(queue.Current!.Version);
        check("Delete on a result cannot consume the next recording", result.Words != null && queue.Current?.CanTry == true, null);
        bool Hit(RetryCard card) => CopyCardWindow.HitsDelete(card, 200, 195);
        check("X11 Delete is live only over a drawn button", Hit(button) && Hit(button with { CanTry = false, Busy = true })
            && !Hit(unsaved) && !Hit(result) && !Hit(button with { CanTry = false })
            && !Hit(result with { CanTry = true }) && !CopyCardWindow.HitsDelete(button, 310, 195), null);
    }

    static async Task TestRetryLifetimeAsync(Action<string, bool, string?> check)
    {
        var pending = new TaskCompletionSource<Func<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(null),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("test")),
            runHistoryWrite: write => { pending.SetResult(write); return release.Task; });
        using var manager = new LinuxSpeechManager(_ => throw new IOException(),
            (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "Example.")), "X64");
        using var queue = new FailedRecordings(manager, coord);
        var deleted = QueueSamples(queue);
        var next = QueueSamples(queue);
        queue.Delete(queue.Current!.Version);
        GC.Collect();
        check("PF18 Delete frees the head samples only", !deleted.IsAlive && next.IsAlive, null);
        var retry = queue.TryAsync(queue.Current!.Version);
        var write = await pending.Task.WaitAsync(TimeSpan.FromSeconds(3));
        queue.Delete(queue.Current!.Version);
        QueueSamples(queue);
        bool saved = write();
        release.SetResult(saved);
        await retry;
        check("PF18 Delete discards even an answer already awaiting the History thread",
            !saved && queue.Current is { CanTry: true, Words: null }, null);
        var quit = QueueSamples(queue);
        queue.Dispose();
        GC.Collect();
        check("PF18 quit frees queued samples", !quit.IsAlive, null);
        GC.KeepAlive(queue);

        int calls = 0;
        using var lost = new LinuxSpeechManager(_ => throw new IOException(),
            (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => {
                calls++;
                throw new EndOfStreamException();
            })), "X64");
        try { await lost.TranscribeAsync(new float[32000], new Preferences { SpeechListener = "whisper" }, default); }
        catch (Exception) { }
        check("PF18 lost-worker exclusions require a single real Whisper request", calls == 1, null);
    }

    static async Task TestRetryActionsAsync(Action<string, bool, string?> check)
    {
        var dir = Directory.CreateTempSubdirectory();
        try {
            var store = new StateStore(dir.FullName);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(null), new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("test")), stateStore: store);
            int calls = 0, copies = 0;
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var manager = new LinuxSpeechManager(_ => throw new IOException(),
                (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((pcm, _) => {
                    int n = Interlocked.Increment(ref calls);
                    if (n == 1) { started.SetResult(); finish.Task.GetAwaiter().GetResult(); }
                    if (n == 2) throw new IOException();
                    if (n == 3) return "";
                    return pcm[0] == 1 ? "Example." : "Other.";
                })), "X64");
            using var queue = new FailedRecordings(manager, coord);
            using var card = new CopyCardWindow(_ => true, (_, _, _, _, _) => throw new Exception(),
                () => {}, _ => Task.FromResult(++copies > 1), _ => Task.FromResult(false));
            var prefs = new Preferences { SpeechListener = "whisper", ActiveTemplateId = Guid.NewGuid() };
            prefs.Templates.Add(new() { Id = prefs.ActiveTemplateId.Value, Title = "Report", Sections = [new() { Title = "Details", IncludeFullDictation = true }] });
            queue.Add([1], prefs, "first");
            queue.Add([2], prefs, "second");
            queue.Add([3], prefs, "third");
            queue.Add([4], prefs, "fourth");
            card.Bind(queue);
            var first = card.DisplayedRetry!;
            check("PF18 fourth refused, three oldest retained", first.Notice.Contains("3 recordings") && first.Detail.Contains("Oldest first"), null);
            var busy = queue.TryAsync(first.Version);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            card.PressRetry(first.Version);
            card.PressDelete(first.Version);
            check("PF18 stale buttons cannot delete or duplicate", calls == 1 && card.DisplayedRetry!.Busy, null);
            queue.BeginTake();
            queue.EndTake();
            finish.SetResult();
            await busy;
            check("PF18 interrupted try resets without writing", store.History.Count == 0 && !card.DisplayedRetry!.Detail.Contains("Still"), null);
            for (int i = 0; i < 2; i++) {
                await queue.TryAsync(card.DisplayedRetry!.Version);
                check("PF18 failed or empty retry remains available", card.DisplayedRetry!.Detail.StartsWith("Still no words.") && store.History.Count == 0, null);
            }
            await queue.TryAsync(card.DisplayedRetry!.Version);
            check("PF18 recovery oldest only, template, one save, no copy", store.History.Count == 1 &&
                store.History[0].ApplicationName == "first" && store.History[0].Text.Contains("Details") &&
                store.History[0].Text.Contains("Example") && card.DisplayedRetry!.Words == store.History[0].Text && copies == 0, null);
            check("PF18 failed copy keeps the result", !await card.CopyWordsAsync() && card.DisplayedRetry?.Words != null, null);
            check("PF18 result names Copy and stays open after success", card.CopyName == "Copy the finished text" &&
                await card.CopyWordsAsync() && card.ButtonLabel == "Copied" && card.DisplayedRetry?.Words != null &&
                store.History.Count == 1, null);
            card.Close();
            check("PF18 closing the result advances", card.DisplayedRetry!.Detail.Contains("2 recordings"), null);
            card.PressDelete(card.DisplayedRetry!.Version);
            card.PressDelete(card.DisplayedRetry!.Version);
            check("PF18 delete drains queue", card.DisplayedRetry == null, null);
            var over = new float[FailedRecordings.Limit + 1];
            queue.Add(over, prefs, null);
            queue.Add(over, prefs, null);
            queue.EndTake();
            check("PF18 loss-only card offers close", card.DisplayedRetry is { CanClose: true, NoticeOnly: true,
                Title: "pFlow couldn't keep 2 recordings.", Detail: "There wasn't enough room for the whole recording." }, null);
            card.Close();
            check("PF18 closing loss notice clears queue state", queue.Current == null && card.DisplayedRetry == null, null);
            queue.Add(over, prefs, null);
            queue.EndTake();
            check("PF18 next loss starts at one", card.DisplayedRetry?.Title == "pFlow couldn't keep the last recording.", null);
            queue.BeginTake();
            card.Dismiss();
            queue.EndTake();
            check("PF18 a new take retires the notice", queue.Current == null && card.DisplayedRetry == null, null);
            queue.Add(new float[FailedRecordings.Limit], prefs, null);
            queue.EndTake();
            check("PF18 exactly 20 minutes retained", card.DisplayedRetry is { CanTry: true }, null);
            queue.Dispose();
            check("PF18 quit releases queue", queue.Current == null, null);
        } finally { dir.Delete(true); }
    }

    static async Task TestRetryHandoffAsync(Action<string, bool, string?> check)
    {
        var dir = Directory.CreateTempSubdirectory();
        try {
            var store = new StateStore(dir.FullName);
            var keys = new MockKeySource();
            using var trigger = new LinuxKeyTrigger(keys);
            var clip = new MockClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                new MutableWindowProvider(new ActiveWindowInfo("app", "app", "app", 500, 1001)),
                new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "app", senderPid: 500)),
                null, paste, store);
            var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var prefs = new Preferences { SpeechListener = "whisper", Sounds = false, Language = "en" };
            int calls = 0;
            string? originalLanguage = null;
            using var manager = new LinuxSpeechManager(_ => throw new IOException(),
                (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((pcm, language) => {
                    switch (Interlocked.Increment(ref calls)) {
                        case 1: throw new IOException();
                        case 2:
                            originalLanguage = language;
                            stalled.SetResult();
                            resume.Task.GetAwaiter().GetResult();
                            return "Stale.";
                        default: return pcm.Length == 32000 && pcm[0] == .25f ? "Current." : "Incomplete.";
                    }
                })), "X64");
            using var loop = new LinuxDictationLoop(trigger, new RecoveryAudio(Enumerable.Repeat(.25f, 32000).ToArray()),
                (_, _, _) => throw new InvalidOperationException(), coord, prefs, speech: manager);
            var queue = loop.Failures!;
            keys.Press(1000);
            await loop.LastWorkTask!;
            prefs.Language = "fr";
            keys.Release(1900);
            await loop.LastWorkTask!;
            var original = queue.Current!;
            var retry = queue.TryAsync(original.Version);
            await stalled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            try {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                keys.Press(3000);
                await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(2));
                bool hidden = queue.Current == null;
                keys.Release(3900);
                await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(2));
                check("PF18 new take finishes within 2s while retry remains stuck", hidden && sw.ElapsedMilliseconds < 2000 &&
                    store.History.Count == 1 && clip.PasteCalls == 1 && store.History[0].Text == "Current." && originalLanguage == "en",
                    $"ms={sw.ElapsedMilliseconds} writes={store.History.Count} pastes={clip.PasteCalls}");
            } finally { resume.TrySetResult(); }
            await retry;
            check("PF18 late worker cannot publish after interruption", queue.Current?.Detail == original.Detail && store.History.Count == 1, null);
        } finally { dir.Delete(true); }
    }

    static async Task TestRetryReplayAsync(Action<string, bool, string?> check)
    {
        var sizes = new List<int>();
        int fallback = 0;
        using var manager = new LinuxSpeechManager(
            _ => Task.FromResult<IParakeetEngine>(new Program.FakeParakeet(pcm => {
                sizes.Add(pcm.Length);
                return "Example.";
            })),
            (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => { fallback++; return ""; })), "X64");
        var samples = new float[182 * 16000];
        var (text, _) = await manager.RetryAsync(samples, new Preferences { Cleanup = false, Paragraphs = false }, default);
        check("PF18 serial replay beyond queue depth keeps all samples", sizes.Count == 7 && sizes.Sum() == samples.Length &&
            fallback == 0 && text.Split(' ').Length == 7, $"pieces={sizes.Count} backup={fallback}");
    }

    static async Task TestRetryNotificationAsync(Action<string, bool, string?> check)
    {
        var coord = new LinuxInsertionCoordinator(LinuxSessionKind.GnomeWayland, new MutableWindowProvider(null),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("test")));
        using var manager = new LinuxSpeechManager(_ => throw new IOException(),
            (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "Example.")), "X64");
        using var queue = new FailedRecordings(manager, coord);
        var notifier = new FakeCopyCardNotifier();
        int opens = 0, copies = 0;
        using var card = new CopyCardWindow(_ => false, (_, _, _, _, _) => opens++, () => {},
            _ => Task.FromResult(false), _ => Task.FromResult(++copies == 1), notifier);
        var prefs = new Preferences { SpeechListener = "whisper" };
        queue.Add([1], prefs, null);
        queue.Add([2], prefs, null);
        card.Bind(queue);
        var actions = notifier.Buttons;
        notifier.TapAction();
        check("PF18 pure GNOME failure has two actions, no focus or History claim",
            opens == 0 && actions.Count == 2 && actions.ContainsKey("Try again") && actions.ContainsKey("Delete recording") &&
            !notifier.Sent[0].Body.Contains("History") && !card.ExpiryTimerScheduled, null);
        actions["Delete recording"]();
        actions["Delete recording"]();
        check("PF18 old notification cannot delete twice", card.DisplayedRetry is { CanTry: true }, null);
        notifier.Buttons["Try again"]();
        for (int i = 0; i < 100 && card.DisplayedRetry?.Words == null; i++) await Task.Delay(10);
        check("PF18 no focus or words in result notification, honest save failure",
            opens == 0 && card.DisplayedRetry?.Words != null && notifier.Sent.Last().Body.StartsWith("Couldn't save") &&
            !notifier.Sent.Any(pair => pair.Body.Contains("Example")), null);
        notifier.TapAction();
        check("PF18 only explicit Show words opens recovered words for focused Copy",
            opens == 1 && await card.CopyWordsAsync() && copies == 1 && card.ButtonLabel == "Copied", null);
        card.Close();
        queue.Add(new float[FailedRecordings.Limit + 1], prefs, null);
        queue.EndTake();
        int closes = notifier.CloseCalls;
        bool hasClose = notifier.Buttons.TryGetValue("Close", out var close);
        close?.Invoke();
        check("PF18 no-X loss notice closes on its one action", hasClose && notifier.Buttons.Count == 1 &&
            queue.Current == null && !card.HasActiveNotification && notifier.CloseCalls > closes, null);
    }
}
