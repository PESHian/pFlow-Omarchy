using System.Runtime.InteropServices;
using System.Text;
using PFlow.Core;
using PFlow.Linux.Audio;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;

namespace PFlow.Linux.UI;

public sealed record LinuxAppOptions(
    bool DevMode = false,
    bool StartInBackground = false,
    string? ModelsDirectory = null,
    string? EnginesDirectory = null,
    string? KeydSocketPath = null,
    string? ImeSocketPath = null,
    string? AllowedImeExe = null,
    string? WaylandHelperPath = null,
    string? X11CapsuleHelperPath = null,
    string? MicrophoneSourceOverride = null,
    string? ThemeOverride = null,
    string? ShowCopyCardText = null,
    string? ShowCopyCardReason = null,
    string? ReadyFilePath = null,
    IGnomeInputSourceMonitor? GnomeMonitorOverride = null);

/// Main Linux desktop application wiring GTK4 Settings, D-Bus tray, capsules, live preview,
/// Copy card, keyd/portal trigger, local speech, cue sounds, and single-transport insertion.
public sealed class PFlowLinuxApp : IDisposable
{
    readonly LinuxAppOptions options;
    readonly LinuxPaths paths;
    readonly LinuxReports reports;
    readonly LinuxSessionKind session;
    readonly StateStore store;
    readonly DiagnosticRecorder diagnostics = new();
    readonly SystemThemeMonitor themeMonitor = new();
    readonly IGnomeInputSourceMonitor? gnomeMonitor;
    IGnomeInputSourceSwitcher? gnomeSwitcher;
    readonly CancellationTokenSource appStopping = new();
    readonly string modelsDir;
    readonly string enginesDir;
    readonly string baseCss;
    readonly string? peshMarkPath;
    readonly bool hasAltGr;

    TroubleshootingLog? log;
    Gtk.Application? gtkApp;
    Gtk.CssProvider? cssProvider;
    LinuxTray? tray;
    SettingsWindow? settingsWindow;
    WaylandCapsuleWindow? waylandCapsule;
    X11CapsuleClient? x11Capsule;
    LivePreviewWindow? livePreview;
    CopyCardWindow? copyCard;

    LinuxSpeechManager? speechManager;
    ListenerSession? listeners;
    LinuxWhisperWorker? liveWhisperWorker;
    readonly SemaphoreSlim liveWorkerGate = new(1);
    ImeBridge? imeBridge;
    AtSpiTargetProbe? a11yProbe;
    WaylandClipboardBackend? wlClipboard;
    X11ClipboardBackend? x11Clipboard;
    GuardedPasteInserter? pasteInserter;
    LinuxInsertionCoordinator? coordinator;
    IActivationKeySource? keySource;
    LinuxKeyTrigger? keyTrigger;
    LinuxDictationLoop? dictationLoop;
    internal const string KeyHelperConnected = "Key helper connected";
    string keyHelperLabel = "Starting the key helper…";
    Phase currentPhase = Phase.Idle;
    double latestAudioLevel;
    bool initialized;
    bool servicesReady;
    bool pendingOpenSettings;
    bool disposed;

    internal static Gio.ApplicationFlags AppFlags => Gio.ApplicationFlags.DefaultFlags;

    public PFlowLinuxApp(LinuxAppOptions options)
    {
        this.options = options;
        LinuxPaths.ApplyPrivateUmask();
        paths = new LinuxPaths(LinuxAppIdentity.Current(options.DevMode));
        paths.EnsurePrivateDirectories();

        session = LinuxDesktopSession.Detect();
        hasAltGr = XkbLayoutInspector.HasAltGr();
        reports = new LinuxReports(paths, line => log?.Append(line));
        store = LinuxSettingsStore.Open(paths.ConfigDirectory, hasAltGr, reports);
        reports.AvailabilityChanged += OnReportAvailabilityChanged;
        if (!string.IsNullOrWhiteSpace(options.ThemeOverride) &&
            options.ThemeOverride is "dark" or "light" or "system") {
            store.Preferences.Theme = options.ThemeOverride;
        }

        modelsDir = options.ModelsDirectory ?? paths.ResolveModelsDirectory();
        enginesDir = options.EnginesDirectory ?? paths.ResolveEnginesDirectory();
        baseCss = LinuxTheme.LoadBaseCss(paths.AppBaseDirectory);
        peshMarkPath = ResolveAssetPath("PeshMark.png");

        gnomeMonitor = options.GnomeMonitorOverride
            ?? (session == LinuxSessionKind.GnomeWayland ? new GnomeInputSourceMonitor() : null);
    }

    public int Run()
    {
        if (session == LinuxSessionKind.HyprlandWlroots) {
            GtkLayerShell.PreloadBeforeGtkInit();
        }

        gtkApp = Gtk.Application.New(paths.Identity.AppId, AppFlags);
        gtkApp.OnActivate += (_, _) => _ = ActivateAsync();
        gtkApp.OnShutdown += (_, _) => ShutdownServices();
        return gtkApp.RunWithSynchronizationContext([]);
    }

    async Task ActivateAsync()
    {
        if (gtkApp == null) return;
        if (initialized) {
            if (servicesReady) OpenSettings();
            else pendingOpenSettings = true;
            return;
        }
        initialized = true;

        try {
            // Stay resident in the tray when Settings is closed.
            gtkApp.Hold();

            cssProvider = Gtk.CssProvider.New();
            if (Gdk.Display.GetDefault() is { } display) {
                Gtk.StyleContext.AddProviderForDisplay(display, cssProvider, 800);
            }
            ApplyTheme();

            themeMonitor.Changed += _ => PostUi(ApplyTheme);

            await StartBackgroundServicesAsync();
            await BuildUiWindowsAsync();
            servicesReady = true;

            if (!options.StartInBackground || pendingOpenSettings) {
                pendingOpenSettings = false;
                OpenSettings();
            }
            if (!string.IsNullOrWhiteSpace(options.ShowCopyCardText)) {
                copyCard?.ShowWords(
                    options.ShowCopyCardText,
                    options.ShowCopyCardReason ?? NoTypePlaces.Terminal);
            }

            _ = themeMonitor.StartAsync(CancellationToken.None).ContinueWith(_ => PostUi(ApplyTheme));

            if (!string.IsNullOrWhiteSpace(options.ReadyFilePath)) {
                try { File.WriteAllText(options.ReadyFilePath, "ready\n"); } catch { }
            }
        } catch (Exception ex) {
            Console.Error.WriteLine($"pFlow activation error: {ex}");
            QuitApp();
        }
    }

    internal static void BindDamage(LinuxSpeechManager manager, ListenerSession session, Action<Action> post)
        => manager.VerificationFailed += pack => post(() => _ = session.VerificationFailed(pack));

    internal static void BindSpeech(LinuxDictationLoop loop, Action<Action> post,
        Action<string> notify, Action<DictationResult> completed)
    {
        loop.SpeechCompleted += result => post(() => {
            if (string.IsNullOrWhiteSpace(result.Text)) {
                try { notify("No speech was found. Check the microphone and try again."); }
                catch { }
            }
            completed(result);
        });
    }

    async Task StartBackgroundServicesAsync()
    {
        log = TroubleshootingLog.Start(paths.StateDirectory, store.Preferences.TroubleshootingLog, diagnostics);
        var files = new ListenerFiles(modelsDir, paths.UserDataDirectory);
        speechManager = new LinuxSpeechManager(enginesDir, modelsDir, files, log);
        listeners = new(store, files, speechManager, action => dictationLoop?.WhileIdle(action) ?? action(),
            () => LinuxSettingsStore.SavePreferences(store, hasAltGr), appStopping.Token);
        BindDamage(speechManager, listeners, PostUi);
        _ = listeners.Scan();
        _ = Task.Run(async () => {
            if (LiveTextModes.ShowsPreview(store.Preferences.LiveTextMode)) {
                await PrewarmLiveWhisperAsync(appStopping.Token);
            }
        });

        if (session == LinuxSessionKind.GnomeWayland) {
            gnomeSwitcher = new GnomeInputSourceSwitcher(
                Path.Combine(paths.ConfigDirectory, "gnome-input-restore.json"),
                log);
            gnomeSwitcher.RecoverIfNeeded();
        }

        if (session is LinuxSessionKind.GnomeWayland or LinuxSessionKind.HyprlandWlroots ||
            !string.IsNullOrWhiteSpace(options.ImeSocketPath)) {
            string[] allowedIme = !string.IsNullOrWhiteSpace(options.AllowedImeExe)
                ? [options.AllowedImeExe]
                : ImeBridge.AllowedPeerExesForSession(session);
            try {
                imeBridge = new ImeBridge(options.ImeSocketPath, allowedIme);
                imeBridge.Start();
            } catch (Exception ex) {
                log.Append($"ime bridge unavailable: {ex.GetType().Name}");
            }
        }

        a11yProbe = new AtSpiTargetProbe();
        _ = a11yProbe.StartAsync(CancellationToken.None);

        if (session == LinuxSessionKind.HyprlandWlroots) {
            string? helper = ResolveHelperPath(options.WaylandHelperPath, "pflow-wl-helper");
            if (helper != null) {
                try {
                    wlClipboard = await Task.Run(() => WaylandClipboardBackend.StartAsync(helper, CancellationToken.None));
                    pasteInserter = new GuardedPasteInserter(wlClipboard, log: log);
                } catch (Exception ex) {
                    log.Append($"wl-helper unavailable: {ex.GetType().Name}");
                }
            }
        } else if (session == LinuxSessionKind.X11) {
            try {
                x11Clipboard = new X11ClipboardBackend();
                pasteInserter = new GuardedPasteInserter(x11Clipboard, log: log);
            } catch (Exception ex) {
                log.Append($"x11 clipboard unavailable: {ex.GetType().Name}");
            }
        }

        StartKeySource();

        var winProvider = new LiveActiveWindowProvider(session);
        coordinator = new LinuxInsertionCoordinator(
            session,
            winProvider,
            a11yProbe,
            imeBridge,
            pasteInserter,
            store,
            onCopyCard: offer => PostUi(() => copyCard?.ShowWords(offer.Text, offer.Reason, offer.Card, offer.AfterCopy, offer.Saved)),
            log: log,
            gnomeInputSource: gnomeMonitor,
            runHistoryWrite: InvokeOnUiAsync,
            copySecretToClipboard: (text, _) => CopySecretToClipboardAsync(text, windowIsFocused: false),
            gnomeSwitcher: gnomeSwitcher,
            keydClient: keySource as KeydClient);
        coordinator.LogViewerListIfUnavailable();

        if (keyTrigger != null) {
            var captureSource = new PulseAudioCaptureSource(log);
            var cuePlayer = new PulseAudioCuePlayer(line => log?.Append(line), () => store.Preferences.RecordingSound);
            dictationLoop = new LinuxDictationLoop(
                keyTrigger,
                captureSource,
                (samples, prefs, ct) => speechManager.TranscribeAsync(samples, prefs, ct),
                coordinator,
                store.Preferences,
                log: log,
                sourceDeviceProvider: () => options.MicrophoneSourceOverride,
                liveRecognizerFunc: RecognizeLiveWindowAsync,
                cuePlayer: cuePlayer, speech: speechManager) { HoldIdle = IdleInhibitor.Hold, Reports = reports };
            dictationLoop.Enabled = store.Preferences.Enabled;
            dictationLoop.PhaseChanged += OnDictationPhaseChanged;
            dictationLoop.AudioLevelChanged += level => {
                latestAudioLevel = level;
                x11Capsule?.PushLevel(level);
            };
            dictationLoop.LiveTextUpdated += text => PostUi(() => OnLiveTextUpdated(text));
            dictationLoop.TemplateNoticeRaised += notice => PostUi(() => NotifyTemplateUnavailable(notice));
            BindSpeech(dictationLoop, PostUi, message =>
                gtkApp?.SendNotification("pflow-no-speech", Gio.Notification.New(message)), result => {
                listeners.Completed(result);
            });
        }

        tray = new LinuxTray(session, paths.AppBaseDirectory);
        tray.CenterCapsuleRequested += () => PostUi(() => MoveCapsule(-1, -1));
        tray.OpenSettingsRequested += () => PostUi(OpenSettings);
        tray.OpenHistoryRequested += () => PostUi(OpenHistory);
        tray.EnabledToggled += enabled => PostUi(() => SetDictationEnabled(enabled));
        tray.CancelRequested += () => PostUi(() => dictationLoop?.CancelTake());
        tray.QuitRequested += () => PostUi(QuitApp);
        try {
            await Task.Run(() => tray.StartAsync(CancellationToken.None));
        } catch (Exception ex) {
            log.Append($"tray unavailable: {ex.GetType().Name}");
        }

        if (gnomeMonitor != null) {
            gnomeMonitor.StatusChanged += status => PostUi(() => {
                settingsWindow?.UpdateGnomeStatus(status);
                tray?.UpdateState(currentPhase, store.Preferences.Enabled, status);
            });
            _ = Task.Run(() => gnomeMonitor.Start());
        }
    }

    bool altUnavailable;
    string KeyStatus() => DesktopKeyReservation.Status(keyHelperLabel, store.Preferences.ActivationKey, store.Preferences.Enabled, altUnavailable);

    void SetKeyHelperLabel(string label)
    {
        keyHelperLabel = label;
        PostUi(() => settingsWindow?.UpdateKeyHelperStatus(KeyStatus()));
    }

    internal static IActivationKeySource CreateKeySource(string? socketPath, bool installed,
        TroubleshootingLog? log, Action<string> status)
    {
        // A packaged helper can start after the desktop, before even its socket exists.
        if (socketPath == null && !installed && !File.Exists(KeydClient.DefaultSocketPath)) {
            status("Using the desktop shortcut instead of the key helper");
            return new PortalShortcutListener();
        }
        const string connecting = "Connecting to the key helper…";
        var client = new KeydClient(socketPath ?? KeydClient.DefaultSocketPath, log, waitForHelper: true);
        status(connecting);
        client.HelperMissing += () => status("The key helper is off. To turn it on, open a terminal and run: sudo systemctl enable --now pflow-keyd");
        client.ReadyChanged += ready => status(ready ? KeyHelperConnected : connecting);
        return client;
    }

    void StartKeySource()
    {
        keySource = CreateKeySource(options.KeydSocketPath, ResolveHelperPath(null, "pflow-keyd") != null,
            log, SetKeyHelperLabel);
        keyTrigger = new LinuxKeyTrigger(keySource);
        var stopping = appStopping.Token;
        if (keySource is KeydClient helper && DesktopKeyReservation.Create(session) is { } reservation) {
            keyTrigger.Desktop = reservation;
            _ = Task.Run(() => reservation.RunAsync(
                () => store.Preferences.Enabled ? helper.ArmedKey : 0,
                unavailable => PostUi(() => {
                    altUnavailable = unavailable;
                    settingsWindow?.UpdateKeyHelperStatus(KeyStatus());
                }), stopping), stopping);
        } else {
            altUnavailable = true;
        }
        _ = Task.Run(() => keyTrigger.StartAsync(store.Preferences, hasAltGr, stopping), stopping).ContinueWith(t => {
            if (stopping.IsCancellationRequested || !t.IsFaulted) return;
            SetKeyHelperLabel(keySource is KeydClient ? "Could not set the key with the key helper" :
                "No shortcut available. Install the key helper.");
            log?.Append("key source start failed");
        });
    }

    async Task BuildUiWindowsAsync()
    {
        if (gtkApp == null) return;

        copyCard = new CopyCardWindow(
            gtkApp,
            copyToClipboard: text => CopySecretToClipboardAsync(text, windowIsFocused: false),
            copyFocusedToClipboard: text => CopySecretToClipboardAsync(text, windowIsFocused: true),
            notifier: !GtkLayerShell.IsSupported() ? new DesktopNotificationBridge(log) : null,
            peshMarkPath: peshMarkPath,
            log: log);
        if (dictationLoop?.Failures != null) copyCard.Bind(dictationLoop.Failures);

        if (session == LinuxSessionKind.HyprlandWlroots) {
            waylandCapsule = new WaylandCapsuleWindow(gtkApp, store) {
                AudioLevel = () => latestAudioLevel,
            };
            waylandCapsule.Moved += MoveCapsule;
            if (keySource is KeydClient keyd) keyd.OverCapsule = () => waylandCapsule.PointerInside;
        } else if (session == LinuxSessionKind.X11) {
            string? x11Helper = ResolveHelperPath(options.X11CapsuleHelperPath, "pflow-capsule-x11");
            if (x11Helper != null) {
                x11Capsule = await Task.Run(() => X11CapsuleClient.StartAsync(x11Helper, CancellationToken.None));
                if (x11Capsule != null) {
                    x11Capsule.SetStyle(store.Preferences.Waveform);
                    x11Capsule.SetPalette(LinuxTheme.Resolve(store.Preferences, themeMonitor.PrefersLight).CapsuleStops);
                    x11Capsule.Move((int)store.Preferences.CapsuleX, (int)store.Preferences.CapsuleY);
                    x11Capsule.Moved += (x, y) => PostUi(() => MoveCapsule(x, y));
                }
            }
        }
        // GNOME Wayland intentionally creates no floating capsule window (Decision #10).

        // Live preview is available on every session type, GNOME Wayland included.
        livePreview = new LivePreviewWindow(gtkApp, peshMarkPath);

        tray?.UpdateState(Phase.Idle, store.Preferences.Enabled, gnomeMonitor?.Current);
    }

    SettingsWindow EnsureSettingsWindow()
    {
        if (settingsWindow != null) return settingsWindow;
        settingsWindow = new SettingsWindow(
            gtkApp!,
            store,
            paths,
            session,
            keyTrigger,
            gnomeMonitor,
            log!,
            listeners!,
            hasAltGr,
            isBusy: () => dictationLoop?.IsBusy ?? false,
            keyHelperStatus: KeyStatus,
            copyToClipboard: text => CopySecretToClipboardAsync(text, windowIsFocused: true),
            onAppearanceChanged: ApplyTheme,
            onTroubleshootingToggled: on => _ = log?.Switch(on),
            peshMarkPath: peshMarkPath, reports: reports);
        settingsWindow.Closed += () => settingsWindow = null;
        settingsWindow.NotifyThemeChanged(themeMonitor.PrefersLight);
        return settingsWindow;
    }

    void OpenSettings() => EnsureSettingsWindow().Present();

    void OpenHistory() => EnsureSettingsWindow().OpenHistoryPage();

    void OnDictationPhaseChanged(Phase phase)
    {
        PostUi(() => {
            currentPhase = phase;
            settingsWindow?.UpdateSoundAvailability();
            tray?.UpdateState(phase, store.Preferences.Enabled, gnomeMonitor?.Current);
            waylandCapsule?.SetPhase(phase);
            x11Capsule?.SetPhase(phase);

            if (phase is Phase.Recording or Phase.Continuous) {
                copyCard?.Dismiss();
                string listenerLabel = listeners?.Active?.Name ?? "Whisper";
                livePreview?.Begin(listenerLabel);
            } else if (phase is Phase.Processing or Phase.Inserting) {
                livePreview?.Finishing();
            } else {
                livePreview?.Clear();
            }
        });
    }

    void OnLiveTextUpdated(string text)
    {
        if (livePreview == null || !LiveTextModes.ShowsPreview(store.Preferences.LiveTextMode)) return;
        livePreview.ShowText(text);
        if (!livePreview.IsVisible) livePreview.Reveal();
    }

    void NotifyTemplateUnavailable(string notice)
    {
        if (gtkApp == null) return;
        try {
            var notification = Gio.Notification.New("Template unavailable");
            notification.SetBody(notice);
            gtkApp.SendNotification("pflow-template-unavailable", notification);
        } catch { }
    }

    void MoveCapsule(int x, int y)
    {
        store.Preferences.CapsuleX = x;
        store.Preferences.CapsuleY = y;
        waylandCapsule?.ApplyPosition();
        x11Capsule?.Move(x, y);
        try { LinuxSettingsStore.SavePreferences(store, hasAltGr); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Append("capsule position save failed"); }
    }

    void SetDictationEnabled(bool enabled)
    {
        bool previous = store.Preferences.Enabled;
        store.Preferences.Enabled = enabled;
        try {
            LinuxSettingsStore.SavePreferences(store, hasAltGr);
        } catch (Exception ex) {
            store.Preferences.Enabled = previous;
            log?.Append($"save enabled failed: {ex.GetType().Name}");
            tray?.UpdateState(currentPhase, previous, gnomeMonitor?.Current);
            return;
        }
        if (dictationLoop != null) {
            dictationLoop.Enabled = enabled;
            if (!enabled) dictationLoop.CancelTake();
        }
        settingsWindow?.UpdateKeyHelperStatus(KeyStatus());
        tray?.UpdateState(currentPhase, enabled, gnomeMonitor?.Current);
    }

    void ApplyTheme()
    {
        if (cssProvider != null) {
            string css = LinuxTheme.BuildCss(store.Preferences, themeMonitor.PrefersLight, baseCss);
            cssProvider.LoadFromString(css);
        }
        waylandCapsule?.ApplyTheme(themeMonitor.PrefersLight);
        if (x11Capsule != null) {
            x11Capsule.SetStyle(store.Preferences.Waveform);
            x11Capsule.SetPalette(LinuxTheme.Resolve(store.Preferences, themeMonitor.PrefersLight).CapsuleStops);
        }
        settingsWindow?.NotifyThemeChanged(themeMonitor.PrefersLight);
    }

    async Task PrewarmLiveWhisperAsync(CancellationToken cancel)
    {
        await liveWorkerGate.WaitAsync(cancel);
        try {
            if (liveWhisperWorker == null || liveWhisperWorker.Exited) {
                liveWhisperWorker?.Dispose();
                liveWhisperWorker = await LinuxWhisperWorker.StartAsync(enginesDir, modelsDir, loadLiveModel: true, cancel, baseOnly: true);
                log?.Append("live whisper ready");
            }
        } catch {
        } finally {
            liveWorkerGate.Release();
        }
    }

    async Task<LiveWorkerProtocol.Response> RecognizeLiveWindowAsync(
        LiveWindowRequest request,
        string language,
        TimeSpan limit,
        CancellationToken cancel)
    {
        await liveWorkerGate.WaitAsync(cancel);
        try {
            if (liveWhisperWorker == null || liveWhisperWorker.Exited) {
                liveWhisperWorker?.Dispose();
                liveWhisperWorker = await LinuxWhisperWorker.StartAsync(enginesDir, modelsDir, loadLiveModel: true, cancel, baseOnly: true);
            }
            return await liveWhisperWorker.RecognizeLiveAsync(request, language, limit, cancel);
        } finally {
            liveWorkerGate.Release();
        }
    }

    internal static async Task<bool> TryCopySecretClipboardAsync(
        LinuxSessionKind session,
        string? displayEnv,
        Func<string, Task<bool>>? tryWayland,
        Func<string, Task<bool>>? tryX11,
        Func<string, Task<bool>> tryGdk,
        string text,
        bool windowIsFocused = false)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (tryWayland != null && await tryWayland(text)) return true;
        if (tryX11 != null && !string.IsNullOrEmpty(displayEnv) && await tryX11(text)) return true;
        // Pure-Wayland Mutter ignores unfocused wl_data_device.set_selection; allow GDK only when focused.
        if (session == LinuxSessionKind.GnomeWayland && !windowIsFocused) return false;
        return await tryGdk(text);
    }

    Task<bool> CopySecretToClipboardAsync(string text, bool windowIsFocused = false)
    {
        Func<string, Task<bool>>? tryWl = wlClipboard == null
            ? null
            : async t => {
                uint? seq = await Task.Run(() => wlClipboard.SetSecretTextAsync(t, wlClipboard.CurrentSequence(), CancellationToken.None));
                return seq.HasValue;
            };

        string? displayEnv = Environment.GetEnvironmentVariable("DISPLAY");
        Func<string, Task<bool>>? tryX11 = (x11Clipboard != null || (session == LinuxSessionKind.GnomeWayland && !string.IsNullOrEmpty(displayEnv)))
            ? async t => {
                if (x11Clipboard == null && session == LinuxSessionKind.GnomeWayland && !string.IsNullOrEmpty(displayEnv)) {
                    try { x11Clipboard = new X11ClipboardBackend(); } catch { }
                }
                if (x11Clipboard == null) return false;
                uint? seq = await Task.Run(() => x11Clipboard.SetSecretTextAsync(t, x11Clipboard.CurrentSequence(), CancellationToken.None));
                return seq.HasValue;
            }
            : null;

        return TryCopySecretClipboardAsync(
            session,
            displayEnv,
            tryWl,
            tryX11,
            TrySetGdkClipboardOnUiAsync,
            text,
            windowIsFocused);
    }

    async Task<bool> TrySetGdkClipboardOnUiAsync(string text)
    {
        var tcs = new TaskCompletionSource<bool>();
        PostUi(() => {
            try {
                if (Gdk.Display.GetDefault() is { } display) {
                    var clipboard = display.GetClipboard();
                    bool ok = TrySetGdkSecretClipboard(clipboard.Handle.DangerousGetHandle(), text);
                    tcs.TrySetResult(ok);
                    return;
                }
            } catch { }
            tcs.TrySetResult(false);
        });
        return await tcs.Task;
    }

    void QuitApp()
    {
        if (gtkApp == null) return;
        gtkApp.Release();
        gtkApp.Quit();
    }

    void ShutdownServices()
    {
        Dispose();
    }

    static void PostUi(Action action)
    {
        GLib.Functions.IdleAdd(0, () => {
            try { action(); } catch { }
            return false;
        });
    }

    Task<T> InvokeOnUiAsync<T>(Func<T> func)
    {
        if (disposed || appStopping.IsCancellationRequested) {
            return Task.FromResult(default(T)!);
        }
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reg = appStopping.Token.Register(() => tcs.TrySetCanceled());
        GLib.Functions.IdleAdd(0, () => {
            try {
                tcs.TrySetResult(func());
            } catch (Exception ex) {
                tcs.TrySetException(ex);
            } finally {
                reg.Dispose();
            }
            return false;
        });
        return tcs.Task;
    }

    string? ResolveAssetPath(string fileName)
    {
        string[] candidates = [
            Path.Combine(paths.AppBaseDirectory, "Assets", fileName),
            Path.Combine("/usr/lib/pflow/Assets", fileName),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    string? ResolveHelperPath(string? explicitPath, string binaryName)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath)) return explicitPath;
        string[] candidates = [
            Path.Combine(paths.AppBaseDirectory, binaryName),
            Path.Combine(enginesDir, binaryName),
            Path.Combine("/usr/lib/pflow", binaryName),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    static bool TrySetGdkSecretClipboard(nint clipboardHandle, string text)
    {
        if (clipboardHandle == 0) return false;
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        byte[] secret = Encoding.ASCII.GetBytes(GuardedPasteInserter.PasswordManagerHintValue);
        nint textBytes = g_bytes_new(utf8, (nuint)utf8.Length);
        nint hintBytes = g_bytes_new(secret, (nuint)secret.Length);
        if (textBytes == 0 || hintBytes == 0) {
            if (textBytes != 0) g_bytes_unref(textBytes);
            if (hintBytes != 0) g_bytes_unref(hintBytes);
            return false;
        }
        try {
            nint pText = gdk_content_provider_new_for_bytes("text/plain;charset=utf-8", textBytes);
            nint pHint = gdk_content_provider_new_for_bytes(GuardedPasteInserter.PasswordManagerHintMime, hintBytes);
            if (pText == 0 || pHint == 0) {
                if (pText != 0) g_object_unref(pText);
                if (pHint != 0) g_object_unref(pHint);
                return false;
            }
            // gdk_content_provider_new_union takes ownership of the elements.
            nint[] providers = [pText, pHint];
            nint union = gdk_content_provider_new_union(providers, (nuint)providers.Length);
            if (union == 0) {
                g_object_unref(pText);
                g_object_unref(pHint);
                return false;
            }
            try {
                return gdk_clipboard_set_content(clipboardHandle, union);
            } finally {
                g_object_unref(union);
            }
        } finally {
            g_bytes_unref(textBytes);
            g_bytes_unref(hintBytes);
        }
    }

    [DllImport("libglib-2.0.so.0")]
    static extern nint g_bytes_new(byte[] data, nuint size);
    [DllImport("libglib-2.0.so.0")]
    static extern void g_bytes_unref(nint bytes);
    [DllImport("libgobject-2.0.so.0")]
    static extern void g_object_unref(nint obj);
    [DllImport("libgtk-4.so.1")]
    static extern nint gdk_content_provider_new_for_bytes([MarshalAs(UnmanagedType.LPUTF8Str)] string mimeType, nint bytes);
    [DllImport("libgtk-4.so.1")]
    static extern nint gdk_content_provider_new_union(nint[] providers, nuint nProviders);
    [DllImport("libgtk-4.so.1")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool gdk_clipboard_set_content(nint clipboard, nint provider);

    void OnReportAvailabilityChanged() => GLib.Functions.IdleAdd(0, () => {
        if (appStopping.IsCancellationRequested) return false;
        reports.ClearUnavailable(store.Preferences, () => {
            try { LinuxSettingsStore.SavePreferences(store, hasAltGr); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        });
        return false;
    });

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        reports.AvailabilityChanged -= OnReportAvailabilityChanged;
        try { appStopping.Cancel(); } catch { }
        try { dictationLoop?.Dispose(); } catch { }
        try { keyTrigger?.Dispose(); } catch { }
        try { keySource?.Dispose(); } catch { }
        try { tray?.Dispose(); } catch { }
        try { gnomeSwitcher?.Dispose(); } catch { }
        try { gnomeMonitor?.Dispose(); } catch { }
        try { themeMonitor.Dispose(); } catch { }
        try { waylandCapsule?.Dispose(); } catch { }
        try { x11Capsule?.Dispose(); } catch { }
        try { livePreview?.Dispose(); } catch { }
        try { copyCard?.Dispose(); } catch { }
        try { settingsWindow?.Dispose(); } catch { }
        try { pasteInserter?.Dispose(); } catch { }
        try { wlClipboard?.Dispose(); } catch { }
        try { x11Clipboard?.Dispose(); } catch { }
        try { imeBridge?.Dispose(); } catch { }
        try { a11yProbe?.Dispose(); } catch { }
        try { liveWhisperWorker?.Dispose(); } catch { }
        try { speechManager?.Dispose(); } catch { }
        liveWorkerGate.Dispose();
        appStopping.Dispose();
    }
}
