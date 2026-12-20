using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Tests;

[SupportedOSPlatform("linux")]
static class LiveCursorTests
{
    public static async Task RunAllAsync(Action<string, bool, string?> check)
    {
        await HeldEditorDeliveryAsync(check);
        TestSharedStateTable(check);
        await TestTerminalDraftAsync(check);
        await TestTerminalTableAsync(check);
        TestFocusFollowsPointerParsing(check);
        await TestGnomeEligibilityAndClearBeforeDeliverAsync(check);
        await TestStoppedAfterClearAndL5InputAsync(check);
        await TestClearTimeoutRefusesComposingAsync(check);
        await TestInterruptedCommitAsync(check);
        await TestLeftoverLoggedWordFreeOnceAsync(check);
        await TestL2BackupPreviewFallbacksAsync(check);
        await TestGnomeInputSourceSwitcherLifecycleAsync(check);
        await TestCancelClearsLiveAndRestoresSourceAsync(check);
        await TestCancelFollowedImmediatelyByNewTakeAsync(check);
        await TestPerTakeTokenOnRealBridgeSocketAsync(check);
        await TestHyprlandFocusPidProgramMatchingAsync(check);
    }

    internal static async Task HeldEditorDeliveryAsync(Action<string, bool, string?> check)
    {
        foreach (string outcome in new[] { "plain", "consumed", "modified", "unobserved" }) {
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "fcitx5", true, false, false, "gedit", "", "", PreeditSupported: true)
            };
            var clip = new ConsistencyTests.MockClipboardBackend();
            clip.Seed("Original");
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                new StaticWindowProvider(new ActiveWindowInfo("gedit", "gedit", "gedit", 810, 55)),
                new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")), ime, paste,
                armL5: (_, _, _) => Task.FromResult(true), disarmL5: _ => Task.FromResult(true),
                isFocusFollowsPointer: () => false, isTapToClickEnabled: () => false);
            var (_, cap) = await coord.BeginTakeWithCaptureAsync(default, true);
            var cursor = cap!.LiveSession!;
            await cursor.OnLiveUpdateAsync("Draft", default);
            var keys = new Input.HeldEditorKeys();
            keys.Press("editor_return");
            if (outcome == "consumed") keys.Confirm("editor_return");
            if (outcome is "plain" or "modified") ime.RaiseEnded(outcome == "plain" ? "editor_return" : "key", false);
            cursor.OnUserInputL5("key");
            await cursor.OnLiveUpdateAsync("Stale draft", default);
            check($"{outcome} Enter never commits or redraws the old draft",
                ime.PreeditTexts.SequenceEqual(["Draft"]) && ime.CommitTexts.Count == 0 && clip.PasteCalls == 0, null);
            var result = await coord.FinishTakeAsync("Final.", new Preferences(), default,
                capture: cap, editorKeyUnconfirmed: !keys.Safe(cursor.PlainKey));
            bool deliver = outcome is "plain" or "consumed";
            check($"{outcome} Enter only pastes once with proof, otherwise offers Copy",
                result.Inserted == deliver && clip.PasteCalls == (deliver ? 1 : 0) && ime.CommitTexts.Count == 0 &&
                (deliver ? result.CopyCard == null : result.CopyCard?.Text == "Final."), null);
        }
    }

    internal static async Task TestTerminalDraftAsync(Action<string, bool, string?> check)
    {
        foreach (var app in new[] { "foot", "gedit" }) {
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "fcitx5", true, false, false, app, "", "", PreeditSupported: true)
            };
            var clipboard = new ConsistencyTests.MockClipboardBackend();
            clipboard.Seed("Original");
            using var inserter = new GuardedPasteInserter(clipboard, autoTick: false);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                new StaticWindowProvider(new ActiveWindowInfo(app, app, app, 810, 55)),
                new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")), ime, inserter);
            var audio = new SimpleLoopAudioSource();
            var keys = new SimpleKeySource();
            using var trigger = new PFlow.Linux.Input.LinuxKeyTrigger(keys);
            using var loop = new LinuxDictationLoop(trigger, audio, (_, _, _) => Task.FromResult(
                new Speech.DictationResult("Finished.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 10)),
                coord, new Preferences { LiveTextMode = "off", Sounds = false },
                liveRecognizerFunc: (req, _, _, _) => Task.FromResult(new LiveWorkerProtocol.Response(req.Session,
                    req.Sequence, [new WhisperWindowSegment(0, 1000, "Silver clouds", 0.0)], null, 10.0)));
            var preview = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finished = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            loop.TakeFinished += outcome => finished.TrySetResult(outcome);
            loop.LiveTextUpdated += _ => preview.TrySetResult();
            keys.FireDown(1000);
            await Task.Delay(100);
            audio.EmitChunk(Enumerable.Range(0, 24000).Select(i => 0.25f * MathF.Sin(i * 0.1f)).ToArray());
            await Task.WhenAny(preview.Task, Task.Delay(1500));
            check($"Off shows no draft or preview ({app})",
                !preview.Task.IsCompleted && ime.CallOrder.Count == 0 && clipboard.PasteCalls == 0, null);
            keys.FireUp(2610);
            var outcome = await finished.Task.WaitAsync(TimeSpan.FromSeconds(4));
            check($"Off pastes once on release ({app})", outcome.Inserted && clipboard.PasteCalls == 1 &&
                clipboard.TerminalShortcut == (app == "foot") && !preview.Task.IsCompleted, null);
        }

        string paragraph = string.Concat(Enumerable.Repeat("Blue river. Green field. ", 6)) + "🌻";
        var (shortened, cut) = LinuxLiveCursorSession.TerminalTail(paragraph, 0);
        var (next, kept) = LinuxLiveCursorSession.TerminalTail(paragraph + "!", cut);
        check("Terminal tail keeps its cut and preserves emoji", cut > 0 && kept == cut &&
            shortened.EndsWith("🌻") && next == shortened + "!", null);
        foreach (string glyph in new[] { "🌻", "e\u0301", "👩‍💻", "🇩🇪" }) {
            string repeated = string.Concat(Enumerable.Repeat(glyph, 40));
            var folded = LinuxLiveCursorSession.TerminalTail(repeated, 0);
            int width = Encoding.UTF8.GetByteCount(glyph);
            check($"Terminal tail cuts between whole graphemes ({width})",
                folded.Cut > 0 && folded.Cut % width == 0 &&
                folded.Text == "… " + repeated[(folded.Cut / width * glyph.Length)..], null);
        }
        check("Terminal draft occupies one line", LinuxLiveCursorSession.TerminalTail("one\ntwo\tthree", 0).Text ==
            "one two three", null);

        foreach (string mode in new[] { "live", "timeout", "error", "uncleared", "alacritty", "kitty", "ghostty", "lost", "mid-clear", "unconfirmed", "foreign", "guard", "no-focus", "selection", "embedded", "no-preedit" }) {
            bool live = mode is "live" or "timeout" or "error" or "uncleared" or "alacritty" or "kitty" or "lost" or "mid-clear";
            string app = mode is "alacritty" or "kitty" or "ghostty" ? mode : "foot";
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "fcitx5", mode != "no-focus", false, true,
                    mode == "foreign" ? "firefox" : app, "", "", PreeditSupported: mode != "no-preedit",
                    HasSelection: mode == "selection"),
                BeginAckOverride = mode == "unconfirmed" ? new ImeAck(false, "no_focus") : null,
                ClearAck = mode switch {
                    "timeout" => new ImeAck(false, "timeout"),
                    "error" => new ImeAck(false, "disconnected"),
                    "uncleared" => new ImeAck(true, null, Cleared: false),
                    _ => new ImeAck(true, null, Cleared: true)
                }
            };
            var preview = new List<string>();
            var clip = new ConsistencyTests.MockClipboardBackend();
            clip.Seed("Original");
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                new StaticWindowProvider(new ActiveWindowInfo(app, app, app, 888, 55)),
                new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none") with {
                    ElementClass = mode == "embedded" ? "xterm-helper-textarea" : null }),
                ime, paste, onCopyCard: _ => { }, armL5: (_, _, _) => Task.FromResult(mode != "guard"),
                disarmL5: _ => Task.FromResult(true), isFocusFollowsPointer: () => false, isTapToClickEnabled: () => false);
            var (_, cap) = await coord.BeginTakeWithCaptureAsync(default, true, onPreviewText: preview.Add);
            var session = cap!.LiveSession!;
            await session.OnLiveUpdateAsync("First draft", default);
            string draft = string.Concat(Enumerable.Repeat("Silver clouds ", 28)) + "river";
            await session.OnLiveUpdateAsync(draft, default);
            check($"Terminal chooses one draft surface at key-down ({mode})",
                live ? ime.PreeditTexts.Count == 2 && preview.Count == 0 && ime.PreeditTexts[0] == "First draft"
                     : ime.PreeditTexts.Count == 0 && preview.Count == 2, null);
            if (!live) { await coord.CancelTakeAsync(default, cap); continue; }
            string tail = ime.PreeditTexts.LastOrDefault() ?? "";
            check("Terminal folds only the draft", tail.StartsWith("… ") && tail.EndsWith("river") &&
                Encoding.UTF8.GetByteCount(tail) <= 38 && clip.PasteCalls == 0, null);
            if (mode is "lost" or "mid-clear") {
                if (mode == "lost") session.OnServiceCompositionEnded("focus", leftover: false);
                else session.OnUserInputL5("key");
                await session.OnLiveUpdateAsync("Late update", default);
                check("A terminal never opens a second draft surface", preview.Count == 0 && ime.PreeditTexts.Count == 2, null);
                var delivered = await coord.FinishTakeAsync(draft, new Preferences(), default, capture: cap);
                check($"Confirmed mid-take clear permits one final paste ({mode})",
                    delivered.Inserted && clip.PasteCalls == 1 && clip.TerminalShortcut && ime.CommitTexts.Count == 0, null);
                continue;
            }
            var clear = new TaskCompletionSource<ImeAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            ime.ClearDelayTask = clear.Task;
            var finish = coord.FinishTakeAsync(draft, new Preferences(), default, capture: cap);
            await Task.WhenAny(ime.ClearRequested.Task, finish, Task.Delay(1000));
            check($"No paste before terminal clear acknowledgement ({mode})",
                ime.ClearRequested.Task.IsCompleted && !finish.IsCompleted && clip.PasteCalls == 0, null);
            clear.SetResult(ime.ClearAck);
            var outcome = await finish;
            if (mode is "timeout" or "error" or "uncleared") {
                check($"A failed terminal clear shows the copy card without pasting ({mode})",
                    !outcome.Inserted && outcome.CopyCard?.Text == draft && clip.PasteCalls == 0 && ime.CommitTexts.Count == 0, null);
                check("Unconfirmed clear offers Copy without a paste instruction",
                    outcome.CopyCard is { AfterCopy: "", Reason: NoTypePlaces.Terminal } &&
                    UI.CopyCardWindow.CardLines(Delivery.ComposingStatus, DeliveryCard.ClipboardPaste).Hint == "Press Ctrl+V", null);
                continue;
            }
            check($"Terminal clears preedit then pastes full text once ({mode})", outcome.Inserted &&
                ime.CallOrder.Contains("clear") && ime.CommitTexts.Count == 0 && clip.PasteCalls == 1 &&
                clip.TerminalShortcut && clip.LastPastedText == draft && preview.Count == 0, null);
        }
    }

    internal static async Task TestTerminalTableAsync(Action<string, bool, string?> check)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(FindSharedStateTable()));
        var table = doc.RootElement.GetProperty("terminals");
        var defaults = table.GetProperty("defaults");
        static void RequireKeys(JsonElement item, params string[] keys)
        {
            foreach (var field in item.EnumerateObject())
                if (!keys.Contains(field.Name)) throw new InvalidDataException("Unknown terminal field " + field.Name);
        }
        RequireKeys(table, "rule", "tail", "maxBytes", "routes", "defaults", "payloads", "utf16Payloads", "marks");
        string[] fields = ["live", "qualified", "guard", "key", "blocked", "password", "remote", "cancel", "marked", "clear"];
        RequireKeys(defaults, fields);
        int max = table.GetProperty("maxBytes").GetInt32();
        check("Shared terminal budget", max == TerminalText.MaxBytes, null);
        foreach (var mark in table.GetProperty("marks").EnumerateArray()) {
            RequireKeys(mark, "full", "prevCut", "shown", "cut");
            var (text, cut) = LinuxLiveCursorSession.TerminalTail(mark.GetProperty("full").GetString()!,
                mark.GetProperty("prevCut").GetInt32());
            check("Shared terminal mark and sticky cut", text == mark.GetProperty("shown").GetString() &&
                cut == mark.GetProperty("cut").GetInt32() && Encoding.UTF8.GetByteCount(text) <= max, null);
        }

        var dir = Directory.CreateTempSubdirectory();
        try {
            var history = new StateStore(dir.FullName);
            foreach (var row in table.GetProperty("routes").EnumerateArray()) {
                RequireKeys(row, [.. fields, "name", "draft", "pastes"]);
                JsonElement Read(string name) => row.TryGetProperty(name, out var field) ? field : defaults.GetProperty(name);
                bool Flag(string name) => Read(name).GetBoolean();
                string name = row.GetProperty("name").GetString()!;
                string app = !Flag("key") ? "xterm" : Flag("qualified") ? "foot" : "ghostty";
                string cls = Flag("remote") ? "TscShellContainerClass" : app;
                var ime = new RecordingImeBridge {
                    State = new ImeFocusState(true, "fcitx5", true, Flag("password"), true, app, "", "", PreeditSupported: true),
                    ClearAck = Read("clear").GetString() switch {
                        "none" when !Flag("marked") => new(true, null, Cleared: true),
                        "empty" when Flag("marked") => new(true, null, Cleared: true),
                        "timeout" when Flag("marked") => new(false, "timeout"),
                        "leftover" when Flag("marked") => new(true, null, Cleared: true, Leftover: true),
                        _ => throw new InvalidDataException(name)
                    }
                };
                var clip = new ConsistencyTests.MockClipboardBackend();
                clip.Seed("Canary\nSecond line");
                using var paste = new GuardedPasteInserter(clip, autoTick: false);
                var preview = new List<string>();
                var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                    new StaticWindowProvider(new ActiveWindowInfo(app, cls, app, 888, 55)),
                    new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none") with {
                        ElementClass = Flag("blocked") ? "xterm-helper-textarea" : null }),
                    ime, paste, stateStore: history, armL5: (_, _, _) => Task.FromResult(Flag("guard")),
                    disarmL5: _ => Task.FromResult(true), isFocusFollowsPointer: () => false, isTapToClickEnabled: () => false);
                var (allowed, cap) = await coord.BeginTakeWithCaptureAsync(default, Flag("live"), onPreviewText: preview.Add);
                string draft = cap?.LiveSession?.Phase switch {
                    null or LiveCursorPhase.Off => "off",
                    LiveCursorPhase.Stopped => "preview",
                    LiveCursorPhase.Showing => "mark",
                    _ => throw new InvalidDataException(name)
                };
                if (Flag("marked") || draft == "preview")
                    await cap!.LiveSession!.OnLiveUpdateAsync("one\r\ntwo", default);
                int before = history.History.Count;
                InsertionOutcome? result = null;
                if (allowed && Flag("cancel")) await coord.CancelTakeAsync(default, cap);
                else if (allowed) result = await coord.FinishTakeAsync("one\ntwo", new Preferences(), default, capture: cap);
                int count = row.GetProperty("pastes").GetInt32();
                check($"Shared terminal route {name}", allowed != Flag("password") &&
                    draft == row.GetProperty("draft").GetString() && clip.PasteCalls == count &&
                    ime.CommitTexts.Count == 0 && (count == 1 ? result?.Inserted == true &&
                    clip.TerminalShortcut && clip.LastPastedText == "one two" :
                    result == null ? history.History.Count == before : result.CopyCard?.Text == (Flag("remote") ? "one\ntwo" : "one two")) &&
                    (!Flag("remote") || result?.CopyCard is { Reason: NoTypePlaces.Remote, AfterCopy: "" }) &&
                    preview.Count == (draft == "preview" ? 1 : 0) &&
                    (Flag("marked") ? ime.PreeditTexts.SequenceEqual(["one two"]) && ime.CallOrder.Contains("clear")
                        : ime.PreeditTexts.Count == 0), $"draft={draft}, pastes={clip.PasteCalls}");
            }
            foreach (string group in new[] { "payloads", "utf16Payloads" }) {
                foreach (var row in table.GetProperty(group).EnumerateArray()) {
                    RequireKeys(row, "input", "paste");
                    string? Value(JsonElement item) => item.ValueKind == JsonValueKind.Null ? null :
                        group == "payloads" ? item.GetString() :
                        new string(item.EnumerateArray().Select(n => checked((char)n.GetInt32())).ToArray());
                    string input = Value(row.GetProperty("input"))!;
                    string? expected = Value(row.GetProperty("paste"));
                    var clip = new ConsistencyTests.MockClipboardBackend();
                    clip.Seed("Original");
                    using var paste = new GuardedPasteInserter(clip, autoTick: false);
                    var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                        new StaticWindowProvider(new ActiveWindowInfo("foot", "foot", "foot", 888, 55)),
                        new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")), null, paste, stateStore: history);
                    await coord.BeginTakeAsync(default);
                    var result = await coord.FinishTakeAsync(input, new Preferences { CopyDictationToClipboard = true }, default);
                    // Check UTF-16 at the backend boundary, before Wayland encodes bytes.
                    check($"Shared terminal {group}", result.Inserted == (expected != null) &&
                        clip.LastInstalled == expected && clip.PasteCalls == (expected == null ? 0 : 1) &&
                        (expected == null || history.History[0].Text == input &&
                        clip.CurrentText() == Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(expected))), null);
                }
            }
        } finally { dir.Delete(true); }
    }

    static void TestSharedStateTable(Action<string, bool, string?> check)
    {
        string tablePath = FindSharedStateTable();
        using var doc = JsonDocument.Parse(File.ReadAllText(tablePath));
        var rawConstants = doc.RootElement.GetProperty("constants");
        var constants = rawConstants.TryGetProperty("all", out var allConst) ? allConst : rawConstants;

        check("live-cursor shared constants match PFlow.Core",
            constants.GetProperty("ackTimeoutMs").GetInt32() == LiveCursorState.AckTimeoutMs
            && constants.GetProperty("clearTimeoutMs").GetInt32() == LiveCursorState.ClearTimeoutMs
            && (!constants.TryGetProperty("l5ClearHoldMs", out var l5Hold) || l5Hold.GetInt32() == LiveCursorState.L5ClearHoldMs)
            && constants.GetProperty("maxBytes").GetInt32() == LiveCursorState.DefaultMaxBytes,
            null);

        int tableCases = 0;
        int tableSteps = 0;
        foreach (var testCase in doc.RootElement.GetProperty("cases").EnumerateArray()) {
            string caseName = testCase.GetProperty("name").GetString()!;
            var machine = new LiveCursorState();
            int stepIndex = 0;
            foreach (var step in testCase.GetProperty("steps").EnumerateArray()) {
                var ev = ParseEvent(step);
                var actions = machine.Handle(ev);
                string wantState = step.GetProperty("expectState").GetString()!;
                string gotState = machine.Phase.ToString().ToLowerInvariant();
                var wantActions = step.GetProperty("expectActions").EnumerateArray().Select(e => e.GetString()!).ToArray();
                var gotActions = actions.Select(FormatAction).ToArray();
                check($"shared-table {caseName}[{stepIndex}] state",
                    gotState == wantState,
                    $"got={gotState} want={wantState}");
                check($"shared-table {caseName}[{stepIndex}] actions",
                    gotActions.SequenceEqual(wantActions),
                    $"got=[{string.Join(',', gotActions)}] want=[{string.Join(',', wantActions)}]");
                stepIndex++;
                tableSteps++;
            }
            tableCases++;
        }

        check("shared live-cursor state table runs all 35 rows",
            tableCases == 35 && tableSteps >= 100,
            $"cases={tableCases} steps={tableSteps}");
    }

    static void TestFocusFollowsPointerParsing(Action<string, bool, string?> check)
    {
        check("ffp hyprland follow_mouse=0 is false", !FocusFollowsPointerProbe.ParseHyprlandFollowMouse("{\"int\": 0}"), null);
        check("ffp hyprland follow_mouse=1 is true", FocusFollowsPointerProbe.ParseHyprlandFollowMouse("{\"int\": 1}"), null);
        check("ffp hyprland follow_mouse=2 is false", !FocusFollowsPointerProbe.ParseHyprlandFollowMouse("{\"int\": 2}"), null);
        check("ffp hyprland follow_mouse=3 is false", !FocusFollowsPointerProbe.ParseHyprlandFollowMouse("{\"int\": 3}"), null);
        check("ffp gnome click is false", !FocusFollowsPointerProbe.ParseGnomeFocusMode("'click'\n"), null);
        check("ffp gnome sloppy is true", FocusFollowsPointerProbe.ParseGnomeFocusMode("'sloppy'\n"), null);
        check("ffp gnome mouse is true", FocusFollowsPointerProbe.ParseGnomeFocusMode("'mouse'\n"), null);
    }

    static async Task TestGnomeEligibilityAndClearBeforeDeliverAsync(Action<string, bool, string?> check)
    {
        var ime = new RecordingImeBridge {
            State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true)
        };
        var previewSeen = new List<string>();
        int armedThreshold = -1;
        int disarmCount = 0;

        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new StaticWindowProvider(null),
            new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 4242)),
            imeBridge: ime,
            isFocusFollowsPointer: () => false,
            armL5: (px, _, _) => { armedThreshold = px; return Task.FromResult(true); },
            disarmL5: _ => { disarmCount++; return Task.FromResult(true); });

        var (allowed, cap) = await coord.BeginTakeWithCaptureAsync(
            CancellationToken.None, liveEnabled: true, triggerEvdevKey: 97, onPreviewText: previewSeen.Add);

        check("gnome eligible live take starts", allowed && cap?.LiveSession != null, null);
        check("gnome eligible live cursor phase is Showing", cap!.LiveSession!.Phase == LiveCursorPhase.Showing, $"phase={cap.LiveSession.Phase}");
        check("gnome click-to-focus arms L5 with motion=0", armedThreshold == 0, $"px={armedThreshold}");

        await cap.LiveSession.OnLiveUpdateAsync("Hello world", CancellationToken.None);
        await cap.LiveSession.OnLiveUpdateAsync("Hello world today", CancellationToken.None);

        check("live updates sent to cursor, preview stays 0",
            ime.PreeditTexts.Count == 2 && previewSeen.Count == 0,
            $"preedits={ime.PreeditTexts.Count} preview={previewSeen.Count}");

        var outcome = await coord.FinishTakeAsync("Hello world today.", new Preferences(), CancellationToken.None, capture: cap);
        check("gnome finish delivers once", outcome.Inserted && ime.CommitTexts.Count == 1, $"inserted={outcome.Inserted} commits={ime.CommitTexts.Count}");

        // Mutant #1 guard: clear MUST happen strictly before commit!
        int clearIdx = ime.CallOrder.IndexOf("clear");
        int commitIdx = ime.CallOrder.IndexOf("commit");
        check("mutant-1 clear-before-deliver ordering strictly enforced",
            clearIdx >= 0 && commitIdx > clearIdx,
            $"order=[{string.Join(',', ime.CallOrder)}]");
        check("L5 disarmed on finish", disarmCount >= 1, $"disarms={disarmCount}");
    }

    static async Task TestStoppedAfterClearAndL5InputAsync(Action<string, bool, string?> check)
    {
        var ime = new RecordingImeBridge {
            State = new ImeFocusState(true, "fcitx5", true, false, false, "chromium", "", "", PreeditSupported: true)
        };
        var previewSeen = new List<string>();
        int armedThreshold = -1;
        bool armedTouch = false;

        var beginAck = await ime.BeginTakeAsync(97u, CancellationToken.None);
        var session = new LinuxLiveCursorSession(
            LinuxSessionKind.HyprlandWlroots,
            ime,
            onPreviewText: previewSeen.Add,
            armL5: (px, touch, _) => { armedThreshold = px; armedTouch = touch; return Task.FromResult(true); },
            disarmL5: _ => Task.FromResult(true),
            isFocusFollowsPointer: () => true,
            isTapToClickEnabled: () => true,
            takeNonce: beginAck.Nonce);

        var facts = new LiveCursorStartFacts(
            LiveEnabled: true, ServiceRegistered: true, HasFocusReport: true,
            FrontWindow: 10, FrontPid: 500, FocusWindow: 10, FocusPid: 500,
            CanCompose: true, IsPassword: false, HasSelection: false,
            OtherComposing: false, ReadOnly: false, StartChecksPassed: true, ImeComposing: false);

        var lost = new RecordingImeBridge();
        var token = (await lost.BeginTakeAsync(97, default)).Nonce;
        var backup = new List<string>();
        using (var rejected = new LinuxLiveCursorSession(LinuxSessionKind.HyprlandWlroots, lost,
            armL5: (_, _, _) => Task.FromResult(false), onPreviewText: backup.Add, takeNonce: token)) {
            await rejected.BeginAsync(facts, true, default);
            await rejected.OnLiveUpdateAsync("sample", default);
            check("rejected input watch uses only preview", lost.PreeditTexts.Count == 0 && backup.Count == 1, null);
        }
        var delayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var watched = new LinuxLiveCursorSession(LinuxSessionKind.HyprlandWlroots, lost,
            armL5: (_, _, _) => Task.FromResult(true), disarmL5: _ => delayed.Task, takeNonce: token)) {
            await watched.BeginAsync(facts, true, default);
            string longMark = string.Concat(Enumerable.Repeat("café ", 900));
            await watched.OnLiveUpdateAsync(longMark, default);
            await watched.OnLiveUpdateAsync(longMark + "end", default);
            check("sticky bounded UTF-8 marks", lost.PreeditTexts.Count == 2 && lost.PreeditTexts[0].StartsWith("… ") &&
                lost.PreeditTexts[1] == lost.PreeditTexts[0] + "end" && Encoding.UTF8.GetByteCount(lost.PreeditTexts[1]) <= 3500, null);
            var finishing = watched.PrepareForDeliveryAsync(default);
            check("release sends clear before delayed disarm", !finishing.IsCompleted && lost.CallOrder.Contains("clear"), null);
            delayed.SetResult(true);
            await finishing;
        }
        await session.BeginAsync(facts, serviceAttached: true, CancellationToken.None);
        check("ffp Hyprland arms L5 with 16px motion threshold and touchIsClick=true", armedThreshold == 16 && armedTouch, $"px={armedThreshold} touch={armedTouch}");
        check("tap-to-click parsers treat unreadable as on and explicit false/0 as off",
            FocusFollowsPointerProbe.ParseHyprlandTapToClick(null) &&
            FocusFollowsPointerProbe.ParseHyprlandTapToClick("{\"int\":1}") &&
            !FocusFollowsPointerProbe.ParseHyprlandTapToClick("{\"int\":0}") &&
            FocusFollowsPointerProbe.ParseHyprlandTapToClick("{\"option\":\"input:touchpad:tap-to-click\",\"bool\":true,\"set\":true}") &&
            !FocusFollowsPointerProbe.ParseHyprlandTapToClick("{\"option\":\"input:touchpad:tap-to-click\",\"bool\":false,\"set\":true}") &&
            FocusFollowsPointerProbe.ParseGnomeTapToClick(null) &&
            FocusFollowsPointerProbe.ParseGnomeTapToClick("true") &&
            !FocusFollowsPointerProbe.ParseGnomeTapToClick("false"),
            null);

        await session.OnLiveUpdateAsync("First live phrase", CancellationToken.None);
        check("initial live word shown at cursor", ime.PreeditTexts.Count == 1 && previewSeen.Count == 0, null);

        // User clicks or moves mouse across window -> L5 fires -> Stopped immediately!
        session.OnUserInputL5("motion");
        await Task.Delay(30);

        check("mutant-2 phase becomes Stopped immediately on L5", session.Phase == LiveCursorPhase.Stopped, $"phase={session.Phase}");
        check("mutant-2 clear sent on L5", ime.CallOrder.Contains("clear"), $"order=[{string.Join(',', ime.CallOrder)}]");

        // Late live update AFTER L5 clear must NEVER send another preedit; routes to backup preview only.
        await session.OnLiveUpdateAsync("Second phrase after click", CancellationToken.None);
        check("mutant-2 no preedit sent after Stopped", ime.PreeditTexts.Count == 1, $"preedits={ime.PreeditTexts.Count}");
        check("backup preview receives words after Stopped", previewSeen.Any(s => s.Contains("Second phrase")), $"preview={previewSeen.Count}");

        // L5 key race: OnUserInputL5("key") arrives just before service's clean ended(reason="key", leftover=false) -> must NOT refuse Composing!
        {
            var slowClear = new TaskCompletionSource<ImeAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            var raceIme = new RecordingImeBridge {
                State = new ImeFocusState(true, "fcitx5", true, false, false, "firefox", "", "", PreeditSupported: true),
                ClearDelayTask = slowClear.Task,
            };
            var b2 = await raceIme.BeginTakeAsync(97u, CancellationToken.None);
            using var s2 = new LinuxLiveCursorSession(LinuxSessionKind.HyprlandWlroots, raceIme, armL5: (_, _, _) => Task.FromResult(true), takeNonce: b2.Nonce);
            await s2.BeginAsync(facts, serviceAttached: true, CancellationToken.None);
            await s2.OnLiveUpdateAsync("Typing live", CancellationToken.None);
            s2.OnUserInputL5("key");
            s2.OnServiceCompositionEnded("key", leftover: false);
            slowClear.SetResult(new ImeAck(true, null, Cleared: true));
            var rel2 = await s2.PrepareForDeliveryAsync(CancellationToken.None);
            check("L5 key followed immediately by service ended(key, leftover=false) does not refuse Composing",
                !rel2.RefuseComposing && !rel2.Leftover, $"refuse={rel2.RefuseComposing} leftover={rel2.Leftover}");
        }

        // L5 button followed by IBus GTK reset(leftover=false) while already Stopped -> no false leftover;
        // real Qt reset(leftover=true) while Stopped MUST still record leftover!
        {
            var slowClear3 = new TaskCompletionSource<ImeAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            var raceIme3 = new RecordingImeBridge {
                State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true),
                ClearDelayTask = slowClear3.Task,
            };
            var b3 = await raceIme3.BeginTakeAsync(97u, CancellationToken.None);
            using var s3 = new LinuxLiveCursorSession(LinuxSessionKind.GnomeWayland, raceIme3, armL5: (_, _, _) => Task.FromResult(true), takeNonce: b3.Nonce);
            await s3.BeginAsync(facts, serviceAttached: true, CancellationToken.None);
            await s3.OnLiveUpdateAsync("Clicking live", CancellationToken.None);
            s3.OnUserInputL5("button");
            s3.OnServiceCompositionEnded("reset", leftover: false);
            slowClear3.SetResult(new ImeAck(true, null, Cleared: true));
            var rel3 = await s3.PrepareForDeliveryAsync(CancellationToken.None);
            check("L5 button followed by IBus GTK reset(leftover=false) does not record false leftover",
                !rel3.RefuseComposing && !rel3.Leftover, $"refuse={rel3.RefuseComposing} leftover={rel3.Leftover}");

            var slowClear4 = new TaskCompletionSource<ImeAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            var raceIme4 = new RecordingImeBridge {
                State = new ImeFocusState(true, "fcitx5", true, false, false, "python3", "", "", PreeditSupported: true),
                ClearDelayTask = slowClear4.Task,
            };
            var b4 = await raceIme4.BeginTakeAsync(97u, CancellationToken.None);
            using var s4 = new LinuxLiveCursorSession(LinuxSessionKind.HyprlandWlroots, raceIme4, armL5: (_, _, _) => Task.FromResult(true), takeNonce: b4.Nonce);
            await s4.BeginAsync(facts, serviceAttached: true, CancellationToken.None);
            await s4.OnLiveUpdateAsync("Clicking live qt", CancellationToken.None);
            s4.OnUserInputL5("button");
            s4.OnServiceCompositionEnded("reset", leftover: true);
            slowClear4.SetResult(new ImeAck(true, null, Cleared: true));
            var rel4 = await s4.PrepareForDeliveryAsync(CancellationToken.None);
            check("L5 button followed by reset(leftover=true) records real leftover",
                !rel4.RefuseComposing && rel4.Leftover, $"refuse={rel4.RefuseComposing} leftover={rel4.Leftover}");
        }
    }

    static async Task TestInterruptedCommitAsync(Action<string, bool, string?> check)
    {
        var dir = Directory.CreateTempSubdirectory();
        try {
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true),
                CommitAck = new ImeAck(false, "incomplete_bytes_sent_3000")
            };
            var cards = new List<CopyCardOffer>();
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland, new StaticWindowProvider(null),
                new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 4242)),
                imeBridge: ime, stateStore: new StateStore(dir.FullName), onCopyCard: cards.Add,
                armL5: (_, _, _) => Task.FromResult(true));
            var (_, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true);
            string full = new string('A', 6000) + ".";
            var result = await coord.FinishTakeAsync(full, new Preferences(), CancellationToken.None, capture: cap);
            check("partial commit refuses without resending", !result.Inserted &&
                result.Refusal == DeliveryRefusal.KeysBlocked && ime.CommitTexts.Count == 1, null);
            check("partial commit offers the full take once", cards.Count == 1 && cards[0].Text == full, null);
            var saved = new StateStore(dir.FullName).History;
            check("partial commit retains the full take once", result.SavedToHistory &&
                saved.Count == 1 && saved[0].Text == full, null);
        } finally { dir.Delete(true); }
    }

    static async Task TestClearTimeoutRefusesComposingAsync(Action<string, bool, string?> check)
    {
        var ime = new RecordingImeBridge {
            State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true),
            ClearAck = new ImeAck(false, "timeout", Cleared: false),
        };
        var cards = new List<CopyCardOffer>();
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new StaticWindowProvider(null),
            new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 4242)),
            armL5: (_, _, _) => Task.FromResult(true), imeBridge: ime,
            onCopyCard: cards.Add);

        var (allowed, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true);
        check("clear-timeout setup started", allowed && cap?.LiveSession != null, null);
        await cap!.LiveSession!.OnLiveUpdateAsync("Stuck draft", CancellationToken.None);

        var outcome = await coord.FinishTakeAsync("Finished text.", new Preferences(), CancellationToken.None, capture: cap);
        check("unconfirmed clear triggers refusal 6 (Composing) and delivers nothing",
            !outcome.Inserted && outcome.Refusal == DeliveryRefusal.Composing && ime.CommitTexts.Count == 0 && cards.Count == 1,
            $"inserted={outcome.Inserted} refusal={outcome.Refusal} commits={ime.CommitTexts.Count} cards={cards.Count}");
    }

    static async Task TestLeftoverLoggedWordFreeOnceAsync(Action<string, bool, string?> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "pflow-live-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try {
            var diag = new DiagnosticRecorder();
            var log = TroubleshootingLog.Start(tmpDir, true, diag);
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "ibus", true, false, false, "chromium", "", "", PreeditSupported: true),
                ClearAck = new ImeAck(true, null, Cleared: true, Leftover: true),
            };
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new StaticWindowProvider(null),
                new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "chromium", senderPid: 700)),
                armL5: (_, _, _) => Task.FromResult(true), imeBridge: ime,
                log: log);

            var (_, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true);
            await cap!.LiveSession!.OnLiveUpdateAsync("SECRET_BANANA_WORDS", CancellationToken.None);
            var outcome = await coord.FinishTakeAsync("SECRET_BANANA_FINAL.", new Preferences(), CancellationToken.None, capture: cap);

            string? logFile = Directory.GetFiles(Path.Combine(tmpDir, "Logs")).FirstOrDefault();
            string logText = logFile != null ? File.ReadAllText(logFile) : "";
            int leftoverCount = logText.Split("live leftover=1", StringSplitOptions.None).Length - 1;
            check("leftover still delivers once and logs leftover=1 once without words",
                outcome.Inserted && leftoverCount == 1 && !logText.Contains("SECRET_BANANA"),
                $"inserted={outcome.Inserted} leftoverCount={leftoverCount}");
        } finally {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    static async Task TestL2BackupPreviewFallbacksAsync(Action<string, bool, string?> check)
    {
        // 1. X11 without Wayland stays on backup preview.
        {
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true)
            };
            var preview = new List<string>();
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.X11,
                new StaticWindowProvider(new ActiveWindowInfo("gedit", "gedit", "gedit", 300, 11)),
                new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 300)),
                imeBridge: ime);
            var (_, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: preview.Add);
            await cap!.LiveSession!.OnLiveUpdateAsync("X11 words", CancellationToken.None);
            check("X11 without Wayland stays on preview", ime.PreeditTexts.Count == 0 && preview.Count == 1, null);
        }

        // 2. Selected text routes to backup preview from word 1.
        {
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true, HasSelection: true)
            };
            var preview = new List<string>();
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new StaticWindowProvider(null),
                new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 301)),
                imeBridge: ime);
            var (_, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: preview.Add);
            await cap!.LiveSession!.OnLiveUpdateAsync("Selected words", CancellationToken.None);
            check("selected text routes to backup preview", ime.PreeditTexts.Count == 0 && preview.Count == 1, null);
        }

        // 3. Hyprland program mismatch (e.g. VS Code without --enable-wayland-ime) routes to backup preview.
        {
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "fcitx5", true, false, false, "firefox", "", "", PreeditSupported: true)
            };
            var preview = new List<string>();
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new StaticWindowProvider(new ActiveWindowInfo("code", "code", "code", 999, 77)),
                new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                imeBridge: ime);
            var (_, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: preview.Add);
            await cap!.LiveSession!.OnLiveUpdateAsync("VS Code no IME", CancellationToken.None);
            check("Hyprland non-IME front window falls back to preview", ime.PreeditTexts.Count == 0 && preview.Count == 1, null);
        }

        // 4. An unsupported terminal uses the preview from word one.
        {
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "fcitx5", true, false, false, "xterm", "", "", PreeditSupported: true)
            };
            var preview = new List<string>();
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new StaticWindowProvider(new ActiveWindowInfo("xterm", "xterm", "xterm", 888, 55)),
                new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                imeBridge: ime);
            var (_, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: preview.Add);
            await cap!.LiveSession!.OnLiveUpdateAsync("Terminal words", CancellationToken.None);
            check("terminal routes to backup preview", ime.PreeditTexts.Count == 0 && preview.Count == 1, null);
        }

        // 5. Foreign IM composing on Hyprland routes to backup preview.
        {
            var ime = new RecordingImeBridge {
                State = new ImeFocusState(true, "fcitx5", true, false, false, "firefox", "", "", PreeditSupported: true, OtherComposing: true)
            };
            var preview = new List<string>();
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new StaticWindowProvider(new ActiveWindowInfo("firefox", "firefox", "firefox", 777, 44)),
                new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                imeBridge: ime);
            var (_, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: preview.Add);
            await cap!.LiveSession!.OnLiveUpdateAsync("Foreign composing", CancellationToken.None);
            check("foreign IM composing routes to backup preview", ime.PreeditTexts.Count == 0 && preview.Count == 1, null);
        }

        // 6. Hyprland switch to empty workspace (win == null after real key-down window) refuses FocusChanged.
        {
            var cap = new KeyDownCapture(AppId: 500, WindowId: 1001, AppName: "chromium", ImeTakeBegan: false, ImeFocusGen: 1, Route: InsertionRoute.GuardedClipboardPaste);
            var decision = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
                Session: LinuxSessionKind.HyprlandWlroots,
                KeyDown: cap,
                Window: null,
                Ime: null,
                Accessibility: TargetAccessibilitySnapshot.Unavailable("none")));
            check("Hyprland switch to empty workspace refuses FocusChanged",
                !decision.ShouldSend && decision.Refusal == DeliveryRefusal.FocusChanged,
                $"send={decision.ShouldSend} refusal={decision.Refusal}");
        }
    }

    static Task TestGnomeInputSourceSwitcherLifecycleAsync(Action<string, bool, string?> check)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "pflow-gnome-sw-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string restorePath = Path.Combine(tmpDir, "gnome-input-restore.json");
        try {
            // Non-US layout ('xkb', 'de'): switched in for take, layout preserved in sources/mru, restored via single restore callback.
            var store = new Dictionary<string, string> {
                ["sources"] = "[('xkb', 'de')]",
                ["mru-sources"] = "[('xkb', 'de')]",
            };
            int writes = 0, restoreCalls = 0;
            bool SimulateRestore(string path, bool checkPid)
            {
                restoreCalls++;
                if (!File.Exists(path)) return true;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                store["mru-sources"] = root.GetProperty("mruSources").GetString()!;
                store["sources"] = root.GetProperty("sources").GetString()!;
                File.Delete(path);
                return true;
            }
            using var sw = new GnomeInputSourceSwitcher(
                restorePath,
                k => store.TryGetValue(k, out var v) ? v : null,
                (s, m) => { store["sources"] = s; store["mru-sources"] = m; writes++; return true; },
                SimulateRestore);

            var outcome = sw.SwitchInForTake(out uint tok1);
            check("gnome switcher switches in from non-US layout", outcome == GnomeSwitchOutcome.Switched && tok1 > 0, $"outcome={outcome}");
            check("gnome switcher keeps de layout in sources and mru",
                store["sources"].Contains("('xkb', 'de')") && store["mru-sources"].StartsWith("[('ibus', 'pflow'), ('xkb', 'de')]"),
                $"sources={store["sources"]} mru={store["mru-sources"]}");
            check("restore file exists with 0600 mode and proc identity",
                File.Exists(restorePath) && File.GetUnixFileMode(restorePath) == (UnixFileMode.UserRead | UnixFileMode.UserWrite) &&
                File.ReadAllText(restorePath).Contains("\"startTime\":"),
                null);

            // Stale owner token must NEVER restore!
            sw.RestoreIfSwitched(tok1 + 99);
            check("stale owner token does not restore gnome switcher", restoreCalls == 0, null);

            // Mutant #3 guard: RestoreIfSwitched with matching token MUST put the user's source back and clean up!
            sw.RestoreIfSwitched(tok1);
            check("mutant-3 gnome switcher puts user source back on exit",
                store["sources"] == "[('xkb', 'de')]" && store["mru-sources"] == "[('xkb', 'de')]" && !File.Exists(restorePath),
                $"sources={store["sources"]} mru={store["mru-sources"]}");

            using (var stalled = new GnomeInputSourceSwitcher(restorePath, k => store[k],
                (s, m) => { store["sources"] = s; store["mru-sources"] = m; return true; },
                (_, _) => false)) {
                stalled.SwitchInForTake(out uint owner);
                stalled.RestoreIfSwitched(owner);
                var original = File.ReadAllBytes(restorePath);
                check("failed restore blocks overwriting original keyboard journal",
                    stalled.SwitchInForTake(out _) == GnomeSwitchOutcome.Unavailable &&
                    File.ReadAllBytes(restorePath).SequenceEqual(original), null);
            }
            SimulateRestore(restorePath, false);

            // Round 2 Item 2: Failing EITHER sources or mru-sources read must NOT save empty default or switch!
            foreach (string failKey in new[] { "sources", "mru-sources" }) {
                store["sources"] = "[('xkb', 'us'), ('xkb', 'de')]";
                store["mru-sources"] = "[('xkb', 'de'), ('xkb', 'us')]";
                int wBefore = writes;
                using var swFail = new GnomeInputSourceSwitcher(
                    restorePath,
                    k => k == failKey ? null : store[k],
                    (s, m) => { store["sources"] = s; store["mru-sources"] = m; writes++; return true; },
                    SimulateRestore);
                var failOutcome = swFail.SwitchInForTake(out uint failTok);
                check($"failing {failKey} read refuses switch without overwriting settings",
                    failOutcome == GnomeSwitchOutcome.Unavailable && failTok == 0 && writes == wBefore &&
                    !File.Exists(restorePath) && store["sources"] == "[('xkb', 'us'), ('xkb', 'de')]",
                    $"outcome={failOutcome} writes={writes - wBefore} src={store["sources"]}");
            }

            // Round 2 Item 1: 20 rapid Cancel + new take overlapping an in-flight restore (60ms):
            // restore runs inside the lock so new take waits, switches in cleanly, keeps pflow active for whole take,
            // and afterwards his exact list is restored with zero leftover pflow entry!
            store["sources"] = "[('xkb', 'us'), ('xkb', 'de')]";
            store["mru-sources"] = "[('xkb', 'de'), ('xkb', 'us')]";
            var restoreStarted = new ManualResetEventSlim(false);
            bool overlapAllGood = true;
            using (var swLock = new GnomeInputSourceSwitcher(
                restorePath,
                k => store[k],
                (s, m) => { store["sources"] = s; store["mru-sources"] = m; return true; },
                (path, chk) => {
                    restoreStarted.Set();
                    Thread.Sleep(40); // simulate real pflow-gnome-restore runtime
                    return SimulateRestore(path, chk);
                })) {
                for (int i = 0; i < 20; i++) {
                    restoreStarted.Reset();
                    var oA = swLock.SwitchInForTake(out uint tA);
                    var cancelTask = Task.Run(() => swLock.RestoreIfSwitched(tA));
                    restoreStarted.Wait(1000);
                    // Take B starts while A's restore is mid-flight inside the lock!
                    var oB = swLock.SwitchInForTake(out uint tB);
                    cancelTask.Wait(2000);
                    bool activeForB = oA == GnomeSwitchOutcome.Switched && oB == GnomeSwitchOutcome.Switched &&
                        tB > 0 && store["mru-sources"].StartsWith("[('ibus', 'pflow'),") && store["sources"].Contains("('ibus', 'pflow')");
                    swLock.RestoreIfSwitched(tB);
                    bool restoredExact = store["sources"] == "[('xkb', 'us'), ('xkb', 'de')]" &&
                        store["mru-sources"] == "[('xkb', 'de'), ('xkb', 'us')]" && !File.Exists(restorePath);
                    if (!activeForB || !restoredExact) { overlapAllGood = false; break; }
                }
            }
            check("20 rapid Escape/repress overlapping in-flight restore keeps pflow active for new take and restores exact list",
                overlapAllGood, $"src={store["sources"]} mru={store["mru-sources"]}");

            // Empty GNOME default (@a(ss) []) saved verbatim in backup file.
            store["sources"] = "@a(ss) []";
            store["mru-sources"] = "@a(ss) []";
            check("empty default switches in", sw.SwitchInForTake(out uint tokEmpty) == GnomeSwitchOutcome.Switched, null);
            string emptyJson = File.ReadAllText(restorePath);
            check("empty default backup records @a(ss) []", emptyJson.Contains("@a(ss) []"), emptyJson);
            sw.RestoreIfSwitched(tokEmpty);
            check("empty default restored verbatim", store["sources"] == "@a(ss) []" && store["mru-sources"] == "@a(ss) []" && !File.Exists(restorePath), null);

            // Already active pflow: zero gsettings writes!
            store["sources"] = "[('xkb', 'de'), ('ibus', 'pflow')]";
            store["mru-sources"] = "[('ibus', 'pflow'), ('xkb', 'de')]";
            int writesBefore = writes;
            check("already active pflow does not switch", sw.SwitchInForTake(out uint tokAct) == GnomeSwitchOutcome.AlreadyActive && tokAct == 0 && writes == writesBefore, null);
            sw.RestoreIfSwitched(tokAct);
            check("already active pflow does not touch sources on exit", writes == writesBefore, null);

            // Foreign IM active: refuses switch, zero gsettings writes!
            store["sources"] = "[('xkb', 'us'), ('ibus', 'anthy')]";
            store["mru-sources"] = "[('ibus', 'anthy'), ('xkb', 'us')]";
            int w2 = writes;
            check("foreign IM active skips switch without touching sources",
                sw.SwitchInForTake(out _) == GnomeSwitchOutcome.ForeignComposing && writes == w2 && store["mru-sources"].StartsWith("[('ibus', 'anthy')"),
                null);

            // Next-launch crash recovery calls restore helper with checkPid=true.
            store["sources"] = "[('xkb', 'fr'), ('ibus', 'pflow')]";
            store["mru-sources"] = "[('ibus', 'pflow'), ('xkb', 'fr')]";
            File.WriteAllText(restorePath, "{\"pid\":999999,\"startTime\":1,\"comm\":\"pflow\",\"sources\":\"[('xkb', 'fr')]\",\"mruSources\":\"[('xkb', 'fr')]\",\"addedToSources\":true}");
            sw.RecoverIfNeeded();
            check("next-launch recovery restores dead-process saved source",
                store["sources"] == "[('xkb', 'fr')]" && store["mru-sources"] == "[('xkb', 'fr')]" && !File.Exists(restorePath),
                $"sources={store["sources"]} mru={store["mru-sources"]}");
        } finally {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
        return Task.CompletedTask;
    }

    static async Task TestCancelFollowedImmediatelyByNewTakeAsync(Action<string, bool, string?> check)
    {
        // Item 2: Cancel take A, start take B within <500 ms while take A's cancel is still finishing.
        // Take B MUST show live words, keep GNOME source active, and land once with 0 cards!
        var ime = new RecordingImeBridge {
            State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true)
        };
        var fakeSw = new FakeGnomeSwitcher();
        var cards = new List<CopyCardOffer>();
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new StaticWindowProvider(null),
            new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 500)),
            armL5: (_, _, _) => Task.FromResult(true), imeBridge: ime,
            onCopyCard: cards.Add,
            gnomeSwitcher: fakeSw);

        uint currentTake = 1;
        var (okA, capA) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, isCurrentTake: () => currentTake == 1);
        await capA!.LiveSession!.OnLiveUpdateAsync("Take A draft", CancellationToken.None);

        // User cancels A, then immediately starts B before A's CancelTakeAsync finishes!
        currentTake = 2;
        var (okB, capB) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, isCurrentTake: () => currentTake == 2);
        await capB!.LiveSession!.OnLiveUpdateAsync("Take B live words", CancellationToken.None);

        // Now A's delayed CancelTakeAsync runs!
        await coord.CancelTakeAsync(CancellationToken.None, capA);

        check("take A late cancel did not restore take B gnome source", fakeSw.HasPendingRestore && fakeSw.RestoreCount == 0, $"restores={fakeSw.RestoreCount}");
        check("take A late cancel did not clear or stop take B live session",
            capB.LiveSession.Phase == LiveCursorPhase.Showing && ime.HasActiveTake && !ime.CallOrder.Contains("cancel"),
            $"phase={capB.LiveSession.Phase} active={ime.HasActiveTake} order={string.Join(",", ime.CallOrder)}");

        // Now take B finishes normally and lands once!
        var outcomeB = await coord.FinishTakeAsync("Take B finished.", new Preferences { LiveTextMode = "type" }, CancellationToken.None, capture: capB);
        check("take B after rapid cancel lands once with zero cards and restores source",
            okA && okB && outcomeB.Inserted && ime.CommitTexts.Count == 1 && ime.CommitTexts[0].Trim() == "Take B finished." &&
            cards.Count == 0 && !fakeSw.HasPendingRestore && fakeSw.RestoreCount == 1,
            $"ins={outcomeB.Inserted} commits={ime.CommitTexts.Count} text='{ime.CommitTexts.FirstOrDefault()}' cards={cards.Count} restores={fakeSw.RestoreCount}");

        // Round 2 Item 4: begin_take ack carrying HasSelection=true routes to preview while keeping GNOME IBus commit ready!
        {
            var selIme = new RecordingImeBridge {
                State = new ImeFocusState(true, "ibus", true, false, false, "chromium", "", "", PreeditSupported: true),
                BeginAckOverride = new ImeAck(true, null, Nonce: "sel-nonce", HasSelection: true),
            };
            var selPreviews = new List<string>();
            var selCoord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new StaticWindowProvider(null),
                new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
                imeBridge: selIme);
            var (okS, capS) = await selCoord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: selPreviews.Add);
            await capS!.LiveSession!.OnLiveUpdateAsync("Preview for selected text", CancellationToken.None);
            check("begin_take ack HasSelection=true routes to preview from word 1 with zero preedit",
                okS && capS.ImeTakeBegan && selIme.PreeditTexts.Count == 0 && selPreviews.Count == 1,
                $"ok={okS} preedits={selIme.PreeditTexts.Count} previews={selPreviews.Count}");
        }

        // Item 4: Hyprland begin_take refused with other_composing falls back to backup preview from word 1!
        var compIme = new RecordingImeBridge {
            State = new ImeFocusState(true, "fcitx5", true, false, false, "chromium", "", "", PreeditSupported: true),
            BeginAckOverride = new ImeAck(false, "other_composing"),
        };
        var previews = new List<string>();
        var hyprCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new StaticWindowProvider(new ActiveWindowInfo("chromium", "chromium", "chromium", 777, 10)),
            new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            imeBridge: compIme);
        var (okC, capC) = await hyprCoord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: previews.Add);
        await capC!.LiveSession!.OnLiveUpdateAsync("Preview while CJK composing", CancellationToken.None);
        check("Hyprland fresh other_composing falls back to preview without touching preedit",
            okC && capC.LiveSession.Phase == LiveCursorPhase.Stopped && compIme.PreeditTexts.Count == 0 && previews.Count == 1,
            $"phase={capC.LiveSession.Phase} preedits={compIme.PreeditTexts.Count} previews={previews.Count}");

        // End-to-end LinuxDictationLoop check: Cancel take A while slow live recognizer takes 300ms to stop,
        // start take B at 80ms (<500ms) -> take B shows live words, keeps GNOME source, and lands once!
        var loopIme = new RecordingImeBridge {
            State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true)
        };
        var loopSw = new FakeGnomeSwitcher();
        var loopCards = new List<CopyCardOffer>();
        var loopCoord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new StaticWindowProvider(null),
            new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 500)),
            armL5: (_, _, _) => Task.FromResult(true), imeBridge: loopIme,
            onCopyCard: loopCards.Add,
            gnomeSwitcher: loopSw);
        var audio = new SimpleLoopAudioSource();
        var keySource = new SimpleKeySource();
        var trigger = new PFlow.Linux.Input.LinuxKeyTrigger(keySource);
        int liveCalls = 0;
        var takeALiveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var takeBLiveDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loopFinished = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var loop = new LinuxDictationLoop(
            trigger, audio,
            (_, _, _) => Task.FromResult(new PFlow.Linux.Speech.DictationResult("Take B spoken words.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 10)),
            loopCoord,
            new Preferences { LiveTextMode = "type", Sounds = false },
            liveRecognizerFunc: async (req, _, _, _) => {
                int n = Interlocked.Increment(ref liveCalls);
                if (n == 1) {
                    takeALiveStarted.TrySetResult(true);
                    await Task.Delay(300); // slow live recognizer during take A cancel!
                    return new LiveWorkerProtocol.Response(req.Session, req.Sequence, [new WhisperWindowSegment(0, 1000, "Take A draft", 0.0)], null, 10.0);
                }
                takeBLiveDone.TrySetResult(true);
                return new LiveWorkerProtocol.Response(req.Session, req.Sequence, [new WhisperWindowSegment(0, 1000, "Take B live", 0.0)], null, 10.0);
            });
        loop.TakeFinished += o => loopFinished.TrySetResult(o);

        float[] voiced = new float[24000];
        for (int i = 0; i < voiced.Length; i++) voiced[i] = 0.25f * MathF.Sin(i * 0.1f);

        // Take A starts and enters slow live recognizer; user cancels mid-recognition!
        keySource.FireDown(1000);
        await Task.Delay(50);
        audio.EmitChunk(voiced);
        await takeALiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        keySource.FireChordAbort(1150); // Cancel take A while slow live recognizer is still running (~300ms)!
        keySource.FireUp(1160);

        // Within 80ms (<500ms), user starts take B and talks while take A's cancel is still finishing!
        await Task.Delay(80);
        keySource.FireDown(1240);
        await Task.Delay(50);
        audio.EmitChunk(voiced);
        await takeBLiveDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(350); // wait past take A's slow cancel completion while take B is still live!
        check("while take B is active after take A cancel, GNOME source stays switched in",
            loopSw.HasPendingRestore && loopSw.RestoreCount == 0 && loopIme.HasActiveTake,
            $"pending={loopSw.HasPendingRestore} restores={loopSw.RestoreCount} active={loopIme.HasActiveTake}");
        keySource.FireUp(1800);

        var finalB = await loopFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check("LinuxDictationLoop Cancel then new take <500ms shows live, keeps engine, lands once",
            finalB.Inserted && loopIme.CommitTexts.Count == 1 && loopIme.CommitTexts[0].Trim() == "Take B spoken words." &&
            loopIme.PreeditTexts.Any(t => t.Contains("Take B")) && loopCards.Count == 0 && !loopSw.HasPendingRestore && loopSw.RestoreCount == 1,
            $"ins={finalB.Inserted} commits={loopIme.CommitTexts.Count} preedits={loopIme.PreeditTexts.Count} cards={loopCards.Count} restores={loopSw.RestoreCount}");
    }

    sealed class SimpleKeySource : PFlow.Linux.Input.IActivationKeySource
    {
        public event Action<long>? KeyDown;
        public event Action<long>? KeyUp;
        public event Action<long>? ChordAborted;
        public Task StartAsync(uint keyCode, bool allowAltGr, CancellationToken cancel) => Task.CompletedTask;
        public Task<bool> SetKeyAsync(uint keyCode, bool allowAltGr, CancellationToken cancel) => Task.FromResult(true);
        public Task<PFlow.Linux.Input.LearnKeyResult> LearnOneKeyAsync(bool allowAltGr, CancellationToken cancel) =>
            Task.FromResult(new PFlow.Linux.Input.LearnKeyResult(PFlow.Linux.Input.LearnKeyStatus.Canceled));
        public Task CancelLearnAsync(CancellationToken cancel) => Task.CompletedTask;
        public void FireDown(long ms) => KeyDown?.Invoke(ms);
        public void FireUp(long ms) => KeyUp?.Invoke(ms);
        public void FireChordAbort(long ms) => ChordAborted?.Invoke(ms);
        public void Dispose() { }
    }

    sealed class SimpleLoopAudioSource : IAudioCaptureSource
    {
        Action<float[]>? chunkCb;
        public void EmitChunk(float[] samples) => chunkCb?.Invoke(samples);
        public async Task<float[]> CaptureAsync(string? sourceName, Action<float>? onRms, Action<float[]>? onChunk, CancellationToken cancel)
        {
            chunkCb = onChunk;
            try { await Task.Delay(Timeout.Infinite, cancel); } catch (OperationCanceledException) { }
            chunkCb = null;
            return new float[16000];
        }
    }

    static async Task TestCancelClearsLiveAndRestoresSourceAsync(Action<string, bool, string?> check)
    {
        var ime = new RecordingImeBridge {
            State = new ImeFocusState(true, "ibus", true, false, false, "gedit", "", "", PreeditSupported: true)
        };
        var fakeSw = new FakeGnomeSwitcher();
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.GnomeWayland,
            new StaticWindowProvider(null),
            new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "gedit", senderPid: 500)),
            armL5: (_, _, _) => Task.FromResult(true), imeBridge: ime,
            gnomeSwitcher: fakeSw);

        var (allowed, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true);
        check("cancel test take started", allowed && cap?.LiveSession != null && fakeSw.SwitchCount == 1, null);
        await cap!.LiveSession!.OnLiveUpdateAsync("Draft to cancel", CancellationToken.None);

        await coord.CancelTakeAsync(CancellationToken.None, cap);
        check("cancel clears live words, commits nothing, restores GNOME source",
            ime.CallOrder.Contains("clear") && ime.CommitTexts.Count == 0 && fakeSw.RestoreCount == 1,
            $"order=[{string.Join(',', ime.CallOrder)}] restores={fakeSw.RestoreCount}");
    }

    static async Task TestPerTakeTokenOnRealBridgeSocketAsync(Action<string, bool, string?> check)
    {
        string sockPath = Path.Combine(Path.GetTempPath(), $"pflow-live-tok-{Guid.NewGuid():N}.sock");
        string selfExe = UnixPeerCredentials.ReadProcessExe(Environment.ProcessId) ?? "/proc/self/exe";
        using var bridge = new ImeBridge(sockPath, [selfExe]);
        bridge.Start();

        using var peer = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await peer.ConnectAsync(new UnixDomainSocketEndPoint(sockPath));

        static async Task SendLineAsync(Socket s, string json) =>
            await s.SendAsync(Encoding.UTF8.GetBytes(json + "\n"), SocketFlags.None);

        await SendLineAsync(peer, "{\"type\":\"hello\",\"engine\":\"ibus\",\"version\":1}");
        await SendLineAsync(peer, "{\"type\":\"focus\",\"focused\":true,\"password\":false,\"terminal\":false,\"preeditCap\":true,\"hasSelection\":false,\"otherComposing\":false,\"program\":\"gedit\",\"left\":\"\",\"right\":\"\",\"focusGen\":1}");

        long deadline = Environment.TickCount64 + 1000;
        while (!bridge.FocusState.Focused && Environment.TickCount64 < deadline) await Task.Delay(10);
        check("real ImeBridge receives preeditCap focus report", bridge.FocusState.PreeditSupported, null);

        // Read frames from bridge on peer side and validate nonce checks.
        string activeNonce = "";
        int endedEvents = 0;
        bridge.CompositionEnded += (_, _) => endedEvents++;

        var beginTask = bridge.BeginTakeAsync(97u, CancellationToken.None);
        string beginLine = await ReadLineAsync(peer);
        using (var d = JsonDocument.Parse(beginLine)) {
            activeNonce = d.RootElement.GetProperty("nonce").GetString() ?? "";
        }
        check("begin_take sends 32-hex nonce", activeNonce.Length == 32, $"len={activeNonce.Length}");
        await SendLineAsync(peer, $"{{\"type\":\"ack\",\"nonce\":\"{activeNonce}\",\"ok\":true}}");
        var beginAck = await beginTask;
        check("begin_take ack ok", beginAck.Ok, null);

        // Mutant #4 guard: ended event with WRONG nonce must be ignored by bridge!
        await SendLineAsync(peer, "{\"type\":\"ended\",\"nonce\":\"ffffffffffffffffffffffffffffffff\",\"reason\":\"reset\",\"leftover\":true}");
        await Task.Delay(40);
        check("mutant-4 wrong-nonce ended event ignored by ImeBridge", endedEvents == 0, $"ended={endedEvents}");

        // Matching nonce ended event IS accepted!
        await SendLineAsync(peer, $"{{\"type\":\"ended\",\"nonce\":\"{activeNonce}\",\"reason\":\"reset\",\"leftover\":true}}");
        deadline = Environment.TickCount64 + 1000;
        while (endedEvents == 0 && Environment.TickCount64 < deadline) await Task.Delay(10);
        check("matching-nonce ended event delivered", endedEvents == 1, $"ended={endedEvents}");

        // Round 3 Item 2: transient blur+refocus with same peer focusGen does NOT bump FocusGeneration;
        // a different peer focusGen DOES bump FocusGeneration!
        long gen0 = bridge.FocusGeneration;
        await SendLineAsync(peer, "{\"type\":\"focus\",\"focused\":false,\"password\":false,\"terminal\":false,\"preeditCap\":false,\"hasSelection\":false,\"otherComposing\":false,\"program\":\"\",\"left\":\"\",\"right\":\"\",\"focusGen\":1}");
        await SendLineAsync(peer, "{\"type\":\"focus\",\"focused\":true,\"password\":false,\"terminal\":false,\"preeditCap\":true,\"hasSelection\":false,\"otherComposing\":false,\"program\":\"soffice\",\"left\":\"\",\"right\":\"\",\"focusGen\":1}");
        deadline = Environment.TickCount64 + 1000;
        while (bridge.FocusState.Program != "soffice" && Environment.TickCount64 < deadline) await Task.Delay(10);
        check("same-engine transient blur+refocus keeps ImeBridge FocusGeneration unchanged",
            bridge.FocusGeneration == gen0, $"gen0={gen0} now={bridge.FocusGeneration}");

        await SendLineAsync(peer, "{\"type\":\"focus\",\"focused\":true,\"password\":false,\"terminal\":false,\"preeditCap\":true,\"hasSelection\":false,\"otherComposing\":false,\"program\":\"soffice\",\"left\":\"\",\"right\":\"\",\"focusGen\":2}");
        deadline = Environment.TickCount64 + 1000;
        while (bridge.FocusGeneration == gen0 && Environment.TickCount64 < deadline) await Task.Delay(10);
        check("different-engine focusGen bumps ImeBridge FocusGeneration",
            bridge.FocusGeneration > gen0, $"gen0={gen0} now={bridge.FocusGeneration}");

        // Round 3 Item 2: duplicate AT-SPI window:activate on the exact same window (LibreOffice same-doc click)
        // must NOT bump WindowActivationGeneration; deactivate or another window MUST bump it!
        var fakeAtspi = new FakeWinActTransport();
        using var atspiProbe = new AtSpiTargetProbe(fakeAtspi);
        fakeAtspi.EmitWinAct(":1.14", "/org/a11y/atspi/accessible/18", true);
        long wag1 = atspiProbe.WindowActivationGeneration;
        fakeAtspi.EmitWinAct(":1.14", "/org/a11y/atspi/accessible/18", true);
        long wagDup = atspiProbe.WindowActivationGeneration;
        fakeAtspi.EmitWinAct(":1.14", "/org/a11y/atspi/accessible/18", false);
        long wagDeact = atspiProbe.WindowActivationGeneration;
        fakeAtspi.EmitWinAct(":1.10", "/dev/pflow/other", true);
        long wagOther = atspiProbe.WindowActivationGeneration;
        check("duplicate same-window AT-SPI activate keeps WindowActivationGeneration; deactivate/other bumps it",
            wagDup == wag1 && wagDeact > wag1 && wagOther > wagDeact,
            $"wag1={wag1} dup={wagDup} deact={wagDeact} other={wagOther}");
    }

    sealed class FakeWinActTransport : IAtSpiTransport
    {
        public event Action<string, string, bool>? FocusChanged;
        public event Action<string, string, bool>? WindowActivationChanged;
        public event Action<string>? SenderDisconnected;
        public void EmitWinAct(string sender, string path, bool act) => WindowActivationChanged?.Invoke(sender, path, act);
        public Task<bool> StartAsync(CancellationToken cancel) => Task.FromResult(true);
        public Task<int?> GetSenderPidAsync(string sender, CancellationToken cancel) => Task.FromResult<int?>(null);
        public Task<AtSpiObjectInfo?> InspectObjectAsync(string sender, string path, CancellationToken cancel) => Task.FromResult<AtSpiObjectInfo?>(null);
        public void Dispose() { _ = FocusChanged; _ = SenderDisconnected; }
    }

    static async Task<string> ReadLineAsync(Socket s)
    {
        var ms = new MemoryStream();
        byte[] b = new byte[1];
        using var cts = new CancellationTokenSource(2000);
        while (true) {
            int n = await s.ReceiveAsync(b, SocketFlags.None, cts.Token);
            if (n <= 0) break;
            if (b[0] == (byte)'\n') break;
            ms.WriteByte(b[0]);
        }
        return Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\r');
    }

    static string FindSharedStateTable()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null) {
            string candidate = Path.Combine(dir.FullName, "core", "pflow", "shared", "live-cursor", "state-table.json");
            if (File.Exists(candidate)) return candidate;
            string direct = Path.Combine(dir.FullName, "shared", "live-cursor", "state-table.json");
            if (File.Exists(direct)) return direct;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("core/pflow/shared/live-cursor/state-table.json not found from " + AppContext.BaseDirectory);
    }

    static async Task TestHyprlandFocusPidProgramMatchingAsync(Action<string, bool, string?> check)
    {
        var ime = new RecordingImeBridge {
            State = new ImeFocusState(true, "fcitx5", true, false, false, "python3.14", "", "", PreeditSupported: true),
        };
        var preview1 = new List<string>();
        var coordMatch = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new StaticWindowProvider(new ActiveWindowInfo("python3", "l1_qt.py", "l1_qt.py", 4242, 100)),
            new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            armL5: (_, _, _) => Task.FromResult(true), imeBridge: ime);
        var (ok1, cap1) = await coordMatch.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: preview1.Add);
        if (cap1?.LiveSession != null) await cap1.LiveSession.OnLiveUpdateAsync("Qt live words", CancellationToken.None);
        check("Hyprland ResolveFocusPid matches versioned binary (python3.14 vs python3)",
            ok1 && ime.PreeditTexts.Count == 1 && preview1.Count == 0,
            $"ok={ok1} preedit={ime.PreeditTexts.Count} preview={preview1.Count}");
        if (cap1 != null) await coordMatch.CancelTakeAsync(CancellationToken.None, cap1);

        var imeMismatch = new RecordingImeBridge {
            State = new ImeFocusState(true, "fcitx5", true, false, false, "firefox", "", "", PreeditSupported: true),
        };
        var preview2 = new List<string>();
        var coordMismatch = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new StaticWindowProvider(new ActiveWindowInfo("chromium", "Chromium", "chromium", 4243, 101)),
            new StaticA11yProbe(TargetAccessibilitySnapshot.Unavailable("none")),
            imeBridge: imeMismatch);
        var (ok2, cap2) = await coordMismatch.BeginTakeWithCaptureAsync(CancellationToken.None, liveEnabled: true, onPreviewText: preview2.Add);
        if (cap2?.LiveSession != null) await cap2.LiveSession.OnLiveUpdateAsync("Other app", CancellationToken.None);
        check("Hyprland ResolveFocusPid still rejects mismatched program (firefox vs chromium)",
            ok2 && imeMismatch.PreeditTexts.Count == 0 && preview2.Count == 1,
            $"ok={ok2} preedit={imeMismatch.PreeditTexts.Count} preview={preview2.Count}");
        if (cap2 != null) await coordMismatch.CancelTakeAsync(CancellationToken.None, cap2);
    }

    static LiveCursorEvent ParseEvent(JsonElement step)
    {
        string ev = step.GetProperty("event").GetString()!;
        return ev switch {
            "keyDown" => LiveCursorEvent.KeyDown(step.GetProperty("liveEnabled").GetBoolean(), step.GetProperty("allowed").GetBoolean()),
            "attached" => LiveCursorEvent.Attached(),
            "attachTimeout" => LiveCursorEvent.AttachTimeout(),
            "update" => LiveCursorEvent.Update(step.GetProperty("bytes").GetInt32(), step.GetProperty("seq").GetInt32()),
            "ack" => LiveCursorEvent.Ack(step.GetProperty("seq").GetInt32()),
            "markFailed" => LiveCursorEvent.MarkFailed(),
            "ackTimeout" => LiveCursorEvent.AckTimeout(),
            "appEndedComposition" => LiveCursorEvent.AppEndedComposition(),
            "focusChanged" => LiveCursorEvent.FocusChanged(),
            "userKeyOrClick" => LiveCursorEvent.UserKeyOrClick(),
            "userKeyOrClickLeftover" => LiveCursorEvent.UserKeyOrClickLeftover(),
            "userKeyOrClickUnconfirmed" => LiveCursorEvent.UserKeyOrClickUnconfirmed(),
            "leftoverReported" => LiveCursorEvent.LeftoverReported(),
            "clearLeftover" => LiveCursorEvent.ClearLeftover(),
            "helperDied" => LiveCursorEvent.HelperDied(),
            "releaseReady" => LiveCursorEvent.ReleaseReady(),
            "clearConfirmed" => LiveCursorEvent.ClearConfirmed(),
            "clearTimeout" => LiveCursorEvent.ClearTimeout(),
            "cancel" => LiveCursorEvent.Cancel(),
            _ => throw new InvalidOperationException("Unknown event: " + ev)
        };
    }

    static string FormatAction(LiveCursorAction a) => a switch {
        LiveCursorAction.SelectSource => "selectSource",
        LiveCursorAction.Mark => "mark",
        LiveCursorAction.Clear => "clear",
        LiveCursorAction.ClearAndWait => "clearAndWait",
        LiveCursorAction.RestoreSource => "restoreSource",
        LiveCursorAction.ShowPreview => "showPreview",
        LiveCursorAction.UpdatePreview => "updatePreview",
        LiveCursorAction.Deliver => "deliver",
        LiveCursorAction.RefuseComposing => "refuseComposing",
        LiveCursorAction.CancelTake => "cancelTake",
        LiveCursorAction.RecordLeftover => "recordLeftover",
        _ => throw new InvalidOperationException()
    };

    sealed class StaticWindowProvider(ActiveWindowInfo? info) : IActiveWindowProvider
    {
        public ActiveWindowInfo? GetActiveWindow() => info;
    }

    sealed class StaticA11yProbe(TargetAccessibilitySnapshot snap) : IAtSpiTargetProbe
    {
        public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = CallDeadline.Default) => snap;
    }

    sealed class FakeGnomeSwitcher : IGnomeInputSourceSwitcher
    {
        uint activeOwner, nextOwner;
        public int SwitchCount { get; private set; }
        public int RestoreCount { get; private set; }
        public bool HasPendingRestore => activeOwner != 0;
        public void RecoverIfNeeded() { }
        public GnomeSwitchOutcome SwitchInForTake(out uint ownerToken)
        {
            SwitchCount++;
            ownerToken = activeOwner = ++nextOwner;
            return GnomeSwitchOutcome.Switched;
        }
        public void RestoreIfSwitched(uint ownerToken)
        {
            if (activeOwner == 0 || (ownerToken != 0 && activeOwner != ownerToken)) return;
            activeOwner = 0;
            RestoreCount++;
        }
        public void Dispose() => RestoreIfSwitched(0);
    }

    internal sealed class RecordingImeBridge : IImeBridge
    {
        int nextNonceId;
        string? activeNonce;
        public ImeFocusState State { get; set; } = ImeFocusState.Disconnected;
        public ImeAck? BeginAckOverride { get; set; }
        public ImeAck CommitAck { get; set; } = new(true, null);
        public ImeAck ClearAck { get; set; } = new(true, null, Cleared: true, Leftover: false);
        public TaskCompletionSource MarkShown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ClearRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ImeAck>? ClearDelayTask { get; set; }
        public List<string> CallOrder { get; } = [];
        public List<string> PreeditTexts { get; } = [];
        public List<string> CommitTexts { get; } = [];
        public ImeFocusState FocusState => State;
        public bool HasActiveTake => activeNonce != null;
        public long FocusGeneration => 1;
        public event Action<string, bool>? CompositionEnded;

        public Task<ImeAck> BeginTakeAsync(uint triggerEvdevKey, CancellationToken cancel)
        {
            CallOrder.Add("begin");
            if (BeginAckOverride != null) {
                activeNonce = BeginAckOverride.Ok ? (BeginAckOverride.Nonce ?? $"nonce-{++nextNonceId}") : null;
                return Task.FromResult(BeginAckOverride with { Nonce = activeNonce });
            }
            activeNonce = $"nonce-{++nextNonceId}";
            return Task.FromResult(new ImeAck(true, null, Nonce: activeNonce));
        }

        public Task<ImeAck> UpdatePreeditAsync(uint seq, string text, string takeNonce, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(takeNonce) || takeNonce != activeNonce) return Task.FromResult(new ImeAck(false, "no_take"));
            CallOrder.Add("preedit");
            PreeditTexts.Add(text);
            MarkShown.TrySetResult();
            return Task.FromResult(new ImeAck(true, null));
        }

        public Task<ImeAck> ClearPreeditAsync(string takeNonce, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(takeNonce) || takeNonce != activeNonce) return Task.FromResult(new ImeAck(false, "no_take"));
            CallOrder.Add("clear");
            ClearRequested.TrySetResult();
            return ClearDelayTask ?? Task.FromResult(ClearAck);
        }

        public Task<ImeAck> CommitAsync(string text, string takeNonce, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(takeNonce) || takeNonce != activeNonce) return Task.FromResult(new ImeAck(false, "no_take"));
            CallOrder.Add("commit");
            CommitTexts.Add(text);
            activeNonce = null;
            return Task.FromResult(CommitAck);
        }

        public Task CancelTakeAsync(string takeNonce, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(takeNonce) || takeNonce != activeNonce) return Task.CompletedTask;
            CallOrder.Add("cancel");
            activeNonce = null;
            return Task.CompletedTask;
        }

        public void RaiseEnded(string reason, bool leftover) => CompositionEnded?.Invoke(reason, leftover);
        public void Dispose() { }
    }
}
