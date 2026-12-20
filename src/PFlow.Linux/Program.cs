using System.Globalization;
using System.Text;
using PFlow.Core;
using PFlow.Linux.Audio;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;
using PFlow.Linux.UI;

namespace PFlow.Linux;

internal static class DumpGuard
{
    internal static readonly string Library = Path.Combine(AppContext.BaseDirectory, "libpflow-no-core.so");
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Load before opening any private files. The kernel retains the hard
        // core limit across exec, but resets dumpability for new executables.
        if (DumpGuard.Library.IndexOfAny([' ', ':']) >= 0) return 125;
        NativeLibrary.Load(DumpGuard.Library);
        Environment.SetEnvironmentVariable("LD_PRELOAD", DumpGuard.Library);
        Environment.SetEnvironmentVariable("DOTNET_DbgEnableMiniDump", "0");
        Environment.SetEnvironmentVariable("COMPlus_DbgEnableMiniDump", "0");
        LinuxPaths.ApplyPrivateUmask();
        if (args is [ClassicKeyWatcher.Mode, var owner, var key]) return ClassicKeyWatcher.Watch(owner, key);

        if (args.Length > 0 && args[0] is "--help" or "-h") {
            Console.WriteLine($"pFlow for Linux {LinuxAppIdentity.Release.Version}");
            Console.WriteLine("Usage:");
            Console.WriteLine("  pflow [--background] [--dev] [--models <dir>] [--engines <dir>]");
            Console.WriteLine("  pflow --version");
            Console.WriteLine("  pflow --list-mics");
            Console.WriteLine("  pflow --self-test-audio [--wav <path>] [--capture-seconds <sec>] [--models <dir>] [--engines <dir>]");
            Console.WriteLine("  pflow --self-test-keyd [--socket <path>]");
            Console.WriteLine("  pflow --self-test-ime [--socket <path>] [--allow-exe <path>] [--timeout-sec <n>]");
            Console.WriteLine("  pflow --self-test-wayland-paste --helper <path>");
            Console.WriteLine("  pflow --self-test-x11-paste");
            Console.WriteLine("  pflow --self-test-insert --mode <ime|paste|refuse> [--helper <path>] [--text <str>] [--timeout-sec <n>]");
            return 0;
        }

        if (args.Length > 0 && args[0] == "--version") {
            Console.WriteLine($"pFlow {LinuxAppIdentity.Release.Version}");
            return 0;
        }

        if (args.Length > 0 && args[0] == "--list-mics") {
            var sources = PulseAudioRecorder.ListSources();
            if (sources.Count == 0) {
                Console.WriteLine("No PulseAudio/PipeWire sources found.");
                return 0;
            }
            foreach (var source in sources) {
                Console.WriteLine($"{source.Name}\t{source.Description}\tmonitor={source.IsMonitor}");
            }
            return 0;
        }

        if (args.Length > 0 && args[0] == "--self-test-audio") {
            return await RunSelfTestAudioAsync(args[1..]);
        }

        if (args.Length > 0 && args[0] == "--self-test-keyd") {
            return await RunSelfTestKeydAsync(args[1..]);
        }

        if (args.Length > 0 && args[0] == "--self-test-ime") {
            return await RunSelfTestImeAsync(args[1..]);
        }

        if (args.Length > 0 && args[0] == "--self-test-wayland-paste") {
            return await RunSelfTestWaylandPasteAsync(args[1..]);
        }

        if (args.Length > 0 && args[0] == "--self-test-x11-paste") {
            return await RunSelfTestX11PasteAsync();
        }

        if (args.Length > 0 && args[0] == "--self-test-insert") {
            return await RunSelfTestInsertAsync(args[1..]);
        }

        return RunDesktopApp(args);
    }

    static int RunDesktopApp(string[] args)
    {
        bool dev = false, background = false;
        string? models = null, engines = null, keydSock = null, imeSock = null, allowExe = null;
        string? wlHelper = null, x11Helper = null, micSource = null, theme = null;
        string? copyText = null, copyReason = null, readyFile = null;

        for (int i = 0; i < args.Length; i++) {
            switch (args[i]) {
                case "--dev": dev = true; break;
                case "--background": background = true; break;
                case "--settings": background = false; break;
                case "--models" when i + 1 < args.Length: models = args[++i]; break;
                case "--engines" when i + 1 < args.Length: engines = args[++i]; break;
                case "--keyd-socket" when i + 1 < args.Length: keydSock = args[++i]; break;
                case "--ime-socket" when i + 1 < args.Length: imeSock = args[++i]; break;
                case "--allow-exe" when i + 1 < args.Length: allowExe = args[++i]; break;
                case "--wl-helper" when i + 1 < args.Length: wlHelper = args[++i]; break;
                case "--x11-capsule" when i + 1 < args.Length: x11Helper = args[++i]; break;
                case "--mic-source" when i + 1 < args.Length: micSource = args[++i]; break;
                case "--theme" when i + 1 < args.Length: theme = args[++i]; break;
                case "--show-copy-card" when i + 1 < args.Length: copyText = args[++i]; break;
                case "--copy-card-reason" when i + 1 < args.Length: copyReason = args[++i]; break;
                case "--ready-file" when i + 1 < args.Length: readyFile = args[++i]; break;
                default:
                    Console.Error.WriteLine($"Unknown option: {args[i]}");
                    return 2;
            }
        }

        using var app = new PFlowLinuxApp(new LinuxAppOptions(
            DevMode: dev,
            StartInBackground: background,
            ModelsDirectory: models,
            EnginesDirectory: engines,
            KeydSocketPath: keydSock,
            ImeSocketPath: imeSock,
            AllowedImeExe: allowExe,
            WaylandHelperPath: wlHelper,
            X11CapsuleHelperPath: x11Helper,
            MicrophoneSourceOverride: micSource,
            ThemeOverride: theme,
            ShowCopyCardText: copyText,
            ShowCopyCardReason: copyReason,
            ReadyFilePath: readyFile));
        return app.Run();
    }

    static async Task<int> RunSelfTestAudioAsync(string[] args)
    {
        string? wavPath = null;
        string? modelsOverride = null;
        string? enginesOverride = null;
        string? sourceDevice = null;
        double captureSeconds = 0;

        for (int i = 0; i < args.Length; i++) {
            switch (args[i]) {
                case "--wav" when i + 1 < args.Length: wavPath = args[++i]; break;
                case "--models" when i + 1 < args.Length: modelsOverride = args[++i]; break;
                case "--engines" when i + 1 < args.Length: enginesOverride = args[++i]; break;
                case "--source" when i + 1 < args.Length: sourceDevice = args[++i]; break;
                case "--capture-seconds" when i + 1 < args.Length:
                    captureSeconds = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete option: {args[i]}");
                    return 2;
            }
        }

        var paths = new LinuxPaths(LinuxAppIdentity.Dev);
        string modelsDir = modelsOverride ?? paths.ResolveModelsDirectory();
        string enginesDir = enginesOverride ?? paths.ResolveEnginesDirectory();

        if (captureSeconds > 0) {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(captureSeconds));
            float peakRms = 0;
            int chunks = 0;
            var recorder = new PulseAudioRecorder();
            var captured = await recorder.CaptureAsync(sourceDevice, rms => {
                chunks++;
                if (rms > peakRms) peakRms = rms;
            }, null, cts.Token);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Audio capture ok: samples={captured.Length} chunks={chunks} peakRms={peakRms:F4}"));
            if (captured.Length == 0) {
                Console.Error.WriteLine("Audio capture returned zero samples.");
                return 1;
            }
        }

        if (wavPath == null) {
            Console.WriteLine("No --wav provided; skipping speech transcription self-test.");
            return 0;
        }

        float[] samples = WaveAudio.Read16kMono(wavPath);
        string tempState = Path.Combine(Path.GetTempPath(), $"pflow-selftest-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(tempState);
        try {
            var diag = new DiagnosticRecorder();
            var log = TroubleshootingLog.Start(tempState, on: true, diag, clearAgainAfter: TimeSpan.FromMilliseconds(50));
            var prefs = new Preferences {
                ActivationKey = LinuxActivationKeys.DefaultId,
                SpeechListener = SpeechListeners.Parakeet,
                Language = "en",
                TroubleshootingLog = true
            };

            using var speech = new LinuxSpeechManager(enginesDir, modelsDir, log);
            var parakeetResult = await speech.TranscribeAsync(samples, prefs, CancellationToken.None);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Parakeet ({parakeetResult.UsedListener}): {parakeetResult.RecognitionMs:F0} ms | \"{parakeetResult.Text}\""));

            if (parakeetResult.UsedListener != SpeechListeners.Parakeet || string.IsNullOrWhiteSpace(parakeetResult.Text)) {
                Console.Error.WriteLine("Parakeet self-test did not produce a result.");
                return 1;
            }

            // Force Parakeet failure via a broken factory to verify fallback to real Whisper small keeping Parakeet selected.
            using var fallbackSpeech = new LinuxSpeechManager(
                _ => Task.FromException<IParakeetEngine>(new IOException("forced-self-test-failure")),
                (loadLive, ct) => LinuxWhisperWorker.StartAsync(enginesDir, modelsDir, loadLive, ct)
                    .ContinueWith<IWhisperEngine>(t => t.GetAwaiter().GetResult(), TaskContinuationOptions.ExecuteSynchronously),
                System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                log);

            var fallbackResult = await fallbackSpeech.TranscribeAsync(samples, prefs, CancellationToken.None);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Fallback ({fallbackResult.UsedListener}, selected={prefs.SpeechListener}, reason={fallbackResult.FallbackReason}): {fallbackResult.RecognitionMs:F0} ms | \"{fallbackResult.Text}\""));

            if (!fallbackResult.FellBack || fallbackResult.UsedListener != SpeechListeners.Whisper ||
                prefs.SpeechListener != SpeechListeners.Parakeet || string.IsNullOrWhiteSpace(fallbackResult.Text)) {
                Console.Error.WriteLine("Whisper fallback self-test failed.");
                return 1;
            }

            string logText = string.Join('\n', log.Lines());
            foreach (string word in parakeetResult.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
                string clean = word.Trim('.', ',', '!', '?', ';', ':', '"', '\'');
                if (clean.Length >= 4 && logText.Contains(clean, StringComparison.OrdinalIgnoreCase)) {
                    Console.Error.WriteLine("Privacy violation: dictated word appeared in troubleshooting log.");
                    return 1;
                }
            }

            await log.Switch(false);
            if (Directory.Exists(log.Folder)) {
                Console.Error.WriteLine("Troubleshooting log files were not removed when disabled.");
                return 1;
            }
            Console.WriteLine("Self-test passed: Parakeet ok, Whisper fallback ok, log word-free and cleaned.");
            return 0;
        } finally {
            try { Directory.Delete(tempState, recursive: true); } catch { }
        }
    }

    static async Task<int> RunSelfTestKeydAsync(string[] args)
    {
        string sock = KeydClient.DefaultSocketPath;
        for (int i = 0; i < args.Length; i++) {
            if (args[i] == "--socket" && i + 1 < args.Length) sock = args[++i];
        }

        using var client = new KeydClient(sock);
        using var trigger = new LinuxKeyTrigger(client);
        var actions = new List<TriggerAction>();
        trigger.ActionTriggered += a => actions.Add(a);

        await client.StartAsync(LinuxActivationKeys.KeyRightCtrl, hasAltGr: false, CancellationToken.None);
        bool letterAccepted = await client.SetKeyAsync(30, hasAltGr: false, CancellationToken.None);
        if (letterAccepted) {
            Console.Error.WriteLine("Keyd self-test failed: letter key was accepted.");
            return 1;
        }
        bool f8Accepted = await client.SetKeyAsync(66, hasAltGr: false, CancellationToken.None);
        bool backAccepted = await client.SetKeyAsync(LinuxActivationKeys.KeyRightCtrl, hasAltGr: false, CancellationToken.None);
        if (!f8Accepted || !backAccepted) {
            Console.Error.WriteLine("Keyd self-test failed: valid key switch failed.");
            return 1;
        }
        Console.WriteLine("Keyd self-test passed: connected, letter refused, Right Ctrl active.");
        return 0;
    }

    static async Task<int> RunSelfTestImeAsync(string[] args)
    {
        string? sock = null;
        string? allowExe = null;
        int timeoutSec = 10;
        bool waitFocus = false;
        for (int i = 0; i < args.Length; i++) {
            switch (args[i]) {
                case "--socket" when i + 1 < args.Length: sock = args[++i]; break;
                case "--allow-exe" when i + 1 < args.Length: allowExe = args[++i]; break;
                case "--timeout-sec" when i + 1 < args.Length: timeoutSec = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--wait-focus": waitFocus = true; break;
            }
        }

        string[]? allowed = allowExe != null ? [allowExe] : null;
        using var bridge = new ImeBridge(sock, allowed);
        bridge.Start();
        Console.WriteLine($"IME bridge listening on {bridge.SocketPath}");

        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (DateTime.UtcNow < deadline && (!bridge.FocusState.Connected || (waitFocus && !bridge.FocusState.Focused))) {
            await Task.Delay(50);
        }
        if (!bridge.FocusState.Connected) {
            Console.Error.WriteLine("IME self-test failed: no authorized IME peer connected.");
            return 1;
        }

        Console.WriteLine($"IME peer connected: engine={bridge.FocusState.Engine} focused={bridge.FocusState.Focused} password={bridge.FocusState.IsPassword}");
        if (bridge.FocusState.Focused && !bridge.FocusState.IsPassword) {
            var began = await bridge.BeginTakeAsync(LinuxActivationKeys.KeyRightCtrl, CancellationToken.None);
            var com = began.Ok && began.Nonce != null
                ? await bridge.CommitAsync("Fictional committed phrase.", began.Nonce, CancellationToken.None)
                : new ImeAck(false, began.Reason ?? "no_take");
            if (!began.Ok || !com.Ok) {
                Console.Error.WriteLine($"IME self-test failed: begin={began.Ok}/{began.Reason} commit={com.Ok}/{com.Reason}");
                return 1;
            }
            Console.WriteLine("IME self-test passed: commit on release acknowledged.");
        }
        return 0;
    }

    static async Task<int> RunSelfTestWaylandPasteAsync(string[] args)
    {
        string? helper = null;
        for (int i = 0; i < args.Length; i++) {
            if (args[i] == "--helper" && i + 1 < args.Length) helper = args[++i];
        }
        if (string.IsNullOrEmpty(helper)) {
            Console.Error.WriteLine("Missing --helper <path>.");
            return 2;
        }

        using var backend = await WaylandClipboardBackend.StartAsync(helper, CancellationToken.None);
        return await RunClipboardRoundTripSelfTestAsync(backend, "Wayland");
    }

    static async Task<int> RunSelfTestX11PasteAsync()
    {
        using var backend = new X11ClipboardBackend();
        return await RunClipboardRoundTripSelfTestAsync(backend, "X11");
    }

    static async Task<int> RunClipboardRoundTripSelfTestAsync(IClipboardPasteBackend backend, string label)
    {
        var initial = new ClipboardSnapshot([
            new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("Prior fictional clipboard")),
            new ClipboardMimeItem("image/png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        ]);
        uint cur = backend.CurrentSequence();
        var seeded = await backend.RestoreAsync(initial, cur, CancellationToken.None);
        if (seeded.Restored != true) {
            Console.Error.WriteLine($"{label} paste self-test failed: could not seed initial clipboard.");
            return 1;
        }

        using var inserter = new GuardedPasteInserter(backend, autoTick: false);
        var outcome = await inserter.PasteAsync("Fictional dictated text", "Fictional dictated text", keepCopyOnClipboard: false, CancellationToken.None);
        if (!outcome.Inserted) {
            Console.Error.WriteLine($"{label} paste self-test failed: {outcome.Status}");
            return 1;
        }
        await Task.Delay(GuardedPasteInserter.SingleLineRestoreMs + 100);
        inserter.TickPendingReturns();

        var restored = await backend.SnapshotAsync(CancellationToken.None);
        if (restored == null) {
            Console.Error.WriteLine($"{label} paste self-test failed: could not read restored clipboard.");
            return 1;
        }
        var png = restored.Value.Snapshot.Items.FirstOrDefault(i => i.MimeType == "image/png");
        var txt = restored.Value.Snapshot.Items.FirstOrDefault(i => i.MimeType.StartsWith("text/plain", StringComparison.Ordinal));
        if (png == null || png.Data.Length != 8 || txt == null || Encoding.UTF8.GetString(txt.Data) != "Prior fictional clipboard") {
            Console.Error.WriteLine($"{label} paste self-test failed: prior multi-MIME clipboard was not restored.");
            return 1;
        }

        Console.WriteLine($"{label} paste self-test passed: secret hint set, Ctrl+V sent, text+PNG restored.");
        return 0;
    }

    static async Task<int> RunSelfTestInsertAsync(string[] args)
    {
        string mode = "paste";
        string? helper = null;
        string? imeSock = null;
        string? allowExe = null;
        string text = "Fictional confirmed insert.";
        int timeoutSec = 20;
        string? readyFile = null;

        for (int i = 0; i < args.Length; i++) {
            switch (args[i]) {
                case "--mode" when i + 1 < args.Length: mode = args[++i]; break;
                case "--helper" when i + 1 < args.Length: helper = args[++i]; break;
                case "--socket" when i + 1 < args.Length: imeSock = args[++i]; break;
                case "--allow-exe" when i + 1 < args.Length: allowExe = args[++i]; break;
                case "--text" when i + 1 < args.Length: text = args[++i]; break;
                case "--timeout-sec" when i + 1 < args.Length: timeoutSec = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--ready-file" when i + 1 < args.Length: readyFile = args[++i]; break;
            }
        }

        var session = LinuxDesktopSession.Detect();
        if (session == LinuxSessionKind.Unknown) session = LinuxSessionKind.HyprlandWlroots;

        using var probe = new AtSpiTargetProbe();
        bool started = await probe.StartAsync(CancellationToken.None);
        if (!started) {
            Console.Error.WriteLine("Insert self-test failed: AT-SPI2 bus could not be enabled/connected.");
            return 1;
        }

        ImeBridge? bridge = null;
        IClipboardPasteBackend? pasteBackend = null;
        GuardedPasteInserter? pasteInserter = null;
        GnomeInputSourceMonitor? gnomeMonitor = null;
        string tempState = Path.Combine(Path.GetTempPath(), $"pflow-insert-selftest-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(tempState);
        try {
            if (session == LinuxSessionKind.GnomeWayland) {
                gnomeMonitor = new GnomeInputSourceMonitor();
                gnomeMonitor.Start();
            }
            if (mode == "ime" || (mode == "refuse" && session == LinuxSessionKind.GnomeWayland)) {
                string[]? allowed = allowExe != null ? [allowExe] : null;
                bridge = new ImeBridge(imeSock, allowed);
                bridge.Start();
            }
            if (mode == "paste" || !string.IsNullOrEmpty(helper)) {
                if (!string.IsNullOrEmpty(helper)) {
                    pasteBackend = await WaylandClipboardBackend.StartAsync(helper, CancellationToken.None);
                    pasteInserter = new GuardedPasteInserter(pasteBackend);
                } else if (session == LinuxSessionKind.X11) {
                    pasteBackend = new X11ClipboardBackend();
                    pasteInserter = new GuardedPasteInserter(pasteBackend);
                } else {
                    Console.Error.WriteLine("Missing --helper <path> for Wayland paste mode.");
                    return 2;
                }
            }

            if (!string.IsNullOrEmpty(readyFile)) {
                await File.WriteAllTextAsync(readyFile, "ready\n");
            }

            var winProvider = new LiveActiveWindowProvider(session);
            var store = LinuxSettingsStore.Open(tempState);
            var coord = new LinuxInsertionCoordinator(session, winProvider, probe, bridge, pasteInserter, store, gnomeInputSource: gnomeMonitor);

            var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
            ActiveWindowInfo? lastWin = null;
            TargetAccessibilitySnapshot lastA11y = TargetAccessibilitySnapshot.Unavailable("not-run");

            while (DateTime.UtcNow < deadline) {
                gnomeMonitor?.Refresh();
                lastWin = winProvider.GetActiveWindow();
                lastA11y = probe.ProbeFocused(lastWin is { Pid: > 0 } ? lastWin.Pid : null);

                if (mode == "ime" && bridge is { FocusState: { Connected: true, Focused: true } }) break;
                if (mode == "paste" && lastWin != null) break;
                if (mode == "refuse" &&
                    ((lastWin != null && (lastA11y.Available || NoTypePlaces.Refusal(lastWin.WindowClass, lastWin.FocusedClass, lastWin.Program, null) != null)) ||
                     (session == LinuxSessionKind.GnomeWayland && (lastA11y.Available || (gnomeMonitor != null && gnomeMonitor.Current.Available && !gnomeMonitor.Current.IsActive))))) {
                    break;
                }
                await Task.Delay(100);
            }

            Console.WriteLine(
                $"Target check: session={session} mode={mode} win={lastWin?.Program ?? "none"}/{lastWin?.WindowClass ?? "none"} pid={lastWin?.Pid ?? 0} " +
                $"imeConn={bridge?.FocusState.Connected ?? false} imeFocus={bridge?.FocusState.Focused ?? false} " +
                $"gnomeAdded={gnomeMonitor?.Current.IsAdded ?? false} gnomeActive={gnomeMonitor?.Current.IsActive ?? false} " +
                $"a11yEvents={probe.FocusEventCount} a11yDiag={probe.DiagnosticNote ?? "ok"} " +
                $"a11yAvail={lastA11y.Available} role={lastA11y.Role} readOnly={lastA11y.ReadOnly} " +
                $"pw={lastA11y.IsPassword} app={lastA11y.AppName ?? "none"} reason={lastA11y.Reason ?? "ok"}");

            if (mode == "refuse") {
                bool began = await coord.BeginTakeAsync(CancellationToken.None);
                if (!began) {
                    Console.WriteLine("Insert self-test passed (refuse at key-down): password or own window.");
                    return 0;
                }
                var refused = await coord.FinishTakeAsync(text, store.Preferences, CancellationToken.None);
                if (refused.Inserted || refused.RouteUsed != InsertionRoute.CopyCardOnly || refused.CopyCard == null || !refused.SavedToHistory) {
                    Console.Error.WriteLine($"Refuse self-test failed: inserted={refused.Inserted} route={refused.RouteUsed}");
                    return 1;
                }
                Console.WriteLine($"Insert self-test passed (refuse): route={refused.RouteUsed} history=true card={refused.CopyCard.Reason}");
                return 0;
            }

            if (mode == "paste" && pasteBackend != null) {
                var initial = new ClipboardSnapshot([
                    new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("Prior fictional clipboard")),
                    new ClipboardMimeItem("image/png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
                ]);
                uint cur = pasteBackend.CurrentSequence();
                var seeded = await pasteBackend.RestoreAsync(initial, cur, CancellationToken.None);
                if (seeded.Restored != true) {
                    Console.Error.WriteLine("Paste insert self-test failed: could not seed clipboard.");
                    return 1;
                }
            }

            if (!await coord.BeginTakeAsync(CancellationToken.None)) {
                Console.Error.WriteLine("Insert self-test failed: key-down refused.");
                return 1;
            }

            var outcome = await coord.FinishTakeAsync(text, store.Preferences, CancellationToken.None);
            var expectedRoute = mode == "ime" ? InsertionRoute.Ime : InsertionRoute.GuardedClipboardPaste;
            if (!outcome.Inserted || outcome.RouteUsed != expectedRoute || !outcome.SavedToHistory) {
                Console.Error.WriteLine($"Insert self-test failed: inserted={outcome.Inserted} route={outcome.RouteUsed} card={outcome.CopyCard?.Reason}");
                return 1;
            }

            if (mode == "paste" && pasteBackend != null) {
                await Task.Delay(GuardedPasteInserter.RestoreDelayMs(text) + 200);
                pasteInserter?.TickPendingReturns();
                var restored = await pasteBackend.SnapshotAsync(CancellationToken.None);
                var png = restored?.Snapshot.Items.FirstOrDefault(i => i.MimeType == "image/png");
                var txt = restored?.Snapshot.Items.FirstOrDefault(i => i.MimeType.StartsWith("text/plain", StringComparison.Ordinal));
                if (png == null || png.Data.Length != 8 || txt == null || Encoding.UTF8.GetString(txt.Data) != "Prior fictional clipboard") {
                    Console.Error.WriteLine("Paste insert self-test failed: prior multi-MIME clipboard was not restored.");
                    return 1;
                }
            }

            Console.WriteLine($"Insert self-test passed ({mode}): route={outcome.RouteUsed} history=true");
            return 0;
        } finally {
            gnomeMonitor?.Dispose();
            pasteInserter?.Dispose();
            pasteBackend?.Dispose();
            bridge?.Dispose();
            try { Directory.Delete(tempState, recursive: true); } catch { }
        }
    }
}
