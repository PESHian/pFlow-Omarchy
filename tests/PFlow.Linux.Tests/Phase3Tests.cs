using System.Diagnostics;
using System.Runtime.Versioning;
using PFlow.Core;
using PFlow.Linux.Audio;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;
using PFlow.Linux.UI;
using Tmds.DBus.Protocol;

namespace PFlow.Linux.Tests;

[SupportedOSPlatform("linux")]
static class Phase3Tests
{
    static Action<string, bool, string?>? sink;
    static void Check(string name, bool condition, string? detail = null) => sink!(name, condition, detail);

    public static async Task RunAllAsync(Action<string, bool, string?> check)
    {
        sink = check;
        TestThemeAndCss();
        TestIconsAndAssets();
        TestSetupBannerAndGnomeInterface();
        TestHistoryUsageLogAndAutostart();
        TestCorruptSettingsPreservesStateStoreError();
        await TestTemplateFormatter();
        await TestPulseAudioRecorderNonBlockingCancelAsync();
        await TestLiveRecognizerAndDictationLoopHooksAsync();
        await TestHistorySingleOwnerThreadAsync();
        await TestLinuxTrayOverPrivateDBusAsync();
    }

    static async Task TestPulseAudioRecorderNonBlockingCancelAsync()
    {
        var recorder = new PulseAudioRecorder(null, _ => new IdleAfterOneChunkReader());
        using var cts = new CancellationTokenSource(120);
        var sw = Stopwatch.StartNew();
        float[] samples = await recorder.CaptureAsync(null, null, null, cts.Token);
        sw.Stop();
        Check("Non-blocking pulse reader exits promptly on cancel even when stream goes idle",
            sw.ElapsedMilliseconds < 1000 && samples.Length == 320,
            $"elapsed={sw.ElapsedMilliseconds}ms samples={samples.Length}");
    }

    static void TestThemeAndCss()
    {
        var darkPrefs = new Preferences { Theme = "dark", Palette = "pesh" };
        var dark = LinuxTheme.Resolve(darkPrefs, systemPrefersLight: true);
        Check("Linux dark canvas is #0B1014", dark.Canvas == "#0B1014", dark.Canvas);
        Check("Linux dark card is #131B22", dark.Card == "#131B22", dark.Card);
        Check("Linux dark border is #253440", dark.Border == "#253440", dark.Border);
        Check("Linux dark accent is Phosphor Mint #3DFF85 with dark ink #051109",
            dark.Accent == "#3DFF85" && dark.AccentInk == "#051109", $"{dark.Accent}/{dark.AccentInk}");

        var lightPrefs = new Preferences { Theme = "light", Palette = "pesh" };
        var light = LinuxTheme.Resolve(lightPrefs, systemPrefersLight: false);
        Check("Linux light canvas is #F2F6F8", light.Canvas == "#F2F6F8", light.Canvas);
        Check("Linux light card is #FFFFFF", light.Card == "#FFFFFF", light.Card);
        Check("Linux light accent is Emerald #0E8F63 with white ink",
            light.Accent == "#0E8F63" && light.AccentInk == "#FFFFFF", $"{light.Accent}/{light.AccentInk}");

        var sysPrefs = new Preferences { Theme = "system", Palette = "aurora" };
        Check("System theme follows light preference", LinuxTheme.Resolve(sysPrefs, systemPrefersLight: true).IsLight);
        Check("System theme follows dark preference", !LinuxTheme.Resolve(sysPrefs, systemPrefersLight: false).IsLight);

        var lifted = LinuxTheme.OnBlack(RgbColor.Parse("101010"));
        Check("OnBlack lifts dark custom accent to readable luminance on capsule",
            AccentColors.Luminance(lifted.Packed) >= LinuxTheme.MinimumLuminanceOnBlack,
            lifted.CssHex);

        string baseCss = LinuxTheme.LoadBaseCss(AppContext.BaseDirectory);
        Check("pflow-linux.css asset loaded", baseCss.Contains(".pflow-card", StringComparison.Ordinal));
        string compiled = LinuxTheme.BuildCss(darkPrefs, systemPrefersLight: false, baseCss);
        Check("BuildCss injects @define-color tokens and radial glow",
            compiled.Contains("@define-color pflow_accent #3DFF85;", StringComparison.Ordinal) &&
            compiled.Contains("radial-gradient", StringComparison.Ordinal));
    }

    static void TestIconsAndAssets()
    {
        string assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");
        foreach (int sz in new[] { 16, 32, 48, 64, 128, 256 }) {
            string p = Path.Combine(assetsDir, "icons", "hicolor", $"{sz}x{sz}", "apps", "dev.pesh.pflow.png");
            var px = TrayIconLoader.LoadPngAsArgb32(p);
            Check($"hicolor {sz}x{sz} icon exists and decodes to {sz}x{sz} ARGB32",
                px != null && px.Width == sz && px.Height == sz && px.Argb32NetworkOrder.Length == sz * sz * 4,
                px == null ? "missing/decode-failed" : $"{px.Width}x{px.Height}");
        }

        string symbolic = Path.Combine(assetsDir, "icons", "hicolor", "scalable", "apps", "dev.pesh.pflow-symbolic.svg");
        Check("symbolic SVG exists", File.Exists(symbolic));

        string peshMark = Path.Combine(assetsDir, "PeshMark.png");
        Check("untouched PeshMark.png linked into output Assets", File.Exists(peshMark));

        foreach (string state in new[] { "idle", "recording", "processing", "paused", "warning" }) {
            string p = Path.Combine(assetsDir, "icons", "hicolor", "48x48", "status", $"dev.pesh.pflow-tray-{state}.png");
            var px = TrayIconLoader.LoadPngAsArgb32(p);
            Check($"tray {state} icon decodes to 48x48 ARGB32",
                px != null && px.Width == 48 && px.Height == 48);
        }
    }

    static void TestSetupBannerAndGnomeInterface()
    {
        Check("Non-GNOME null monitor status hides Setup banner",
            !SetupBannerModel.FromStatus(null).Visible);

        var bannerNotConf = SetupBannerModel.FromStatus(new GnomeInputSourceStatus(IsAdded: false, IsActive: false, ActiveSourceId: "xkb:us", Available: true));
        Check("GNOME not-added status shows Setup banner",
            bannerNotConf.Visible &&
            bannerNotConf.Body.Contains("pFlow Dictation", StringComparison.Ordinal));

        var bannerNotSel = SetupBannerModel.FromStatus(new GnomeInputSourceStatus(IsAdded: true, IsActive: false, ActiveSourceId: "xkb:us", Available: true));
        Check("GNOME added-not-active banner warns about clipboard fallback",
            bannerNotSel.Visible && bannerNotSel.Body.Contains("clipboard", StringComparison.Ordinal));

        var bannerUnavailable = SetupBannerModel.FromStatus(GnomeInputSourceStatus.Unavailable);
        Check("GNOME unavailable status shows Setup banner", bannerUnavailable.Visible);

        var bannerActive = SetupBannerModel.FromStatus(new GnomeInputSourceStatus(IsAdded: true, IsActive: true, ActiveSourceId: "ibus:pflow", Available: true));
        Check("GNOME active status hides Setup banner", !bannerActive.Visible);
    }

    static void TestHistoryUsageLogAndAutostart()
    {
        string root = Path.Combine(Path.GetTempPath(), $"pflow-p3-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try {
            var env = new Dictionary<string, string?> {
                ["HOME"] = Path.Combine(root, "home"),
                ["XDG_CONFIG_HOME"] = Path.Combine(root, "cfg"),
                ["XDG_DATA_HOME"] = Path.Combine(root, "data"),
                ["XDG_STATE_HOME"] = Path.Combine(root, "state"),
            };
            Directory.CreateDirectory(env["HOME"]!);
            Directory.CreateDirectory(env["XDG_CONFIG_HOME"]!);

            var paths = new LinuxPaths(LinuxAppIdentity.Release, k => env.GetValueOrDefault(k), root);
            paths.EnsurePrivateDirectories();

            var store = LinuxSettingsStore.Open(paths.ConfigDirectory);
            var t1 = new Transcript(Guid.NewGuid(), "Fictional alpha note.", DateTimeOffset.UtcNow, 3.0, null, 3, "chromium", null, "Inserted");
            var t2 = new Transcript(Guid.NewGuid(), "Fictional beta terminal block.", DateTimeOffset.UtcNow.AddDays(-1), 4.0, null, 4, "ghostty", null, NoTypePlaces.Terminal);
            store.Add(t1);
            store.Add(t2);

            Check("History filter matches text only (ignores app name and insertion status)",
                LinuxHistoryFormatting.Filter(store.History, "alpha").Count == 1 &&
                LinuxHistoryFormatting.Filter(store.History, "ghostty").Count == 0 &&
                LinuxHistoryFormatting.Filter(store.History, "Inserted").Count == 0);
            Check("History empty message shows No matches when searching and No dictations yet when blank",
                LinuxHistoryFormatting.EmptyHistoryMessage("xyz") == "No matches" &&
                LinuxHistoryFormatting.EmptyHistoryMessage("") == "No dictations yet. Your takes appear here.");
            Check("History status classifies Inserted, Check the field, and Kept matching Windows",
                LinuxHistoryFormatting.Status(t1.InsertionStatus) == LinuxHistoryFormatting.Inserted &&
                LinuxHistoryFormatting.Status("The input method did not confirm delivery. Your words are in History and on the Copy card.") == LinuxHistoryFormatting.CheckTheField &&
                LinuxHistoryFormatting.Status("Insertion could not be confirmed; check the field before copying from History.") == LinuxHistoryFormatting.CheckTheField &&
                LinuxHistoryFormatting.Status("Inserted without checking.") == LinuxHistoryFormatting.CheckTheField &&
                LinuxHistoryFormatting.Status("Pasted.") == LinuxHistoryFormatting.CheckTheField &&
                LinuxHistoryFormatting.Status(t2.InsertionStatus) == LinuxHistoryFormatting.Kept);
            var untimedOnly = Usage.From([new Transcript(Guid.NewGuid(), "one two three", DateTimeOffset.UtcNow, null, null, 3, null, null, "Inserted")]);
            var mixedTiming = Usage.From([
                new Transcript(Guid.NewGuid(), "one two three", DateTimeOffset.UtcNow, null, null, 3, null, null, "Inserted"),
                new Transcript(Guid.NewGuid(), "four five six seven", DateTimeOffset.UtcNow, 2.0, null, 4, null, null, "Inserted"),
            ]);
            var allTimed = Usage.From([new Transcript(Guid.NewGuid(), "one two three four", DateTimeOffset.UtcNow, 2.0, null, 4, null, null, "Inserted")]);
            Check("Usage TimingNote matches Windows wording across all three branches",
                LinuxHistoryFormatting.TimingNote(untimedOnly) ==
                    "Speaking pace will appear when dictations have recorded timing. Earlier word totals have no reliable timing." &&
                LinuxHistoryFormatting.TimingNote(mixedTiming) ==
                    "Speaking pace uses 4 words with recorded timing. Earlier word totals have no reliable timing." &&
                LinuxHistoryFormatting.TimingNote(allTimed) ==
                    "Speaking pace uses recorded dictation time, including pauses.");

            store.Delete(t1.Id);
            var reopened = LinuxSettingsStore.Open(paths.ConfigDirectory);
            Check("History delete persists across restart",
                reopened.History.Count == 1 && reopened.History[0].Id == t2.Id);

            // Troubleshooting log export writes to chosen path without patching core header and holds zero dictated words.
            var diag = new DiagnosticRecorder();
            var log = TroubleshootingLog.Start(paths.StateDirectory, on: true, diag, clearAgainAfter: TimeSpan.FromMilliseconds(20));
            log.Append("take finished: route=ime");
            var header = LinuxTroubleshootingExport.BuildHeader(paths, LinuxSessionKind.HyprlandWlroots, store.Preferences, "pflow-keyd");
            string downloads = paths.ResolveDownloadsDirectory(k => env.GetValueOrDefault(k));
            string chosenLog = Path.Combine(downloads, TroubleshootingLog.SuggestedName(DateTime.Now));
            var saved = LinuxTroubleshootingExport.WriteToPath(chosenLog, log, header);
            string report = File.Exists(chosenLog) ? File.ReadAllText(chosenLog) : "";
            Check("Troubleshooting log writes to chosen path with zero dictated words",
                saved.Ok && saved.Message == "Saved: " + Path.GetFileName(chosenLog) &&
                report.Contains("Session: HyprlandWlroots", StringComparison.Ordinal) &&
                !report.Contains("Fictional", StringComparison.Ordinal));
            foreach (var invalid in new string?[] { null, downloads }) {
                var refused = LinuxTroubleshootingExport.WriteToPath(invalid, log, header);
                Check("A failed log export gives a plain error, including a non-local choice",
                    !refused.Ok && refused.Message == "pFlow couldn’t save the log.");
            }
            log.Switch(false).GetAwaiter().GetResult();
            Check("Turning troubleshooting log off deletes log folder", !Directory.Exists(log.Folder));

            env["XDG_CONFIG_DIRS"] = Path.Combine(root, "system");
            // Autostart .desktop file create/remove.
            Check("Autostart initially off", !LinuxAutostart.IsEnabled(paths, k => env.GetValueOrDefault(k)));
            LinuxAutostart.SetEnabled(paths, true, "/usr/bin/pflow", k => env.GetValueOrDefault(k));
            string entryPath = LinuxAutostart.EntryPath(paths, k => env.GetValueOrDefault(k));
            Check("Autostart creates XDG .desktop entry",
                LinuxAutostart.IsEnabled(paths, k => env.GetValueOrDefault(k)) &&
                File.ReadAllText(entryPath).Contains("--background", StringComparison.Ordinal));
            LinuxAutostart.SetEnabled(paths, false, "/usr/bin/pflow", k => env.GetValueOrDefault(k));
            Check("Autostart disable removes .desktop entry", !LinuxAutostart.IsEnabled(paths, k => env.GetValueOrDefault(k)));

            string? GetEnv(string key) => env.GetValueOrDefault(key);
            string systemEntry = Path.Combine(env["XDG_CONFIG_DIRS"]!, "autostart", paths.Identity.AppId + ".desktop");
            Directory.CreateDirectory(Path.GetDirectoryName(systemEntry)!);
            File.WriteAllText(systemEntry, "[Desktop Entry]\nExec=/usr/bin/pflow --background\n");
            Check("packaged release starts at login without enabling dev", LinuxAutostart.IsEnabled(paths, GetEnv) &&
                !LinuxAutostart.IsEnabled(new LinuxPaths(LinuxAppIdentity.Dev, GetEnv, root), GetEnv));
            LinuxAutostart.SetEnabled(paths, false, getEnv: GetEnv);
            File.SetLastWriteTimeUtc(systemEntry, DateTime.UtcNow);
            Check("login Off masks an updated package", !LinuxAutostart.IsEnabled(paths, GetEnv) &&
                File.ReadAllText(entryPath).Contains("Hidden=true"));
            LinuxAutostart.SetEnabled(paths, true, getEnv: GetEnv);
            Check("login On reuses the packaged launcher", LinuxAutostart.IsEnabled(paths, GetEnv) && !File.Exists(entryPath));
        } finally {
            Directory.Delete(root, recursive: true);
        }
    }

    static void TestCorruptSettingsPreservesStateStoreError()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"pflow-corrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try {
            File.WriteAllText(Path.Combine(dir, "settings.json"), "{ not valid json");
            bool threw = false;
            try {
                _ = LinuxSettingsStore.Open(dir);
            } catch {
                threw = true;
            }
            Check("Corrupt settings.json is never silently wiped",
                threw && File.ReadAllText(Path.Combine(dir, "settings.json")) == "{ not valid json");
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    static async Task TestTemplateFormatter()
    {
        var fullTpl = new DictationTemplate {
            Name = "Plain log",
            Title = "Daily log",
            HeadingStyle = "uppercase",
            Sections = [new() { Title = "Narrative", IncludeFullDictation = true }],
        };
        var mdTpl = new DictationTemplate {
            Name = "Markdown note",
            Title = "Field Report",
            HeadingStyle = "markdown",
            Sections = [new() { Title = "Summary", IncludeFullDictation = true }],
        };
        var prefs = new Preferences {
            Templates = [DictationTemplate.GeneralNotes(), fullTpl, mdTpl],
        };

        var (spoken, spokenOutcome) = await LinuxReports.ApplyAsync("Template Plain log. Fictional entry about the garden.", prefs);
        string expectedFull = RichText.Render("Fictional entry about the garden.", fullTpl).Text;
        Check("Spoken Template command matches core RichText.Render (title not uppercased, section uppercased)",
            spoken == expectedFull && spokenOutcome == TemplateTakeOutcome.Succeeded &&
            spoken.StartsWith("Daily log\n\nNARRATIVE\nFictional entry about the garden.", StringComparison.Ordinal),
            spoken);

        var (mdSpoken, mdOutcome) = await LinuxReports.ApplyAsync("Template Markdown note. Fictional entry.", prefs);
        string expectedMd = RichText.Render("Fictional entry.", mdTpl).Text;
        Check("Non-AI template with HeadingStyle markdown renders ## Section via core RichText.Render",
            mdSpoken == expectedMd && mdOutcome == TemplateTakeOutcome.Succeeded &&
            mdSpoken.Contains("## Summary\nFictional entry.", StringComparison.Ordinal),
            mdSpoken);

        var (aiSpoken, aiOutcome) = await LinuxReports.ApplyAsync("Template General notes. Call Sam about the roof.", prefs);
        Check("AI template spoken without local text model preserves full spoken body AND reports SpokenDidNotRun",
            aiSpoken == "Call Sam about the roof." && aiOutcome == TemplateTakeOutcome.SpokenDidNotRun,
            $"{aiSpoken} | {aiOutcome}");

        Check("PFlowLinuxApp uses single-instance DefaultFlags (not NonUnique)",
            PFlowLinuxApp.AppFlags == Gio.ApplicationFlags.DefaultFlags &&
            (PFlowLinuxApp.AppFlags & Gio.ApplicationFlags.NonUnique) == 0);
    }

    static async Task TestLiveRecognizerAndDictationLoopHooksAsync()
    {
        var updates = new List<TranscriptUpdate>();
        using var live = new LinuxLiveRecognizer(
            takeId: 1,
            recognizeWindow: (req, _, _, _) => Task.FromResult(new LiveWorkerProtocol.Response(
                req.Session,
                req.Sequence,
                [new WhisperWindowSegment(0, 1200, "Fictional live words", 0.05f)],
                null,
                30.0)),
            language: "en",
            onUpdate: u => updates.Add(u),
            tick: TimeSpan.FromMilliseconds(20));

        live.Start();
        float[] speech = new float[24000];
        for (int i = 0; i < speech.Length; i++) speech[i] = 0.25f * MathF.Sin(2f * MathF.PI * 300f * i / 16000f);
        live.AppendFloatSamples(speech);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (updates.Count == 0 && DateTime.UtcNow < deadline) {
            await Task.Delay(25);
        }
        await live.StopAsync();
        Check("LinuxLiveRecognizer streams partial TranscriptUpdate from float PCM",
            updates.Count > 0 && updates[^1].Text.Contains("Fictional live words", StringComparison.Ordinal),
            updates.Count == 0 ? "no updates" : updates[^1].Text);

        using var fakeSource = new StubKeySource();
        using var trigger = new LinuxKeyTrigger(fakeSource);
        var prefs = new Preferences { ActivationKey = LinuxActivationKeys.DefaultId, Enabled = false };
        var coord = new LinuxInsertionCoordinator(
            LinuxSessionKind.HyprlandWlroots,
            new StubActiveWindow(new ActiveWindowInfo("chromium", "chromium", "chromium", 123)),
            new StubProbe(new TargetAccessibilitySnapshot(true, true, 85, true, false, false, false, "chromium", null, null)));
        int captures = 0;
        var levels = new List<double>();
        using var loop = new LinuxDictationLoop(
            trigger,
            new StubAudioCapture(onStart: () => captures++),
            (_, _, _) => Task.FromResult(new DictationResult("Fictional text.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 42)),
            coord,
            prefs) { Enabled = false };
        loop.AudioLevelChanged += lv => levels.Add(lv);

        fakeSource.EmitDown(100);
        await Task.Delay(30);
        Check("LinuxDictationLoop ignores trigger when Enabled is false", captures == 0);

        loop.Enabled = true;
        loop.ToggleManualRecording();
        await Task.Delay(40);
        loop.CancelTake();
        if (loop.LastWorkTask != null) await loop.LastWorkTask;
        Check("LinuxDictationLoop manual toggle captures audio and emits AudioLevelChanged",
            captures == 1 && levels.Count > 0 && levels.Max() > 0.1);
    }

    static async Task TestHistorySingleOwnerThreadAsync()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"pflow-hist-thread-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try {
            var store = new StateStore(tempDir);
            var queue = new System.Collections.Concurrent.BlockingCollection<Action>();
            int ownerThreadId = -1;
            var ownerThread = new Thread(() => {
                ownerThreadId = Environment.CurrentManagedThreadId;
                foreach (var act in queue.GetConsumingEnumerable()) act();
            }) { IsBackground = true };
            ownerThread.Start();

            int wrongThreadWrites = 0;
            Task<bool> Dispatch(Func<bool> work)
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                queue.Add(() => {
                    if (Environment.CurrentManagedThreadId != ownerThreadId) wrongThreadWrites++;
                    try { tcs.TrySetResult(work()); }
                    catch (Exception ex) { tcs.TrySetException(ex); }
                });
                return tcs.Task;
            }

            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new StubActiveWindow(new ActiveWindowInfo("ghostty", "ghostty", "ghostty", 42)),
                new StubProbe(new TargetAccessibilitySnapshot(true, true, 60, false, false, true, false, "ghostty", null, null)),
                stateStore: store,
                runHistoryWrite: Dispatch);

            var prefs = new Preferences();
            var tasks = new List<Task>();
            for (int i = 0; i < 20; i++) {
                int idx = i;
                tasks.Add(Task.Run(() => coord.FinishTakeAsync($"Fictional note {idx}.", prefs, CancellationToken.None)));
            }
            Exception? uiError = null;
            for (int i = 0; i < 20; i++) {
                await Dispatch(() => {
                    try {
                        var snap = store.History.ToList();
                        if (snap.Count > 3) store.Delete(snap[^1].Id);
                        return true;
                    } catch (Exception ex) {
                        uiError = ex;
                        return false;
                    }
                });
            }
            await Task.WhenAll(tasks);
            queue.CompleteAdding();
            ownerThread.Join(1000);

            Check("History writes from background takes marshal onto the single owner thread without races",
                wrongThreadWrites == 0 && uiError == null && store.History.Count > 0,
                $"wrongThread={wrongThreadWrites} err={uiError?.Message} count={store.History.Count}");
        } finally {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    static async Task TestLinuxTrayOverPrivateDBusAsync()
    {
        if (!File.Exists("/usr/bin/dbus-daemon")) {
            Check("dbus-daemon available for tray wire test", false, "missing /usr/bin/dbus-daemon");
            return;
        }

        string sock = $"/tmp/pf-tray-{Guid.NewGuid().ToString("N")[..8]}.sock";
        string addr = $"unix:path={sock}";
        using var daemon = Process.Start(new ProcessStartInfo("dbus-daemon", $"--session --nofork --address={addr}") {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;

        try {
            var waitUntil = DateTime.UtcNow.AddSeconds(3);
            while (!File.Exists(sock) && DateTime.UtcNow < waitUntil) await Task.Delay(25);

            using var watcherConn = new DBusConnection(addr);
            await watcherConn.ConnectAsync();
            string? registeredItem = null;
            watcherConn.AddMethodHandler(new FakeWatcherHandler(item => registeredItem = item));
            await watcherConn.RequestNameAsync(LinuxTray.WatcherService, RequestNameOptions.None);

            using var tray = new LinuxTray(LinuxSessionKind.HyprlandWlroots, AppContext.BaseDirectory, addr);
            bool settingsClicked = false;
            bool? enabledChangedTo = null;
            tray.OpenSettingsRequested += () => settingsClicked = true;
            tray.EnabledToggled += v => enabledChangedTo = v;

            bool started = await tray.StartAsync(CancellationToken.None);
            Check("LinuxTray registers with StatusNotifierWatcher on session D-Bus",
                started && tray.WatcherRegistered && !string.IsNullOrEmpty(registeredItem) && registeredItem == tray.BusName,
                $"started={started} reg={registeredItem}");

            var w1 = watcherConn.GetMessageWriter();
            w1.WriteMethodCallHeader(
                destination: tray.BusName!,
                path: LinuxTray.SniObjectPath,
                @interface: LinuxTray.PropertiesInterface,
                signature: "ss",
                member: "Get");
            w1.WriteString(LinuxTray.SniInterface);
            w1.WriteString("Id");
            string idVal = await watcherConn.CallMethodAsync(w1.CreateMessage(), (reply, _) => reply.GetBodyReader().ReadVariantValue().GetString(), null);
            Check("StatusNotifierItem Id property returns dev.pesh.pflow", idVal == LinuxAppIdentity.Release.AppId, idVal);

            var idleItems = tray.BuildMenuItems();
            Check("Hyprland idle tray menu has Show recording control and hides Cancel and unfinished Updates",
                idleItems.Any(i => i.Label == TrayMenu.CenterCapsule) &&
                idleItems.Any(i => i.Label == TrayMenu.Settings) &&
                idleItems.Any(i => i.Label == TrayMenu.Quit) &&
                !idleItems.Any(i => i.Label == TrayMenu.Updates) &&
                !idleItems.Any(i => i.Label == TrayMenu.Cancel));

            tray.UpdateState(Phase.Recording, enabled: true);
            var recItems = tray.BuildMenuItems();
            Check("Hyprland recording tray menu exposes Cancel and switches icon to recording",
                recItems.Any(i => i.Label == TrayMenu.Cancel) &&
                tray.VisualState == TrayVisualState.Recording &&
                tray.CurrentIconName() == "dev.pesh.pflow-tray-recording");

            var w2 = watcherConn.GetMessageWriter();
            w2.WriteMethodCallHeader(
                destination: tray.BusName!,
                path: LinuxTray.MenuObjectPath,
                @interface: LinuxTray.MenuInterface,
                signature: "isvu",
                member: "Event");
            w2.WriteInt32(LinuxTray.MenuIdSettings);
            w2.WriteString("clicked");
            w2.WriteVariantString("");
            w2.WriteUInt32(0);
            await watcherConn.CallMethodAsync(w2.CreateMessage());
            Check("dbusmenu Event(Settings, clicked) invokes OpenSettingsRequested", settingsClicked);

            var w3 = watcherConn.GetMessageWriter();
            w3.WriteMethodCallHeader(
                destination: tray.BusName!,
                path: LinuxTray.MenuObjectPath,
                @interface: LinuxTray.MenuInterface,
                signature: "isvu",
                member: "Event");
            w3.WriteInt32(LinuxTray.MenuIdEnabled);
            w3.WriteString("clicked");
            w3.WriteVariantString("");
            w3.WriteUInt32(0);
            await watcherConn.CallMethodAsync(w3.CreateMessage());
            Check("dbusmenu Event(Enabled, clicked) toggles enabled off and sets Paused state",
                enabledChangedTo == false && tray.VisualState == TrayVisualState.Paused);

            using var gnomeTray = new LinuxTray(LinuxSessionKind.GnomeWayland, AppContext.BaseDirectory, addr);
            gnomeTray.UpdateState(Phase.Idle, true, new GnomeInputSourceStatus(IsAdded: false, IsActive: false, ActiveSourceId: "xkb:us", Available: true));
            var gnomeIdle = gnomeTray.BuildMenuItems();
            Check("GNOME Wayland tray omits Show recording control and shows setup warning when not added",
                !gnomeIdle.Any(i => i.Label == TrayMenu.CenterCapsule) &&
                gnomeIdle.Any(i => i.Id == LinuxTray.MenuIdGnomeWarning) &&
                gnomeTray.VisualState == TrayVisualState.Warning);
            gnomeTray.UpdateState(Phase.Recording, true, new GnomeInputSourceStatus(IsAdded: true, IsActive: true, ActiveSourceId: "ibus:pflow", Available: true));
            Check("GNOME Wayland tray shows REC title while recording", gnomeTray.CurrentTitle() == "REC");
        } finally {
            try { if (!daemon.HasExited) daemon.Kill(true); } catch { }
            try { if (File.Exists(sock)) File.Delete(sock); } catch { }
        }
    }

    sealed class FakeWatcherHandler(Action<string> onRegister) : IPathMethodHandler
    {
        public string Path => LinuxTray.WatcherPath;
        public bool HandlesChildPaths => false;
        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.Request.InterfaceAsString == LinuxTray.WatcherInterface &&
                context.Request.MemberAsString == "RegisterStatusNotifierItem") {
                string service = context.Request.GetBodyReader().ReadString();
                onRegister(service);
                context.Reply(context.CreateReplyWriter(null).CreateMessage());
                return ValueTask.CompletedTask;
            }
            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }
    }

    sealed class StubKeySource : IActivationKeySource
    {
        public event Action<long>? KeyDown;
        public event Action<long>? KeyUp;
        public event Action<long>? ChordAborted;
        public void EmitDown(long ms) => KeyDown?.Invoke(ms);
        public void EmitUp(long ms) => KeyUp?.Invoke(ms);
        public void EmitChord(long ms) => ChordAborted?.Invoke(ms);
        public Task StartAsync(uint evdevCode, bool hasAltGr, CancellationToken cancel) => Task.CompletedTask;
        public Task<bool> SetKeyAsync(uint evdevCode, bool hasAltGr, CancellationToken cancel) => Task.FromResult(true);
        public Task<LearnKeyResult> LearnOneKeyAsync(bool hasAltGr, CancellationToken cancel) =>
            Task.FromResult(new LearnKeyResult(LearnKeyStatus.Canceled));
        public Task CancelLearnAsync(CancellationToken cancel) => Task.CompletedTask;
        public void Dispose() { }
    }

    sealed class StubActiveWindow(ActiveWindowInfo? info) : IActiveWindowProvider
    {
        public ActiveWindowInfo? GetActiveWindow() => info;
    }

    sealed class StubProbe(TargetAccessibilitySnapshot snap) : IAtSpiTargetProbe
    {
        public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = 300) => snap;
    }

    sealed class IdleAfterOneChunkReader : ICancellablePulseReader
    {
        bool sent;
        public int Read(float[] buffer, out int error) { error = 0; return 0; }
        public int ReadChunk(float[] buffer, out int samplesRead, out int error, CancellationToken cancel)
        {
            error = 0;
            if (!sent) {
                sent = true;
                Array.Fill(buffer, 0.25f);
                samplesRead = buffer.Length;
                return 0;
            }
            samplesRead = 0;
            cancel.WaitHandle.WaitOne(5000);
            return 0;
        }
        public void Dispose() { }
    }

    sealed class StubAudioCapture(Action onStart) : IAudioCaptureSource
    {
        public async Task<float[]> CaptureAsync(string? sourceDevice, Action<float>? onRms, Action<float[]>? onChunk, CancellationToken cancel)
        {
            onStart();
            onRms?.Invoke(0.20f);
            try { await Task.Delay(500, cancel); } catch (OperationCanceledException) { }
            return [0.1f, 0.2f];
        }
    }
}
