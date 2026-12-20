using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;
using PFlow.Linux.UI;
using Tmds.DBus.Protocol;

namespace PFlow.Linux.Tests;

[SupportedOSPlatform("linux")]
static class Phase2Tests
{
    public static async Task RunAllAsync(Action<string, bool, string?> check)
    {
        await TestHeldEditorKeys(check);
        TestSessionAndAltGrDetection(check);
        TestRuntimeDirValidation(check);
        await TestPortalShortcutListenerAsync(check);
        TestTargetGuardFailClosed(check);
        await TestMissingViewerListRefusesAllAndLogsOnceAsync(check);
        await TestAtSpiFocusCacheAndPidMatchAsync(check);
        await TestAtSpiStartNeverSetsScreenReaderEnabledAsync(check);
        await TestGuardedPasteAndClipboardHoldAsync(check);
        await TestSnapshotPartialFailureRefusesPasteAsync(check);
        await TestImeBridgePeerCredAndNonceAsync(check);
        await TestImeCommitTimeoutNeverPastesAsync(check);
        await TestDictationLoopEndToEndAsync(check);
        await TestLateKeyHelperAsync(check);
        await TestKeydDaemonSocketAndAbuseAsync(check);
        await TestX11ClipboardUnderXvfbAsync(check);
    }

    static async Task TestHeldEditorKeys(Action<string, bool, string?> check)
    {
        foreach (var key in new[] { "editor_return", "editor_keypad", "editor_left", "editor_right" }) {
            var receipt = new HeldEditorKeys();
            receipt.Press(key);
            check($"{key} missing confirmation blocks paste", !receipt.Safe(null), null);
            check($"{key} plain key confirmed", receipt.Safe(key) && !receipt.Safe("other"), null);
            receipt.Confirm(key);
            check($"{key} consumed once", receipt.Safe(null) && !receipt.Safe(key), null);
            receipt.Press(key);
            check($"{key} old confirmation cannot cover the next press", !receipt.Safe(null), null);
        }

        string dir = Path.Combine(Path.GetTempPath(), $"pflow-held-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(dir);
        try {
            var store = LinuxSettingsStore.Open(dir);
            using var client = new KeydClient();
            using var trigger = new LinuxKeyTrigger(client);
            var ime = new FakeImeBridge();
            var cards = new List<CopyCardOffer>();
            var coord = new LinuxInsertionCoordinator(LinuxSessionKind.GnomeWayland,
                new FixedWindowProvider(null),
                new FixedA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Entry, "chromium")),
                ime, null, store, onCopyCard: cards.Add);
            using var loop = new LinuxDictationLoop(trigger, new FakeAudioSource(),
                (_, _, _) => Task.FromResult(new DictationResult("Fictional hello.", SpeechListeners.Base,
                    SpeechListeners.Base, false, null, 20)), coord, store.Preferences);
            client.HandleLine("down 1000");
            client.HandleLine("editor_return 1301");
            check("modified Enter keeps capture", trigger.Recording, null);
            client.HandleLine("up 1700");
            await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(4));
            check("modified Enter kept once with Copy and no commit", ime.Committed.Count == 0 &&
                cards.Count == 1 && cards[0].Reason == "pFlow couldn't paste here safely." &&
                UI.CopyCardWindow.CardLines(cards[0].Reason, cards[0].Card).Reason == cards[0].Reason &&
                store.History.Count == 1 && store.History[0].InsertionStatus != "Inserted", null);
            client.HandleLine("down 3000");
            client.HandleLine("up 3700");
            await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(4));
            check("next take delivers once without a stale refusal", ime.Committed.Count == 1 &&
                cards.Count == 1 && store.History.Count == 2, null);
        } finally { Directory.Delete(dir, true); }
    }

    static async Task TestLateKeyHelperAsync(Action<string, bool, string?> check)
    {
        using var packaged = PFlowLinuxApp.CreateKeySource(null, installed: true, null, _ => { });
        check("Packaged app waits for its helper even before the socket exists", packaged is KeydClient, null);
        using (var stopping = new CancellationTokenSource()) {
            using var absent = new KeydClient(Path.Combine(Path.GetTempPath(), $"pf-absent-{Guid.NewGuid():N}.sock"), waitForHelper: true);
            var pending = absent.StartAsync(100, false, stopping.Token);
            stopping.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(2)); } catch (OperationCanceledException) { }
            check("Quit cancels the wait for a missing key helper", pending.IsCanceled, null);
        }
        foreach (bool missing in new[] { false, true }) {
            string path = Path.Combine(Path.GetTempPath(), $"pf-late-{Guid.NewGuid():N}.sock");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(14));
            var token = timeout.Token;
            using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            if (!missing) server.Bind(new UnixDomainSocketEndPoint(path));
            string status = "";
            using var source = PFlowLinuxApp.CreateKeySource(path, true, null, label => Volatile.Write(ref status, label));
            using var trigger = new LinuxKeyTrigger(source);
            var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            source.KeyDown += _ => pressed.TrySetResult();
            try {
                var startup = trigger.StartAsync(new Preferences { ActivationKey = "rightAlt" }, false, token);
                if (missing) {
                    for (int i = 0; i < 100 && !Volatile.Read(ref status).Contains("The key helper is off."); i++)
                        await Task.Delay(50, token);
                    check("Missing helper explains how to recover and keeps trying",
                        status == "The key helper is off. To turn it on, open a terminal and run: sudo systemctl enable --now pflow-keyd" && !startup.IsCompleted, null);
                }
                bool refused = !await source.SetKeyAsync(97, false, token);
                if (missing) server.Bind(new UnixDomainSocketEndPoint(path));
                server.Listen(2);
                if (startup.IsCompleted) await startup;
                for (int attempt = 0; attempt < 2; attempt++) {
                    using var peer = await server.AcceptAsync(token);
                    using var stream = new NetworkStream(peer);
                    using var reader = new StreamReader(stream);
                    string? command = await reader.ReadLineAsync(token);
                    check($"Helper waits for saved key acknowledgement (missing={missing}, connect={attempt})",
                        (missing && attempt == 0 ? status.Contains("The key helper is off.") : Volatile.Read(ref status) == "Connecting to the key helper…") &&
                        source is KeydClient { IsConnected: false } && (attempt != 0 || !startup.IsCompleted), null);
                    check("A refused change never arms on reconnect", refused && command == $"set_key 100 altgr=0 held={Trigger.DoubleTapMs}", command);
                    if (!missing && attempt == 0) await Task.Delay(2200, token);
                    await stream.WriteAsync("ok key 100\n"u8.ToArray(), token);
                    await startup.WaitAsync(token);
                    while (Volatile.Read(ref status) != "Key helper connected") await Task.Delay(10, token);
                    if (attempt == 0) {
                        await stream.WriteAsync("down 1234\nup 1300\n"u8.ToArray(), token);
                        await pressed.Task.WaitAsync(token);
                        var change = source.SetKeyAsync(97, false, token);
                        await reader.ReadLineAsync(token);
                        await stream.WriteAsync("error refused\n"u8.ToArray(), token);
                        refused &= !await change;
                    }
                }
                check("Late helper arms saved Right Alt without a window", pressed.Task.IsCompleted, null);
            } catch (Exception ex) {
                check("Late helper arms saved Right Alt without a window", false, ex.GetType().Name);
            } finally { File.Delete(path); }
        }
    }

    static void TestSessionAndAltGrDetection(Action<string, bool, string?> check)
    {
        var hyprEnv = new Dictionary<string, string?> {
            ["WAYLAND_DISPLAY"] = "wayland-1",
            ["HYPRLAND_INSTANCE_SIGNATURE"] = "abc",
            ["XDG_CURRENT_DESKTOP"] = "Hyprland",
        };
        check("detects Hyprland/wlroots session",
            LinuxDesktopSession.Detect(k => hyprEnv.GetValueOrDefault(k)) == LinuxSessionKind.HyprlandWlroots, null);

        var gnomeEnv = new Dictionary<string, string?> {
            ["WAYLAND_DISPLAY"] = "wayland-0",
            ["XDG_CURRENT_DESKTOP"] = "ubuntu:GNOME",
        };
        check("detects GNOME Wayland session",
            LinuxDesktopSession.Detect(k => gnomeEnv.GetValueOrDefault(k)) == LinuxSessionKind.GnomeWayland, null);

        var x11Env = new Dictionary<string, string?> {
            ["DISPLAY"] = ":0",
            ["XDG_SESSION_TYPE"] = "x11",
        };
        check("detects X11 session",
            LinuxDesktopSession.Detect(k => x11Env.GetValueOrDefault(k)) == LinuxSessionKind.X11, null);

        var parsed = LinuxDesktopSession.ParseHyprlandActiveWindowJson("{\"class\":\"Alacritty\",\"initialClass\":\"Alacritty\",\"title\":\"never-logged\",\"pid\":0}");
        check("parses Hyprland active window class without reading title",
            parsed != null && parsed.WindowClass == "Alacritty" && parsed.Program == "Alacritty", null);

        check("plain US layout has no AltGr", !XkbLayoutInspector.HasAltGrFromSpec("us", "", ""), null);
        check("US intl variant has AltGr", XkbLayoutInspector.HasAltGrFromSpec("us", "intl", ""), null);
        check("German layout has AltGr", XkbLayoutInspector.HasAltGrFromSpec("de", "", ""), null);
        check("lv3:ralt_switch option has AltGr", XkbLayoutInspector.HasAltGrFromSpec("us", "", "lv3:ralt_switch"), null);
    }

    static void TestRuntimeDirValidation(Action<string, bool, string?> check)
    {
        string temp = Path.Combine(Path.GetTempPath(), $"pflow-rt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            check("world-readable XDG_RUNTIME_DIR is rejected",
                UnixPeerCredentials.ResolveVerifiedRuntimeDirectory(k => k == "XDG_RUNTIME_DIR" ? temp : null) == null, null);

            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            check("0700 XDG_RUNTIME_DIR is accepted",
                UnixPeerCredentials.ResolveVerifiedRuntimeDirectory(k => k == "XDG_RUNTIME_DIR" ? temp : null) == Path.GetFullPath(temp), null);

            check("missing XDG_RUNTIME_DIR returns null (never /tmp fallback)",
                UnixPeerCredentials.ResolveVerifiedRuntimeDirectory(_ => null) == null, null);
        } finally {
            Directory.Delete(temp, recursive: true);
        }
    }

    sealed class FakePortalTransport : IPortalShortcutsTransport
    {
        public string? BoundShortcutId { get; private set; }
        public string? BoundTrigger { get; private set; }
        public event Action<string, ulong>? Activated;
        public event Action<string, ulong>? Deactivated;

        public Task<string> CreateSessionAsync(CancellationToken cancel) => Task.FromResult("/org/freedesktop/portal/desktop/session/1/pflow");
        public Task BindShortcutAsync(string sessionHandle, string shortcutId, string description, string preferredTrigger, CancellationToken cancel)
        {
            BoundShortcutId = shortcutId;
            BoundTrigger = preferredTrigger;
            return Task.CompletedTask;
        }
        public void FireActivated(string id, ulong ts) => Activated?.Invoke(id, ts);
        public void FireDeactivated(string id, ulong ts) => Deactivated?.Invoke(id, ts);
        public void Dispose() { }
    }

    static async Task TestPortalShortcutListenerAsync(Action<string, bool, string?> check)
    {
        var transport = new FakePortalTransport();
        using var portal = new PortalShortcutListener(transport);
        var hint = await portal.LearnOneKeyAsync(false, default);
        check("Portal describes the key helper in plain words",
            hint.Message?.Contains("key helper") == true && !hint.Message.Contains("pflow-keyd"), null);
        using var trigger = new LinuxKeyTrigger(portal);
        var actions = new List<TriggerAction>();
        trigger.ActionTriggered += a => actions.Add(a);

        await portal.StartAsync(66, hasAltGr: false, CancellationToken.None);
        check("portal binds F8 trigger", transport.BoundShortcutId == PortalShortcutListener.ShortcutId && transport.BoundTrigger == "F8", transport.BoundTrigger);

        transport.FireActivated("other-app", 100);
        check("portal ignores unrelated shortcut id", actions.Count == 0, null);

        transport.FireActivated(PortalShortcutListener.ShortcutId, 1000);
        transport.FireDeactivated(PortalShortcutListener.ShortcutId, 1500);
        check("portal Activated/Deactivated drives Trigger Start and Stop",
            actions.SequenceEqual([TriggerAction.Start, TriggerAction.Stop]), string.Join(",", actions));
    }

    static void TestTargetGuardFailClosed(Action<string, bool, string?> check)
    {
        var confirmedText = TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Entry, "chromium");
        var keyDown = new KeyDownCapture(123, 10, "chromium", false, 0, InsertionRoute.GuardedClipboardPaste);

        check("Linux remote viewer list loaded from shared fixture", LinuxTargetGuard.ViewerListAvailable, null);
        using var fixture = typeof(LinuxTargetGuard).Assembly.GetManifestResourceStream("remote-viewers.json")!;
        using var doc = JsonDocument.Parse(fixture);
        var families = doc.RootElement.EnumerateObject().ToArray();
        check("shared fixture has all 45 products", families.Length >= 45, families.Length.ToString());
        var ids = new List<string>();
        foreach (var family in families) {
            var linux = family.Value.GetProperty("linux");
            var appIds = linux.GetProperty("appIds").EnumerateArray().Select(e => e.GetString()!).ToArray();
            var classes = linux.GetProperty("classes").EnumerateArray().Select(e => e.GetString()!).ToArray();
            var combined = appIds.Concat(classes).ToArray();
            bool valid = combined.All(id => !string.IsNullOrWhiteSpace(id) && id == id.Trim() && !id.Contains('*')) &&
                (combined.Length > 0 ? !linux.TryGetProperty("reason", out _) :
                 linux.TryGetProperty("reason", out var reason) && !string.IsNullOrWhiteSpace(reason.GetString()));
            check($"Linux fixture entry valid for {family.Name}", valid, null);
            ids.AddRange(combined);
        }
        foreach (var (family, id) in new[] {
            ("xephyr", "Xephyr"), ("xnest", "Xnest"), ("kwin", "kwin_wayland"), ("niri", "niri"),
            ("mutter", "mutter-devkit"), ("mutter", "org.gnome.Mutter.Devkit"),
            ("noMachine", "nxplayer"), ("noMachine", "Nxplayer"),
            ("horizon", "vmware-view"), ("splashtop", "splashtop-business")
        }) {
            var x11Win = new ActiveWindowInfo("editor", id, "", 123, 10);
            var wlWin = new ActiveWindowInfo("foot", id, id, 123, 10);
            var x11Dec = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(LinuxSessionKind.X11, keyDown, x11Win, null, confirmedText));
            var wlDec = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(LinuxSessionKind.HyprlandWlroots, keyDown, wlWin, null, confirmedText));
            check($"new viewer family {family} ({id}) blocked on X11 and Wayland",
                !x11Dec.ShouldSend && x11Dec.Status == NoTypePlaces.Remote && x11Dec.Card == DeliveryCard.CopyOnly &&
                !wlDec.ShouldSend && wlDec.Status == NoTypePlaces.Remote && wlDec.Card == DeliveryCard.CopyOnly &&
                !LinuxTargetGuard.SupportsTerminalPaste(LinuxSessionKind.HyprlandWlroots, wlWin), wlDec.Status);
        }
        foreach (var viewer in ids.Concat(new[] { "wlroots", "Hyprland", "weston", "org.gnome.Boxes",
            "virt-manager", "virt-viewer", "remote-viewer", "org.remmina.Remmina", "org.kde.krdc",
            "org.gnome.Connections", "qemu-system-riscv64", "xfreerdp", "wlfreerdp" }).Distinct()) {
            var win = new ActiveWindowInfo("foot", viewer.ToUpperInvariant(), "", 123, 10);
            var decision = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
                LinuxSessionKind.HyprlandWlroots, keyDown, win, null, confirmedText));
            check($"remote class wins over terminal {viewer}", !decision.ShouldSend &&
                decision.Status == NoTypePlaces.Remote && decision.Card == DeliveryCard.CopyOnly &&
                !LinuxTargetGuard.SupportsTerminalPaste(LinuxSessionKind.HyprlandWlroots, win), decision.Status);
            check($"viewer identity {viewer}", LinuxTargetGuard.TerminalReason(
                new ActiveWindowInfo(viewer, "", "", 123, 10), null, null) == NoTypePlaces.Remote &&
                LinuxTargetGuard.TerminalReason(new ActiveWindowInfo("editor", "", viewer, 123, 10), null, null)
                    == NoTypePlaces.Remote, null);
        }
        foreach (var app in new[] { "firefox", "chromium", "code", "gnome-text-editor", "libreoffice", "obsidian", "slack" }) {
            var win = new ActiveWindowInfo(app, app, app, 123, 10);
            var dec = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
                LinuxSessionKind.HyprlandWlroots, keyDown, win, null, confirmedText with { AppName = app }));
            check($"ordinary Linux app {app} stays editable",
                LinuxTargetGuard.TerminalReason(win, null, null) == null && dec.ShouldSend, dec.Status);
        }
        foreach (var term in new[] { "kitty", "alacritty", "foot" }) {
            var win = new ActiveWindowInfo(term, term, term, 123, 10);
            check($"ordinary Linux terminal {term} is not a remote viewer",
                LinuxTargetGuard.TerminalReason(win, null, null) == NoTypePlaces.Terminal &&
                LinuxTargetGuard.SupportsTerminalPaste(LinuxSessionKind.HyprlandWlroots, win), null);
        }
        static LinuxRemoteViewers? ReadJson(string json, string? hashOverride = null)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using var ms = new MemoryStream(bytes);
            return LinuxRemoteViewers.Read(ms, hashOverride ?? Convert.ToHexString(SHA256.HashData(bytes)));
        }
        check("missing viewer resource fails closed", LinuxRemoteViewers.Read(null, "abc") == null, null);
        check("mismatched viewer hash fails closed", ReadJson("{\"xephyr\":{\"linux\":{\"appIds\":[\"Xephyr\"],\"classes\":[\"Xephyr\"]}}}", "00") == null, null);
        check("malformed viewer json fails closed", ReadJson("{not-json") == null, null);
        check("viewer json missing linux section fails closed", ReadJson("{\"xephyr\":{\"mac\":{\"bundleIds\":[]}}}") == null, null);
        check("viewer json wildcard entry fails closed", ReadJson("{\"xephyr\":{\"linux\":{\"appIds\":[\"*\"],\"classes\":[]}}}") == null, null);
        check("empty viewer json fails closed", ReadJson("{\"utm\":{\"linux\":{\"appIds\":[],\"classes\":[]}}}") == null, null);
        var firefoxWin = new ActiveWindowInfo("firefox", "firefox", "firefox", 123, 10);
        var noViewersDecision = LinuxTargetGuard.EvaluatePasteTime(
            new PasteCheckInput(LinuxSessionKind.HyprlandWlroots, keyDown, firefoxWin, null, confirmedText), viewers: null);
        check("missing viewer list refuses ordinary app to Copy card",
            !noViewersDecision.ShouldSend && noViewersDecision.Refusal == DeliveryRefusal.TerminalOrRemote &&
            noViewersDecision.Card == DeliveryCard.CopyOnly && noViewersDecision.Status == NoTypePlaces.Remote &&
            !LinuxTargetGuard.SupportsTerminalPaste(LinuxSessionKind.HyprlandWlroots, new ActiveWindowInfo("foot", "foot", "foot", 123, 10), viewers: null),
            noViewersDecision.Status);
        var editor = new ActiveWindowInfo("editor", "", "", 123, 10);
        check("viewer reported only by the input method", LinuxTargetGuard.TerminalReason(editor,
            new ImeFocusState(true, "ibus", true, false, false, "org.gnome.Boxes", "", ""), null) == NoTypePlaces.Remote, null);
        check("viewer reported only by accessibility", LinuxTargetGuard.TerminalReason(editor,
            null, confirmedText with { AppName = "Remmina" }) == NoTypePlaces.Remote, null);
        check("viewer names are not substrings", LinuxTargetGuard.TerminalReason(
            new ActiveWindowInfo("swaync", "BoxesEditor", "weston-terminal", 123, 10), null, null) == null, null);

        foreach (string blockedProg in new[] { "alacritty", "wezterm-gui", "remote-viewer", "virt-viewer", "vncviewer" }) {
            var d = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
                LinuxSessionKind.HyprlandWlroots,
                keyDown,
                new ActiveWindowInfo(blockedProg, blockedProg, blockedProg, 123, 10),
                null,
                confirmedText));
            check($"NoTypePlaces blocks {blockedProg}", !d.ShouldSend && d.Refusal == DeliveryRefusal.TerminalOrRemote, d.Status);
        }

        var remoteTerminal = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.HyprlandWlroots, keyDown,
            new ActiveWindowInfo("remote-viewer", "XTerm", "XTerm", 123, 10), null, confirmedText));
        check("Remote refusal takes priority over terminal class on the Linux card",
            remoteTerminal is { ShouldSend: false, Card: DeliveryCard.CopyOnly, Status: not null } &&
            CopyCardWindow.CardLines(remoteTerminal.Status, DeliveryCard.CopyOnly).Reason ==
                "pFlow does not paste into remote desktop or virtual machine windows.", null);

        // 2. xterm-helper-textarea blocked even inside chromium/VS Code.
        var xtermDecision = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.HyprlandWlroots,
            keyDown,
            new ActiveWindowInfo("code", "Code", "code", 123, 10),
            null,
            TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "code", "foo xterm-helper-textarea bar")));
        check("xterm-helper-textarea blocked via NoTypePlaces", !xtermDecision.ShouldSend && xtermDecision.Refusal == DeliveryRefusal.TerminalOrRemote, xtermDecision.Status);

        // 3. Password fields blocked (AT-SPI2 role, HTML password, or IME password flag).
        var pwA11y = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.HyprlandWlroots,
            keyDown,
            new ActiveWindowInfo("chromium", "chromium", "chromium", 123, 10),
            null,
            new TargetAccessibilitySnapshot(true, false, AtSpiRoles.PasswordText, true, false, true, false, null, "chromium")));
        check("AT-SPI2 ROLE_PASSWORD_TEXT blocked", !pwA11y.ShouldSend && pwA11y.Refusal == DeliveryRefusal.Password, null);

        var pwIme = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland,
            new KeyDownCapture(123, null, "chromium", true, 1, InsertionRoute.Ime),
            null,
            new ImeFocusState(true, "ibus", true, true, false, "chromium", "", ""),
            confirmedText));
        check("IME Password blocked", !pwIme.ShouldSend && pwIme.Refusal == DeliveryRefusal.Password, null);

        // 4. AT-SPI2 ROLE_TERMINAL blocked.
        var termRole = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.HyprlandWlroots,
            keyDown,
            new ActiveWindowInfo("ghostty", "ghostty", "ghostty", 123, 10),
            null,
            new TargetAccessibilitySnapshot(true, false, AtSpiRoles.Terminal, true, false, false, true, null, "ghostty")));
        check("AT-SPI2 ROLE_TERMINAL blocked", !termRole.ShouldSend && termRole.Refusal == DeliveryRefusal.TerminalOrRemote, null);

        // 5. Missing/unavailable AT-SPI2 counts as fine (must-confirm gate deleted under PF13).
        var unknownRole = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.HyprlandWlroots,
            keyDown,
            new ActiveWindowInfo("unknown-app", "unknown-app", "unknown-app", 123, 10),
            null,
            TargetAccessibilitySnapshot.Unavailable("no-atspi")));
        check("missing AT-SPI2 target goes ahead under PF13 contract", unknownRole.ShouldSend, unknownRole.Status);

        // 6. GNOME Wayland non-IME refuses without clipboard paste.
        var gnomeNonIme = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland,
            new KeyDownCapture(LinuxTargetGuard.ResolveAppId(null, confirmedText), null, "libreoffice", false, 1, InsertionRoute.Ime),
            null,
            ImeFocusState.Disconnected,
            confirmedText));
        check("GNOME Wayland non-IME refuses clipboard paste", !gnomeNonIme.ShouldSend && gnomeNonIme.Refusal == DeliveryRefusal.KeysBlocked, null);

        // 7. Hyprland always routes to GuardedClipboardPaste (never IME).
        var hyprPaste = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.HyprlandWlroots,
            keyDown,
            new ActiveWindowInfo("chromium", "chromium", "chromium", 123, 10),
            null,
            confirmedText));
        check("Hyprland routes to GuardedClipboardPaste",
            hyprPaste.ShouldSend && LinuxTargetGuard.FixedRoute(LinuxSessionKind.HyprlandWlroots) == InsertionRoute.GuardedClipboardPaste, null);
    }

    static async Task TestMissingViewerListRefusesAllAndLogsOnceAsync(Action<string, bool, string?> check)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"pflow-noviewers-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(dir);
        try {
            var store = LinuxSettingsStore.Open(dir);
            var diag = new DiagnosticRecorder();
            var log = TroubleshootingLog.Start(dir, on: true, diag);
            var clip = new FakeClipboardBackend();
            using var paste = new GuardedPasteInserter(clip, autoTick: false);
            var cards = new List<CopyCardOffer>();
            var firefox = new ActiveWindowInfo("firefox", "firefox", "firefox", 4242, 77);
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.HyprlandWlroots,
                new FixedWindowProvider(firefox),
                new FixedA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Entry, "firefox")),
                pasteInserter: paste,
                stateStore: store,
                onCopyCard: cards.Add,
                log: log) { Viewers = null };

            string[] samples = ["Silver clouds drift.", "Quiet harbor lights."];
            foreach (string text in samples) {
                var (allowed, cap) = await coord.BeginTakeWithCaptureAsync(CancellationToken.None);
                var outcome = await coord.FinishTakeAsync(text, store.Preferences, CancellationToken.None, capture: cap);
                check($"missing viewer list sends ordinary take to Copy ({text.Split(' ')[0]})",
                    allowed && !outcome.Inserted && outcome.RouteUsed == InsertionRoute.CopyCardOnly &&
                    outcome.CopyCard is { Reason: NoTypePlaces.Remote, Card: DeliveryCard.CopyOnly }, outcome.CopyCard?.Reason);
            }

            string[] lines = log.Lines().ToArray();
            int unavailableCount = lines.Count(l => l.Contains(LinuxRemoteViewers.UnavailableLog, StringComparison.Ordinal));
            string joinedLog = string.Join('\n', lines);
            bool wordFree = !new[] { "Silver", "clouds", "drift", "Quiet", "harbor", "lights" }
                .Any(w => joinedLog.Contains(w, StringComparison.OrdinalIgnoreCase));
            check("missing viewer list sends zero pastes, never marks Inserted, logs one word-free line",
                clip.PasteCalls == 0 && cards.Count == 2 && store.History.Count == 2 &&
                store.History.All(h => h.InsertionStatus == NoTypePlaces.Remote) &&
                unavailableCount == 1 && wordFree,
                $"pastes={clip.PasteCalls} cards={cards.Count} unavailableLog={unavailableCount} wordFree={wordFree}");
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    sealed class FakeAtSpiTransport : IAtSpiTransport
    {
        public Dictionary<string, int> SenderPids { get; } = new(StringComparer.Ordinal);
        public Dictionary<(string Sender, string Path), AtSpiObjectInfo> Objects { get; } = new();
        public int StartCalls { get; private set; }
        public int InspectCalls { get; private set; }

        public event Action<string, string, bool>? FocusChanged;
        public event Action<string, string, bool>? WindowActivationChanged;
        public void Window(string sender, string path, bool active) => WindowActivationChanged?.Invoke(sender, path, active);
        public event Action<string>? SenderDisconnected;

        public Task<bool> StartAsync(CancellationToken cancel) { StartCalls++; return Task.FromResult(true); }

        public Task<int?> GetSenderPidAsync(string sender, CancellationToken cancel) =>
            Task.FromResult<int?>(SenderPids.TryGetValue(sender, out int pid) ? pid : null);

        public Task<AtSpiObjectInfo?> InspectObjectAsync(string sender, string path, CancellationToken cancel)
        {
            InspectCalls++;
            return Task.FromResult(Objects.TryGetValue((sender, path), out var info) ? info : null);
        }

        public void EmitFocus(string sender, string path, bool focused) => FocusChanged?.Invoke(sender, path, focused);
        public void EmitDisconnect(string sender) => SenderDisconnected?.Invoke(sender);
        public void Dispose() { }
    }

    static uint[] MakeAtSpiStates(params int[] states)
    {
        uint[] words = [0u, 0u];
        foreach (int s in states) {
            words[s >> 5] |= 1u << (s & 31);
        }
        return words;
    }

    static async Task TestAtSpiFocusCacheAndPidMatchAsync(Action<string, bool, string?> check)
    {
        var transport = new FakeAtSpiTransport();
        transport.SenderPids[":1.42"] = 4242;
        const string deepPath = "/org/a11y/atspi/accessible/deep-contenteditable-999";
        transport.Objects[(":1.42", deepPath)] = new AtSpiObjectInfo(
            AtSpiRoles.Section,
            MakeAtSpiStates(AtSpiRoles.StateFocused, AtSpiRoles.StateEditable),
            new Dictionary<string, string> { ["tag"] = "div" },
            "chromium");

        using var probe = new AtSpiTargetProbe(transport);
        bool started = await probe.StartAsync();
        check("AtSpiTargetProbe starts event transport without tree walk", started && transport.StartCalls == 1, null);

        // 1. No focus event yet -> fails closed.
        var empty = probe.ProbeFocused(expectedPid: 4242);
        check("AtSpiTargetProbe fails closed before any focus event", !empty.Available && !empty.Confirmed, empty.Reason);

        // 2. Focus event arrives for deep Chromium contenteditable -> confirmed directly by PID match.
        transport.EmitFocus(":1.42", deepPath, true);
        var confirmed = probe.ProbeFocused(expectedPid: 4242);
        check("AtSpiTargetProbe confirms deep Chromium contenteditable (Section + Editable) by PID",
            confirmed.Available && confirmed.Confirmed && confirmed.Role == AtSpiRoles.Section && confirmed.AppName == "chromium",
            confirmed.Reason);

        var original = transport.Objects[(":1.42", deepPath)];
        foreach (string state in new[] { "unfocused", "unknown", "different field", "focused" }) {
            var dir = Directory.CreateTempSubdirectory();
            try {
                var store = new StateStore(dir.FullName);
                var clip = new ConsistencyTests.MockClipboardBackend();
                clip.Seed("Original");
                using var paste = new GuardedPasteInserter(clip, autoTick: false);
                CopyCardOffer? card = null;
                var window = new FixedWindowProvider(new ActiveWindowInfo("chromium", "", "", 4242, 16));
                var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, window, probe,
                    new FakeImeBridge { FocusState = new(true, "fcitx5", true, false, false, "chromium", "", "") },
                    paste, store, x => card = x);
                await coord.BeginTakeAsync(default);
                clip.OnAfterSetSecret = () => {
                    if (state == "different field") {
                        transport.SenderPids[":1.43"] = 4242;
                        transport.Objects[(":1.43", deepPath)] = original with { States = MakeAtSpiStates(AtSpiRoles.StateEditable) };
                        transport.EmitFocus(":1.43", deepPath, true);
                    } else if (state == "unfocused" || state == "unknown") {
                        transport.Objects[(":1.42", deepPath)] = original with {
                            States = state == "unknown" ? [] : MakeAtSpiStates(AtSpiRoles.StateEditable)
                        };
                    }
                };
                const string words = "The green garden.";
                var outcome = await coord.FinishTakeAsync(words, new Preferences(), default);
                if (state == "unfocused") {
                    check("Readable starting field lost focus without an event before dispatch", !outcome.Inserted &&
                        outcome.Refusal == DeliveryRefusal.FocusChanged && clip.PasteCalls == 0 &&
                        clip.CurrentText() == "Original" && card?.Text == words &&
                        CopyCardWindow.CardLines(card.Reason, card.Card, false).Reason == "Focus changed." &&
                        store.History.Count == 1 && store.History[0].Text == words &&
                        LinuxHistoryFormatting.Status(store.History[0].InsertionStatus) == "Kept", null);
                } else {
                    check($"Dispatch still sends once with {state} accessibility state",
                        outcome.Inserted && clip.PasteCalls == 1 && card == null, null);
                }
            } finally {
                transport.Objects[(":1.42", deepPath)] = original;
                transport.EmitDisconnect(":1.43");
                dir.Delete(true);
            }
        }

        transport.Window(":1.42", "/old", true);
        transport.Window(":1.42", "/current", true);
        var start = probe.ProbeFocused(4242);
        var captured = new KeyDownCapture(4242, 16, "chromium", false, 0, InsertionRoute.GuardedClipboardPaste,
            probe.WindowActivationGeneration, StartingWindow: start.Activation);
        bool PasteAllowed() => LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.HyprlandWlroots, captured, new ActiveWindowInfo("chromium", "", "", 4242, 16),
            null, probe.ProbeFocused(4242), WindowActivationGen: probe.WindowActivationGeneration)).ShouldSend;
        transport.Window(":1.42", "/old", false);
        transport.Window(":1.99", "/current", false);
        check("A late blur from another window or sender leaves the starting window alone",
            start.Activation?.Path == "/current" && PasteAllowed(), null);
        transport.Window(":1.42", "/current", false);
        check("Losing the starting window still blocks paste", !PasteAllowed(), null);

        // 3. Active window switches to another PID (e.g. terminal with no AT-SPI events) -> fails closed, never reuses Chromium focus.
        var wrongPid = probe.ProbeFocused(expectedPid: 9999);
        check("AtSpiTargetProbe refuses when active window PID has no focus event",
            !wrongPid.Available && !wrongPid.Confirmed, wrongPid.Reason);

        // 4. Stale live state (object no longer focused) -> fails closed.
        transport.Objects[(":1.42", deepPath)] = new AtSpiObjectInfo(
            AtSpiRoles.Section,
            MakeAtSpiStates(AtSpiRoles.StateEditable),
            new Dictionary<string, string>(),
            "chromium");
        var stale = probe.ProbeFocused(expectedPid: 4242);
        check("AtSpiTargetProbe refuses stale cached object whose live StateFocused is false",
            !stale.Available && !stale.Confirmed && stale.Reason == "atspi-focus-stale", stale.Reason);

        // 5. Non-editable section fails closed.
        transport.Objects[(":1.42", deepPath)] = new AtSpiObjectInfo(
            AtSpiRoles.Section,
            MakeAtSpiStates(AtSpiRoles.StateFocused),
            new Dictionary<string, string>(),
            "chromium");
        var nonEditable = probe.ProbeFocused(expectedPid: 4242);
        check("AtSpiTargetProbe refuses non-editable Section", nonEditable.Available && !nonEditable.Confirmed, null);

        // 6. Focus-lost event clears cached focus.
        transport.Objects[(":1.42", deepPath)] = new AtSpiObjectInfo(
            AtSpiRoles.Section,
            MakeAtSpiStates(AtSpiRoles.StateFocused, AtSpiRoles.StateEditable),
            new Dictionary<string, string>(),
            "chromium");
        transport.EmitFocus(":1.42", deepPath, false);
        check("An accessible blur invalidates the original field", confirmed.Field?.Lost == true, null);
        var afterBlur = probe.ProbeFocused(expectedPid: 4242);
        check("AtSpiTargetProbe clears cached focus on focused=0 event", !afterBlur.Available && !afterBlur.Confirmed, afterBlur.Reason);

        // 7. Re-focus then sender disconnect evicts cache.
        transport.EmitFocus(":1.42", deepPath, true);
        transport.EmitDisconnect(":1.42");
        var afterDisconnect = probe.ProbeFocused(expectedPid: 4242);
        check("AtSpiTargetProbe evicts cache when sender disconnects", !afterDisconnect.Available && !afterDisconnect.Confirmed, afterDisconnect.Reason);

        // 8. Hyprland window missing counts as unknown (fine under PF13).
        var noWinDecision = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.HyprlandWlroots,
            new KeyDownCapture(0, null, null, false, 0, InsertionRoute.GuardedClipboardPaste),
            null,
            null,
            TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Entry, "chromium")));
        check("Hyprland missing active window counts as unknown (fine under PF13)",
            noWinDecision.ShouldSend, noWinDecision.Status);
    }

    sealed class FakeA11yBusHandler(string a11yAddress) : IPathMethodHandler
    {
        readonly object sync = new();
        readonly List<(string Interface, string Property, bool Value)> statusWrites = [];

        public string Path => "/org/a11y/bus";
        public bool HandlesChildPaths => false;

        public IReadOnlyList<(string Interface, string Property, bool Value)> StatusWrites
        {
            get { lock (sync) return statusWrites.ToList(); }
        }

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var req = context.Request;
            if (req.InterfaceAsString == "org.freedesktop.DBus.Properties" && req.MemberAsString == "Set") {
                var reader = req.GetBodyReader();
                string iface = reader.ReadString();
                string prop = reader.ReadString();
                bool value = reader.ReadVariantValue().GetBool();
                lock (sync) statusWrites.Add((iface, prop, value));
                using var reply = context.CreateReplyWriter(null);
                context.Reply(reply.CreateMessage());
                return ValueTask.CompletedTask;
            }
            if (req.InterfaceAsString == "org.a11y.Bus" && req.MemberAsString == "GetAddress") {
                using var reply = context.CreateReplyWriter("s");
                reply.WriteString(a11yAddress);
                context.Reply(reply.CreateMessage());
                return ValueTask.CompletedTask;
            }
            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }
    }

    static async Task TestAtSpiStartNeverSetsScreenReaderEnabledAsync(Action<string, bool, string?> check)
    {
        using var daemon = Process.Start(new ProcessStartInfo("dbus-daemon", "--session --print-address=1 --nofork") {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        });
        check("private dbus-daemon starts for AT-SPI status check", daemon != null, null);
        if (daemon == null) return;

        try {
            using var cts = new CancellationTokenSource(5000);
            string? addr = await daemon.StandardOutput.ReadLineAsync(cts.Token);
            check("private dbus-daemon prints socket address", !string.IsNullOrWhiteSpace(addr), addr);
            if (string.IsNullOrWhiteSpace(addr)) return;

            using var serverConn = new DBusConnection(addr);
            await serverConn.ConnectAsync().AsTask().WaitAsync(cts.Token);
            var handler = new FakeA11yBusHandler(addr);
            serverConn.AddMethodHandler(handler);

            var reqWriter = serverConn.GetMessageWriter();
            reqWriter.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", "su");
            reqWriter.WriteString("org.a11y.Bus");
            reqWriter.WriteUInt32(0);
            uint nameReply = await serverConn.CallMethodAsync(
                reqWriter.CreateMessage(),
                static (Message msg, object? _) => msg.GetBodyReader().ReadUInt32()).WaitAsync(cts.Token);
            check("mock org.a11y.Bus owns well-known name on private bus", nameReply == 1, $"reply={nameReply}");

            int gsettingsCalls = 0;
            using var transport = new DBusAtSpiTransport(null, addr, () => gsettingsCalls++);
            using var probe = new AtSpiTargetProbe(transport);
            bool started = await probe.StartAsync(cts.Token);
            var writes = handler.StatusWrites;

            check("DBusAtSpiTransport.StartAsync connects cleanly on private bus", started, probe.DiagnosticNote);
            check("DBusAtSpiTransport.StartAsync sets org.a11y.Status.IsEnabled=true",
                writes.Any(w => w is { Interface: "org.a11y.Status", Property: "IsEnabled", Value: true }),
                string.Join(", ", writes));
            check("DBusAtSpiTransport.StartAsync never sets org.a11y.Status.ScreenReaderEnabled",
                writes.All(w => !string.Equals(w.Property, "ScreenReaderEnabled", StringComparison.Ordinal)),
                string.Join(", ", writes));
            check("DBusAtSpiTransport.StartAsync keeps gsettings toolkit-accessibility fallback",
                gsettingsCalls == 1, $"calls={gsettingsCalls}");
        } finally {
            try { if (!daemon.HasExited) daemon.Kill(true); } catch { }
            try { daemon.WaitForExit(1000); } catch { }
        }
    }

    sealed class FakeClipboardBackend : IClipboardPasteBackend
    {
        public uint Seq { get; private set; } = 1;
        public List<ClipboardMimeItem> Current { get; private set; } = [];
        public int PasteCalls { get; private set; }
        public List<ClipboardMimeItem>? SeenDuringPaste { get; private set; }
        public Action? OnAfterPaste { get; set; }
        public bool FailSnapshot { get; set; }

        public void ExternalUserCopy(string text)
        {
            Current = [new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes(text))];
            Seq++;
        }

        public void Seed(params ClipboardMimeItem[] items)
        {
            Current = items.ToList();
            Seq++;
        }

        public int SequenceReads { get; private set; }
        public SynchronizationContext? RestoreContext { get; private set; }
        public Thread? QueryThread { get; private set; }
        public uint CurrentSequence() { QueryThread = Thread.CurrentThread; SequenceReads++; return Seq; }

        public Task<(ClipboardSnapshot Snapshot, uint Sequence)?> SnapshotAsync(CancellationToken cancel)
        {
            if (FailSnapshot) return Task.FromResult<(ClipboardSnapshot, uint)?>(null);
            var copy = new ClipboardSnapshot(Current.Select(x => new ClipboardMimeItem(x.MimeType, x.Data.ToArray())).ToList());
            return Task.FromResult<(ClipboardSnapshot, uint)?>((copy, Seq));
        }

        public Task<uint?> SetSecretTextAsync(string text, uint expectedSequence, CancellationToken cancel)
        {
            if (expectedSequence != 0 && Seq != expectedSequence) return Task.FromResult<uint?>(null);
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            Current = [
                new ClipboardMimeItem("text/plain;charset=utf-8", utf8),
                new ClipboardMimeItem("text/plain", utf8),
                new ClipboardMimeItem("UTF8_STRING", utf8),
                new ClipboardMimeItem(GuardedPasteInserter.PasswordManagerHintMime, Encoding.ASCII.GetBytes(GuardedPasteInserter.PasswordManagerHintValue)),
            ];
            Seq++;
            return Task.FromResult<uint?>(Seq);
        }

        public Task<(bool? Restored, uint CurrentSequence)> RestoreAsync(ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken cancel)
        {
            RestoreContext = SynchronizationContext.Current;
            if (Seq != expectedSequence) return Task.FromResult<(bool?, uint)>((null, Seq));
            Current = snapshot.Items.Select(x => new ClipboardMimeItem(x.MimeType, x.Data.ToArray())).ToList();
            Seq++;
            return Task.FromResult<(bool?, uint)>((true, Seq));
        }

        public Task<PasteDispatch> SendPasteAsync(CancellationToken cancel, bool terminal = false)
        {
            PasteCalls++;
            SeenDuringPaste = Current.Select(x => new ClipboardMimeItem(x.MimeType, x.Data.ToArray())).ToList();
            OnAfterPaste?.Invoke();
            return Task.FromResult(PasteDispatch.Sent);
        }

        public void Dispose() { }
    }

    static async Task TestGuardedPasteAndClipboardHoldAsync(Action<string, bool, string?> check)
    {
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x42];

        var unused = new FakeClipboardBackend();
        new GuardedPasteInserter(unused, autoTick: false).Dispose();
        check("quit without a paste never queries the clipboard", unused.SequenceReads == 0, null);

        var due = new FakeClipboardBackend();
        due.ExternalUserCopy("Original");
        long now = 100;
        var quitting = new GuardedPasteInserter(due, clock: () => now, autoTick: false);
        await quitting.PasteAsync("Example", "Example", false, CancellationToken.None);
        now += GuardedPasteInserter.SingleLineRestoreMs;
        int reads = due.SequenceReads;
        var ui = new Thread(() => {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            quitting.Dispose();
        }) { IsBackground = true };
        ui.Start();
        bool finished = ui.Join(TimeSpan.FromSeconds(3));
        check("quit queries the clipboard off GTK", finished && due.SequenceReads > reads && due.QueryThread != ui, null);
        check("quit flushes a due return outside the GTK context", finished && due.RestoreContext == null &&
            Encoding.UTF8.GetString(due.Current.Single().Data) == "Original", null);

        // 1. Multi-MIME restore + x-kde-passwordManagerHint=secret during paste (Step A: after 2.0 s).
        long now1 = 1000;
        var backend = new FakeClipboardBackend();
        backend.Seed(
            new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("Original text")),
            new ClipboardMimeItem("image/png", fakePng));

        using var inserter = new GuardedPasteInserter(backend, clock: () => now1, autoTick: false);
        var res = await inserter.PasteAsync("Fictional dictated words.", "Fictional dictated words.", keepCopyOnClipboard: false, CancellationToken.None);
        check("guarded paste succeeds on allowed target", res.Inserted && backend.PasteCalls == 1, res.Status);

        var hintItem = backend.SeenDuringPaste?.FirstOrDefault(i => i.MimeType == GuardedPasteInserter.PasswordManagerHintMime);
        check("pasted text carries x-kde-passwordManagerHint=secret",
            hintItem != null && Encoding.ASCII.GetString(hintItem.Data) == "secret", null);

        now1 += GuardedPasteInserter.SingleLineRestoreMs;
        inserter.TickPendingReturns();

        var restoredPng = backend.Current.FirstOrDefault(i => i.MimeType == "image/png");
        var restoredText = backend.Current.FirstOrDefault(i => i.MimeType == "text/plain;charset=utf-8");
        check("prior text and binary PNG MIME types restored intact",
            restoredPng != null && restoredPng.Data.SequenceEqual(fakePng) &&
            restoredText != null && Encoding.UTF8.GetString(restoredText.Data) == "Original text", null);

        // 2. Newer user copy during paste is NEVER overwritten.
        long now2 = 1000;
        var backend2 = new FakeClipboardBackend();
        backend2.Seed(new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("Older copy")));
        backend2.OnAfterPaste = () => backend2.ExternalUserCopy("Newer user copy");
        using var inserter2 = new GuardedPasteInserter(backend2, clock: () => now2, autoTick: false);
        var res2 = await inserter2.PasteAsync("Fictional take.", "Fictional take.", keepCopyOnClipboard: false, CancellationToken.None);
        now2 += GuardedPasteInserter.SingleLineRestoreMs;
        inserter2.TickPendingReturns();
        check("newer user copy is never overwritten by restore",
            res2.Inserted && Encoding.UTF8.GetString(backend2.Current[0].Data) == "Newer user copy", null);

        // 3. Pre-key refusal inside verifyBeforeKey restores clipboard and never sends Ctrl+V.
        var backend3 = new FakeClipboardBackend();
        backend3.Seed(new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("Untouched")));
        using var inserter3 = new GuardedPasteInserter(backend3, autoTick: false);
        var refused = await inserter3.PasteAsync(
            "Secret words", "Secret words", keepCopyOnClipboard: false, CancellationToken.None,
            verifyBeforeKey: () => Delivery.Decide(new DeliveryFacts(1, null, 1, null, Password: true)));
        check("pre-key password refusal restores clipboard and never sends Ctrl+V",
            !refused.Inserted && backend3.PasteCalls == 0 && Encoding.UTF8.GetString(backend3.Current[0].Data) == "Untouched", null);
        foreach (bool newerCopy in new[] { false, true }) {
            var late = new FakeClipboardBackend();
            using var guard = new GuardedPasteInserter(late, autoTick: false);
            var blocked = await guard.PasteAsync("Example", "Example", true, CancellationToken.None,
                verifyBeforeKey: () => {
                    if (newerCopy) late.ExternalUserCopy("New copy");
                    return Delivery.Decide(new DeliveryFacts(1, null, 1, null, Password: true));
                });
            check($"Late password refusal keeps the latest copy with copying on (newer={newerCopy})",
                !blocked.Inserted && blocked.Refusal == DeliveryRefusal.Password && late.PasteCalls == 0 &&
                late.Current.Count > 0 && Encoding.UTF8.GetString(late.Current[0].Data) == (newerCopy ? "New copy" : "Example"), null);
        }


        // 4. Step A waits 2.0 s before restoring (never restores at 150 ms or 1999 ms unless text is seen).
        long fakeNow = 1000;
        var backend4 = new FakeClipboardBackend();
        backend4.Seed(new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("Deferred original")));
        using var inserter4 = new GuardedPasteInserter(backend4, clock: () => fakeNow, autoTick: false);
        await inserter4.PasteAsync("Dictated text", "Dictated text", keepCopyOnClipboard: false, CancellationToken.None);
        check("Step A restore waits in pending returns", inserter4.PendingReturnCount == 1, null);
        fakeNow += 150;
        inserter4.TickPendingReturns();
        check("Step A restore does not fire at 150 ms", inserter4.PendingReturnCount == 1, null);
        fakeNow += 1849;
        inserter4.TickPendingReturns();
        check("Step A restore does not fire at 1999 ms", inserter4.PendingReturnCount == 1, null);
        fakeNow += 1;
        inserter4.TickPendingReturns();
        check("Step A restore puts back prior clipboard at 2000 ms",
            inserter4.PendingReturnCount == 0 && Encoding.UTF8.GetString(backend4.Current[0].Data) == "Deferred original", null);
    }

    static async Task TestSnapshotPartialFailureRefusesPasteAsync(Action<string, bool, string?> check)
    {
        // 1. P2-R3 (X11): if any offered non-meta target fails to read, CollectSnapshotTargets returns null.
        var atomNames = new Dictionary<nuint, string> {
            [1] = "TARGETS",
            [2] = "text/plain;charset=utf-8",
            [3] = "image/bmp",
            [4] = "image/png",
        };
        var okSnap = X11ClipboardBackend.CollectSnapshotTargets(
            [1, 2, 4],
            a => atomNames.GetValueOrDefault(a),
            a => a == 2 ? Encoding.UTF8.GetBytes("hi") : [1, 2, 3]);
        check("X11 CollectSnapshotTargets keeps all readable targets",
            okSnap != null && okSnap.Items.Count == 2, okSnap?.Items.Count.ToString());

        var failedTargetSnap = X11ClipboardBackend.CollectSnapshotTargets(
            [1, 2, 3],
            a => atomNames.GetValueOrDefault(a),
            a => a == 2 ? Encoding.UTF8.GetBytes("hi") : null);
        check("X11 CollectSnapshotTargets returns null when any offered target fails",
            failedTargetSnap == null, failedTargetSnap?.Items.Count.ToString());

        var oversizeItemSnap = X11ClipboardBackend.CollectSnapshotTargets(
            [2, 4],
            a => atomNames.GetValueOrDefault(a),
            a => a == 2 ? Encoding.UTF8.GetBytes("hi") : new byte[X11ClipboardBackend.MaxItemBytes + 1]);
        check("X11 CollectSnapshotTargets returns null when an item exceeds 16 MB",
            oversizeItemSnap == null, oversizeItemSnap?.Items.Count.ToString());

        var manyAtoms = Enumerable.Range(10, X11ClipboardBackend.MaxMimeItems + 1).Select(i => (nuint)i).ToArray();
        var tooManySnap = X11ClipboardBackend.CollectSnapshotTargets(
            manyAtoms,
            a => $"application/x-test-{a}",
            _ => [1]);
        check("X11 CollectSnapshotTargets returns null when >32 targets are offered",
            tooManySnap == null, tooManySnap?.Items.Count.ToString());

        // 2. P2-R3 (Wayland): pflow-wl-helper returning ERR snapshot_failed causes SnapshotAsync -> null
        //    and GuardedPasteInserter skips paste without ever sending SET_SECRET or PASTE.
        string dir = Path.Combine(Path.GetTempPath(), $"pflow-wl-fail-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(dir);
        string helperPath = Path.Combine(dir, "fake-wl-helper.sh");
        string logPath = Path.Combine(dir, "cmds.log");
        try {
            File.WriteAllText(helperPath,
                "#!/bin/sh\n" +
                "echo READY\n" +
                "while IFS= read -r line; do\n" +
                $"  printf '%s\\n' \"$line\" >> \"{logPath}\"\n" +
                "  case \"$line\" in\n" +
                "    SEQ) echo 'SEQ 5' ;;\n" +
                "    PASTE|PASTE_TERMINAL) echo \"${answer:-OK}\"; if [ \"$line\" = PASTE ]; then answer=KEYBOARD_LOST; else answer=NO_KEYBOARD; fi ;;\n" +
                "    SNAPSHOT) echo 'ERR snapshot_failed' ;;\n" +
                "    QUIT) exit 0 ;;\n" +
                "    *) echo 'ERR unexpected' ;;\n" +
                "  esac\n" +
                "done\n");
            File.SetUnixFileMode(helperPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            using var wlBackend = await WaylandClipboardBackend.StartAsync(helperPath, CancellationToken.None);
            using var inserter = new GuardedPasteInserter(wlBackend, autoTick: false);
            var res = await inserter.PasteAsync("Fictional text", "Fictional text", keepCopyOnClipboard: false, CancellationToken.None);
            string cmds = File.Exists(logPath) ? File.ReadAllText(logPath) : "";
            check("WaylandClipboardBackend ERR snapshot_failed aborts paste before SET_SECRET or PASTE",
                !res.Inserted && !cmds.Contains("SET_SECRET", StringComparison.Ordinal) && !cmds.Contains("PASTE", StringComparison.Ordinal),
                cmds.Replace('\n', ';'));
            bool regular = await wlBackend.SendPasteAsync(CancellationToken.None) == PasteDispatch.Sent;
            bool terminal = await wlBackend.SendPasteAsync(CancellationToken.None, terminal: true) == PasteDispatch.KeyboardLost;
            check("Wayland no keyboard is distinct from an uncertain chord", await wlBackend.SendPasteAsync(default) == PasteDispatch.NoKeyboard, null);
            check("one distinct paste request per shortcut", regular && terminal &&
                File.ReadAllLines(logPath).Where(x => x.StartsWith("PASTE")).SequenceEqual(["PASTE", "PASTE_TERMINAL", "PASTE"]), null);
        } finally {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    static async Task TestImeBridgePeerCredAndNonceAsync(Action<string, bool, string?> check)
    {
        string dir = Path.Combine("/tmp", $"pf-ime-{Guid.NewGuid():N}"[..16]);
        LinuxPaths.EnsurePrivateDirectory(dir);
        string sock = Path.Combine(dir, "pflow-ime.sock");
        string myExe = UnixPeerCredentials.ReadProcessExe(Environment.ProcessId) ?? "";

        try {
            // 1. Wrong exe rejected by SO_PEERCRED.
            using (var strictBridge = new ImeBridge(sock, ["/usr/bin/definitely-not-this-process"])) {
                strictBridge.Start();
                var mode = File.GetUnixFileMode(sock);
                check("pflow-ime.sock created with mode 0600",
                    mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite), mode.ToString());

                using var unauthorized = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await unauthorized.ConnectAsync(new UnixDomainSocketEndPoint(sock));
                byte[] buf = new byte[16];
                using var cts = new CancellationTokenSource(1000);
                int r = 0;
                try { r = await unauthorized.ReceiveAsync(buf, SocketFlags.None, cts.Token); } catch { r = 0; }
                check("SO_PEERCRED rejects unauthorized peer exe", r == 0 && !strictBridge.FocusState.Connected, null);
            }

            // 2. Authorized peer receives valid 32-hex nonce and release-only commit (no preedit).
            using (var bridge = new ImeBridge(sock, [myExe])) {
                bridge.Start();
                using var peer = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await peer.ConnectAsync(new UnixDomainSocketEndPoint(sock));

                string? seenNonce = null;
                string? seenCommit = null;
                var peerTask = Task.Run(async () => {
                    using var stream = new NetworkStream(peer, ownsSocket: false);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };

                    await writer.WriteLineAsync("{\"type\":\"hello\",\"engine\":\"ibus\",\"version\":1}");
                    await writer.WriteLineAsync("{\"type\":\"focus\",\"focused\":true,\"password\":false,\"terminal\":false,\"program\":\"chromium\",\"left\":\"a\",\"right\":\"\"}");

                    for (int i = 0; i < 4; i++) {
                        string? line = await reader.ReadLineAsync();
                        if (line == null) break;
                        using var doc = JsonDocument.Parse(line);
                        string type = doc.RootElement.GetProperty("type").GetString() ?? "";
                        string nonce = doc.RootElement.GetProperty("nonce").GetString() ?? "";
                        if (type == "begin_take") seenNonce = nonce;
                        else if (type == "commit") seenCommit = doc.RootElement.GetProperty("text").GetString();
                        await writer.WriteLineAsync($"{{\"type\":\"ack\",\"nonce\":\"{nonce}\",\"ok\":true}}");
                    }
                });

                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < deadline && !bridge.FocusState.Focused) await Task.Delay(20);
                check("authorized IME peer focus tracked", bridge.FocusState.Connected && bridge.FocusState.Focused, null);

                var b = await bridge.BeginTakeAsync(LinuxActivationKeys.KeyRightCtrl, CancellationToken.None);
                var c = await bridge.CommitAsync("hello world.", b.Nonce!, CancellationToken.None);
                var next = await bridge.BeginTakeAsync(LinuxActivationKeys.KeyRightCtrl, CancellationToken.None);
                var stale = await bridge.CommitAtFocusAsync("stale", next.Nonce!, bridge.FocusGeneration - 1, CancellationToken.None);
                check("stale focus at commit cancels without sending", !stale.Ok && stale.Reason == "focus_changed", null);
                await peerTask.WaitAsync(TimeSpan.FromSeconds(2));

                check("IME bridge sends 32-hex nonce and commit on release",
                    b.Ok && c.Ok && seenNonce is { Length: 32 } && seenCommit == "hello world.",
                    $"nonce={seenNonce?.Length} commit={seenCommit}");
            }
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    sealed class FakeKeySource : IActivationKeySource
    {
        public uint ActiveCode { get; private set; } = LinuxActivationKeys.KeyRightCtrl;
        public event Action<long>? KeyDown;
        public event Action<long>? KeyUp;
        public event Action<long>? ChordAborted;

        public Task StartAsync(uint initialEvdevCode, bool hasAltGr, CancellationToken cancel) { ActiveCode = initialEvdevCode; return Task.CompletedTask; }
        public Task<bool> SetKeyAsync(uint evdevCode, bool hasAltGr, CancellationToken cancel)
        {
            if (LinuxActivationKeys.Refusal(evdevCode, hasAltGr) != null) return Task.FromResult(false);
            ActiveCode = evdevCode;
            return Task.FromResult(true);
        }
        public Task<LearnKeyResult> LearnOneKeyAsync(bool hasAltGr, CancellationToken cancel) =>
            Task.FromResult(new LearnKeyResult(LearnKeyStatus.Learned, LinuxActivationKeys.FromEvdev(66, hasAltGr)));
        public Task CancelLearnAsync(CancellationToken cancel) => Task.CompletedTask;
        public void Press(long ms) => KeyDown?.Invoke(ms);
        public void Release(long ms) => KeyUp?.Invoke(ms);
        public void Chord(long ms) => ChordAborted?.Invoke(ms);
        public void Dispose() { }
    }

    sealed class FakeAudioSource : IAudioCaptureSource
    {
        public async Task<float[]> CaptureAsync(string? sourceDevice, Action<float>? onRms, Action<float[]>? onChunk, CancellationToken cancel)
        {
            try { await Task.Delay(Timeout.Infinite, cancel); } catch (OperationCanceledException) { }
            var samples = new float[8000];
            Array.Fill(samples, 0.2f);
            return samples;
        }
    }

    sealed class FixedWindowProvider(ActiveWindowInfo? info) : IActiveWindowProvider
    {
        public ActiveWindowInfo? GetActiveWindow() => info;
    }

    sealed class FixedA11yProbe(TargetAccessibilitySnapshot snap) : IAtSpiTargetProbe
    {
        public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = CallDeadline.Default) => snap;
    }

    sealed class FakeImeBridge : IImeBridge
    {
        string? activeNonce;
        public ImeFocusState FocusState { get; set; } = new(true, "ibus", true, false, false, "chromium", "", "");
        public bool HasActiveTake { get; set; }
        public long FocusGeneration { get; set; } = 1;
        public List<string> Committed { get; } = [];
        public Task<ImeAck> BeginTakeAsync(uint triggerEvdevKey, CancellationToken cancel) { HasActiveTake = true; activeNonce = "n1"; return Task.FromResult(new ImeAck(true, null, Nonce: activeNonce)); }
        public Task<ImeAck> UpdatePreeditAsync(uint seq, string text, string takeNonce, CancellationToken cancel) => Task.FromResult(new ImeAck(false, "unsupported"));
        public Task<ImeAck> ClearPreeditAsync(string takeNonce, CancellationToken cancel) => Task.FromResult(new ImeAck(false, "unsupported"));
        public Task<ImeAck> CommitAsync(string text, string takeNonce, CancellationToken cancel) { if (takeNonce != activeNonce) return Task.FromResult(new ImeAck(false, "no_take")); HasActiveTake = false; activeNonce = null; Committed.Add(text); return Task.FromResult(new ImeAck(true, null)); }
        public Task CancelTakeAsync(string takeNonce, CancellationToken cancel) { if (takeNonce == activeNonce) { HasActiveTake = false; activeNonce = null; } return Task.CompletedTask; }
        public void Dispose() { }
    }

    sealed class ScriptedImeBridge(Func<string, ImeAck> onCommit) : IImeBridge
    {
        string? activeNonce;
        public ImeFocusState FocusState { get; set; } = new(true, "ibus", true, false, false, "chromium", "", "");
        public bool HasActiveTake { get; set; }
        public long FocusGeneration { get; set; } = 1;
        public int BeginCount { get; private set; }
        public List<string> Committed { get; } = [];
        public Task<ImeAck> BeginTakeAsync(uint triggerEvdevKey, CancellationToken cancel) { BeginCount++; HasActiveTake = true; activeNonce = $"s{BeginCount}"; return Task.FromResult(new ImeAck(true, null, Nonce: activeNonce)); }
        public Task<ImeAck> UpdatePreeditAsync(uint seq, string text, string takeNonce, CancellationToken cancel) => Task.FromResult(new ImeAck(false, "unsupported"));
        public Task<ImeAck> ClearPreeditAsync(string takeNonce, CancellationToken cancel) => Task.FromResult(new ImeAck(false, "unsupported"));
        public Task<ImeAck> CommitAsync(string text, string takeNonce, CancellationToken cancel)
        {
            if (takeNonce != activeNonce) return Task.FromResult(new ImeAck(false, "no_take"));
            HasActiveTake = false;
            activeNonce = null;
            Committed.Add(text);
            return Task.FromResult(onCommit(text));
        }
        public Task CancelTakeAsync(string takeNonce, CancellationToken cancel) { if (takeNonce == activeNonce) { HasActiveTake = false; activeNonce = null; } return Task.CompletedTask; }
        public void Dispose() { }
    }

    static async Task TestImeCommitTimeoutNeverPastesAsync(Action<string, bool, string?> check)
    {
        string cfgDir = Path.Combine(Path.GetTempPath(), $"pflow-r2-test-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(cfgDir);
        try {
            var store = LinuxSettingsStore.Open(cfgDir);
            var win = new FixedWindowProvider(null);
            var a11y = new FixedA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Section, "chromium"));

            // 1. GNOME IBus commit timeout -> ZERO paste calls, saved to History + card, never retried.
            var clip1 = new FakeClipboardBackend();
            clip1.Seed(new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("Keep me")));
            using var paste1 = new GuardedPasteInserter(clip1, autoTick: false);
            var timeoutIme = new ScriptedImeBridge(_ => new ImeAck(false, "timeout"));
            var cards1 = new List<CopyCardOffer>();
            var coord1 = new LinuxInsertionCoordinator(LinuxSessionKind.GnomeWayland, win, a11y, timeoutIme, paste1, store, c => cards1.Add(c));

            await coord1.BeginTakeAsync(CancellationToken.None);
            var out1 = await coord1.FinishTakeAsync("Fictional single take.", store.Preferences, CancellationToken.None);
            check("IME commit ack timeout never falls through to clipboard paste",
                !out1.Inserted && out1.RouteUsed == InsertionRoute.CopyCardOnly && out1.SavedToHistory &&
                out1.CopyCard != null && cards1.Count == 1 && timeoutIme.Committed.Count == 1 &&
                clip1.PasteCalls == 0,
                $"inserted={out1.Inserted} route={out1.RouteUsed} pasteCalls={clip1.PasteCalls}");

            // 2. GNOME IBus commit socket drop -> ZERO paste calls, saved to History + card.
            var clip2 = new FakeClipboardBackend();
            using var paste2 = new GuardedPasteInserter(clip2, autoTick: false);
            var dropIme = new ScriptedImeBridge(_ => new ImeAck(false, "disconnected"));
            var coord2 = new LinuxInsertionCoordinator(LinuxSessionKind.GnomeWayland, win, a11y, dropIme, paste2, store);

            await coord2.BeginTakeAsync(CancellationToken.None);
            var out2 = await coord2.FinishTakeAsync("Fictional drop take.", store.Preferences, CancellationToken.None);
            check("IME commit socket drop never falls through to clipboard paste",
                !out2.Inserted && out2.RouteUsed == InsertionRoute.CopyCardOnly && out2.SavedToHistory &&
                out2.CopyCard != null && clip2.PasteCalls == 0,
                $"inserted={out2.Inserted} pasteCalls={clip2.PasteCalls}");

            // 3. GNOME IBus no_take refusal -> NEVER re-begins and NEVER falls back to paste!
            var clip3 = new FakeClipboardBackend();
            using var paste3 = new GuardedPasteInserter(clip3, autoTick: false);
            var refusedIme = new ScriptedImeBridge(_ => new ImeAck(false, "no_take"));
            var coord3 = new LinuxInsertionCoordinator(LinuxSessionKind.GnomeWayland, win, a11y, refusedIme, paste3, store);

            await coord3.BeginTakeAsync(CancellationToken.None);
            var out3 = await coord3.FinishTakeAsync("Fictional focus-lost take.", store.Preferences, CancellationToken.None);
            check("IME no_take refuses without re-begin and without paste fallback",
                !out3.Inserted && out3.Refusal == DeliveryRefusal.FocusChanged &&
                refusedIme.BeginCount == 1 && refusedIme.Committed.Count == 1 && clip3.PasteCalls == 0,
                $"begins={refusedIme.BeginCount} commits={refusedIme.Committed.Count} pasteCalls={clip3.PasteCalls}");
        } finally {
            try { Directory.Delete(cfgDir, recursive: true); } catch { }
        }
    }

    static async Task TestDictationLoopEndToEndAsync(Action<string, bool, string?> check)
    {
        string cfgDir = Path.Combine(Path.GetTempPath(), $"pflow-loop-test-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(cfgDir);
        try {
            var store = LinuxSettingsStore.Open(cfgDir);
            var keySource = new FakeKeySource();
            using var trigger = new LinuxKeyTrigger(keySource);
            var ime = new FakeImeBridge();
            var copyCards = new List<CopyCardOffer>();

            // 1. Custom key learned & persisted across restart via LinuxSettingsStore.
            var learned = await trigger.LearnAndSaveAsync(store, store.Preferences, hasAltGr: false, CancellationToken.None);
            check("learned custom key F8 saves via LinuxSettingsStore", learned.Status == LearnKeyStatus.Learned && store.Preferences.ActivationKey == "f8", store.Preferences.ActivationKey);
            var reloaded = LinuxSettingsStore.Open(cfgDir);
            check("custom key F8 survives settings reload", reloaded.Preferences.ActivationKey == "f8", reloaded.Preferences.ActivationKey);

            // Restore Right Ctrl.
            await trigger.ApplyKeyAsync(store, store.Preferences, LinuxActivationKeys.Resolve("rightControl"), false, CancellationToken.None);

            // 2. Hold Right Ctrl on GNOME Wayland -> transcribe -> commit via IBus + saved to History.
            var coord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new FixedWindowProvider(null),
                new FixedA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Entry, "chromium")),
                ime,
                pasteInserter: null,
                stateStore: store,
                onCopyCard: c => copyCards.Add(c));

            int transcribeCount = 0;
            using var loop = new LinuxDictationLoop(
                trigger,
                new FakeAudioSource(),
                (_, _, _) => {
                    transcribeCount++;
                    return Task.FromResult(new DictationResult("Fictional hello.", SpeechListeners.Parakeet, SpeechListeners.Parakeet, false, null, 20));
                },
                coord,
                store.Preferences);

            var done1 = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            loop.TakeFinished += o => done1.TrySetResult(o);

            keySource.Press(1000);
            keySource.Release(1600);
            var outcome1 = await done1.Task.WaitAsync(TimeSpan.FromSeconds(2));
            check("hold Right Ctrl commits via IME and saves History",
                outcome1.Inserted && outcome1.RouteUsed == InsertionRoute.Ime && outcome1.SavedToHistory &&
                ime.Committed.SequenceEqual(["Fictional hello. "]) && store.History.Count == 1 && store.History[0].Text == "Fictional hello.",
                $"committed={string.Join("|", ime.Committed)}");

            // 3. Chord Right Ctrl + C aborts hold without transcribing or inserting.
            keySource.Press(3000);
            keySource.Chord(3050);
            keySource.Release(3100);
            if (loop.LastWorkTask != null) await loop.LastWorkTask.WaitAsync(TimeSpan.FromSeconds(2));
            check("Right Ctrl + C chord aborts hold with zero transcription", transcribeCount == 1 && ime.Committed.Count == 1, null);

            // 4. Double-tap within 300ms starts hands-free; single tap stops and inserts.
            var done2 = new TaskCompletionSource<InsertionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            loop.TakeFinished += o => done2.TrySetResult(o);
            keySource.Press(5000);
            keySource.Release(5100);
            keySource.Press(5250);
            check("double-tap within 300ms enters continuous hands-free mode", trigger.Continuous && trigger.Recording, null);
            keySource.Release(5350);
            check("releasing second tap keeps recording in continuous mode", trigger.Continuous && trigger.Recording, null);
            keySource.Press(6000);
            keySource.Release(6080);
            var outcome2 = await done2.Task.WaitAsync(TimeSpan.FromSeconds(2));
            check("single tap stops continuous mode and inserts", outcome2.Inserted && !trigger.Recording && !trigger.Continuous, null);

            // 5. Refused target (password) saves to History and shows Copy card with zero IME commits.
            int beforeCommits = ime.Committed.Count;
            var pwCoord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland,
                new FixedWindowProvider(null),
                new FixedA11yProbe(new TargetAccessibilitySnapshot(true, false, AtSpiRoles.PasswordText, true, false, true, false, null, "chromium")),
                ime,
                pasteInserter: null,
                stateStore: store,
                onCopyCard: c => copyCards.Add(c));
            var pwOut = await pwCoord.FinishTakeAsync("Never typed into password", store.Preferences, CancellationToken.None);
            check("password target skips IME, saves to History, and offers Copy card",
                !pwOut.Inserted && pwOut.SavedToHistory && pwOut.CopyCard != null &&
                ime.Committed.Count == beforeCommits && copyCards.Count == 1, null);
        } finally {
            Directory.Delete(cfgDir, recursive: true);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LinuxInputEvent
    {
        public long TvSec;
        public long TvUsec;
        public ushort Type;
        public ushort Code;
        public int Value;
    }

    static byte[] EncodeKeyEvent(ushort code, int value)
    {
        var ev = new LinuxInputEvent { Type = 1 /* EV_KEY */, Code = code, Value = value };
        byte[] bytes = new byte[Marshal.SizeOf<LinuxInputEvent>()];
        MemoryMarshal.Write(bytes, in ev);
        return bytes;
    }

    static async Task TestKeydDaemonSocketAndAbuseAsync(Action<string, bool, string?> check)
    {
        string buildCache = Environment.GetEnvironmentVariable("PFLOW_BUILD_CACHE")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "pflow-linux-build");
        string daemonPath = Path.Combine(buildCache, "keyd-build", "pflow-keyd-test-daemon");
        if (!File.Exists(daemonPath)) {
            check("pflow-keyd-test-daemon binary exists for socket tests", false, daemonPath);
            return;
        }

        string dir = Path.Combine("/tmp", $"pf-kd-{Guid.NewGuid():N}"[..16]);
        Directory.CreateDirectory(dir);
        string sock = Path.Combine(dir, "events.sock");
        string fifo = Path.Combine(dir, "kbd.fifo");
        Process? daemon = null;
        try {
            using (var mk = Process.Start("mkfifo", fifo)!) mk.WaitForExit(2000);
            daemon = Process.Start(new ProcessStartInfo(daemonPath, $"--socket \"{sock}\" --input-fifo \"{fifo}\" --same-uid") {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && !File.Exists(sock)) await Task.Delay(25);
            check("pflow-keyd creates events.sock with mode 0666",
                File.Exists(sock) && File.GetUnixFileMode(sock) == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite),
                File.Exists(sock) ? File.GetUnixFileMode(sock).ToString() : "missing");

            using var fifoStream = new FileStream(fifo, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

            // 1. Legitimate client receives Right Ctrl down/up and chord_aborted.
            using var client = new KeydClient(sock);
            var events = new List<string>();
            var gotUp = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gotChord = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.KeyDown += _ => events.Add("down");
            client.KeyUp += _ => { events.Add("up"); gotUp.TrySetResult(true); };
            client.ChordAborted += _ => { events.Add("chord"); gotChord.TrySetResult(true); };

            await client.StartAsync(LinuxActivationKeys.KeyRightCtrl, hasAltGr: false, CancellationToken.None);

            await fifoStream.WriteAsync(EncodeKeyEvent(97, 1));
            await fifoStream.WriteAsync(EncodeKeyEvent(46 /* KEY_C */, 1));
            await fifoStream.WriteAsync(EncodeKeyEvent(97, 0));
            await fifoStream.FlushAsync();

            await gotChord.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await gotUp.Task.WaitAsync(TimeSpan.FromSeconds(2));
            check("pflow-keyd socket emits down, chord_aborted, up for Right Ctrl + C",
                events.SequenceEqual(["down", "chord", "up"]), string.Join(",", events));

            // 2. Same-user abuse client asking for KEY_A (30) is refused and gets zero events, and learn loop hits cooldown.
            using var abuser = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await abuser.ConnectAsync(new UnixDomainSocketEndPoint(sock));
            using var aStream = new NetworkStream(abuser, ownsSocket: false);
            using var aReader = new StreamReader(aStream, Encoding.ASCII);
            using var aWriter = new StreamWriter(aStream, Encoding.ASCII) { AutoFlush = true };

            await aWriter.WriteLineAsync("set_key 30");
            string? setReply = await aReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
            check("same-user abuse client set_key KEY_A refused by pflow-keyd", setReply == "error refused", setReply);

            await fifoStream.WriteAsync(EncodeKeyEvent(30, 1));
            await fifoStream.WriteAsync(EncodeKeyEvent(30, 0));
            await fifoStream.FlushAsync();
            await aWriter.WriteLineAsync("ping");
            string? pingReply = await aReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
            check("same-user abuse client receives zero events for KEY_A", pingReply == "pong", pingReply);

            await aWriter.WriteLineAsync("learn_one_key");
            string? l1 = await aReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
            await fifoStream.WriteAsync(EncodeKeyEvent(30, 1));
            await fifoStream.FlushAsync();
            string? l1Event = await aReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
            check("learn_one_key refuses KEY_A with generic learn_refused and zero keycode",
                l1 == "ok learning" && l1Event == "learn_refused", $"{l1} / {l1Event}");

            await aWriter.WriteLineAsync("learn_one_key");
            string? l2 = await aReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
            check("looping learn_one_key immediately hits pflow-keyd cooldown",
                l2 != null && l2.StartsWith("error rate_limited ", StringComparison.Ordinal), l2);
        } finally {
            if (daemon != null) {
                try { if (!daemon.HasExited) daemon.Kill(); } catch { }
                daemon.Dispose();
            }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    static async Task TestX11ClipboardUnderXvfbAsync(Action<string, bool, string?> check)
    {
        int displayNum = -1;
        int startDisplay = 90 + (Environment.ProcessId % 80);
        for (int offset = 0; offset < 900; offset++) {
            int cand = 90 + ((startDisplay - 90 + offset) % 900);
            if (!File.Exists($"/tmp/.X{cand}-lock") && !File.Exists($"/tmp/.X11-unix/X{cand}")) {
                displayNum = cand;
                break;
            }
        }
        if (displayNum < 0) {
            check("Xvfb free display found for X11 clipboard test", false, "no free display in 90..989");
            return;
        }
        string displayName = $":{displayNum}";
        string xLock = $"/tmp/.X{displayNum}-lock";
        string xSock = $"/tmp/.X11-unix/X{displayNum}";
        Process? xvfb = null;
        int xvfbPid = 0;
        try {
            xvfb = Process.Start(new ProcessStartInfo("Xvfb", $"{displayName} -screen 0 640x480x24 -nolisten tcp") {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (xvfb == null) {
                check("Xvfb started for X11 clipboard test", false, "start returned null");
                return;
            }
            xvfbPid = xvfb.Id;
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && !File.Exists(xSock)) await Task.Delay(30);

            using var backend = new X11ClipboardBackend(displayName);
            using var observer = new X11ClipboardBackend(displayName);

            byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
            var seedSnap = new ClipboardSnapshot([
                new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("X11 prior text")),
                new ClipboardMimeItem("image/png", png),
            ]);
            uint obsSeq = observer.CurrentSequence();
            var seeded = await observer.RestoreAsync(seedSnap, obsSeq, CancellationToken.None);
            check("X11 observer seeds multi-MIME clipboard", seeded.Restored == true, null);

            // Capture snapshot from backend (cross-client X11 selection transfer!), set secret text, inspect hint from observer, send Ctrl+V, restore.
            var snap = await backend.SnapshotAsync(CancellationToken.None);
            check("X11 backend snapshots cross-client text + PNG MIME types",
                snap != null &&
                snap.Value.Snapshot.Items.Any(i => i.MimeType == "image/png" && i.Data.SequenceEqual(png)) &&
                snap.Value.Snapshot.Items.Any(i => i.MimeType == "text/plain;charset=utf-8" && Encoding.UTF8.GetString(i.Data) == "X11 prior text"),
                null);

            uint? secretSeq = await backend.SetSecretTextAsync("X11 fictional take", snap!.Value.Sequence, CancellationToken.None);
            check("X11 SetSecretTextAsync installs selection", secretSeq != null, null);

            var duringSnap = await observer.SnapshotAsync(CancellationToken.None);
            var hint = duringSnap?.Snapshot.Items.FirstOrDefault(i => i.MimeType == GuardedPasteInserter.PasswordManagerHintMime);
            check("X11 secret selection exposes x-kde-passwordManagerHint=secret to peers",
                hint != null && Encoding.ASCII.GetString(hint.Data) == "secret", null);

            bool pasted = await backend.SendPasteAsync(CancellationToken.None) == PasteDispatch.Sent;
            check("X11 XTest Ctrl+V dispatches cleanly", pasted, null);

            var restored = await backend.RestoreAsync(snap.Value.Snapshot, secretSeq!.Value, CancellationToken.None);
            check("X11 RestoreAsync restores prior multi-MIME clipboard", restored.Restored == true, null);

            var afterSnap = await observer.SnapshotAsync(CancellationToken.None);
            check("X11 peer reads restored text and PNG intact",
                afterSnap != null &&
                afterSnap.Value.Snapshot.Items.Any(i => i.MimeType == "image/png" && i.Data.SequenceEqual(png)) &&
                afterSnap.Value.Snapshot.Items.Any(i => i.MimeType == "text/plain;charset=utf-8" && Encoding.UTF8.GetString(i.Data) == "X11 prior text"),
                null);

            // Simulate newer user copy from observer -> backend refuses to overwrite!
            uint? secretSeq2 = await backend.SetSecretTextAsync("Take 2", restored.CurrentSequence, CancellationToken.None);
            uint obsCur = observer.CurrentSequence();
            await observer.RestoreAsync(new ClipboardSnapshot([new ClipboardMimeItem("text/plain;charset=utf-8", Encoding.UTF8.GetBytes("User newer X11 copy"))]), obsCur, CancellationToken.None);
            await Task.Delay(50);
            var moot = await backend.RestoreAsync(snap.Value.Snapshot, secretSeq2!.Value, CancellationToken.None);
            check("X11 RestoreAsync returns null (moot) and preserves newer user copy", moot.Restored == null, moot.Restored?.ToString());

            // P2-R3 live X11 proof: an owner offering text/plain + unreadable image/bmp must fail SnapshotAsync
            // and never clobber the user's clipboard.
            string partialOwnerScript = """
import ctypes, os, sys, time

x11 = ctypes.CDLL("libX11.so.6")
x11.XOpenDisplay.argtypes = [ctypes.c_char_p]
x11.XOpenDisplay.restype = ctypes.c_void_p
x11.XDefaultRootWindow.argtypes = [ctypes.c_void_p]
x11.XDefaultRootWindow.restype = ctypes.c_ulong
x11.XCreateSimpleWindow.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_int, ctypes.c_uint, ctypes.c_uint, ctypes.c_uint, ctypes.c_ulong, ctypes.c_ulong]
x11.XCreateSimpleWindow.restype = ctypes.c_ulong
x11.XInternAtom.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int]
x11.XInternAtom.restype = ctypes.c_ulong
x11.XSetSelectionOwner.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_ulong]
x11.XGetSelectionOwner.argtypes = [ctypes.c_void_p, ctypes.c_ulong]
x11.XGetSelectionOwner.restype = ctypes.c_ulong
x11.XChangeProperty.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_ulong, ctypes.c_int, ctypes.c_int, ctypes.c_void_p, ctypes.c_int]
x11.XSendEvent.argtypes = [ctypes.c_void_p, ctypes.c_ulong, ctypes.c_int, ctypes.c_long, ctypes.c_void_p]
x11.XPending.argtypes = [ctypes.c_void_p]
x11.XNextEvent.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
x11.XFlush.argtypes = [ctypes.c_void_p]

class XSelectionRequestEvent(ctypes.Structure):
    _fields_ = [("type", ctypes.c_int), ("serial", ctypes.c_ulong), ("send_event", ctypes.c_int),
                ("display", ctypes.c_void_p), ("owner", ctypes.c_ulong), ("requestor", ctypes.c_ulong),
                ("selection", ctypes.c_ulong), ("target", ctypes.c_ulong), ("property", ctypes.c_ulong), ("time", ctypes.c_ulong)]

class XSelectionEvent(ctypes.Structure):
    _fields_ = [("type", ctypes.c_int), ("serial", ctypes.c_ulong), ("send_event", ctypes.c_int),
                ("display", ctypes.c_void_p), ("requestor", ctypes.c_ulong), ("selection", ctypes.c_ulong),
                ("target", ctypes.c_ulong), ("property", ctypes.c_ulong), ("time", ctypes.c_ulong)]

class XEvent(ctypes.Union):
    _fields_ = [("type", ctypes.c_int), ("xselectionrequest", XSelectionRequestEvent), ("xselection", XSelectionEvent), ("pad", ctypes.c_long * 24)]

dpy = x11.XOpenDisplay(sys.argv[1].encode())
win = x11.XCreateSimpleWindow(dpy, x11.XDefaultRootWindow(dpy), 0, 0, 1, 1, 0, 0, 0)
a_clip = x11.XInternAtom(dpy, b"CLIPBOARD", 0)
a_targets = x11.XInternAtom(dpy, b"TARGETS", 0)
a_text = x11.XInternAtom(dpy, b"text/plain;charset=utf-8", 0)
a_bmp = x11.XInternAtom(dpy, b"image/bmp", 0)
x11.XSetSelectionOwner(dpy, a_clip, win, 0)
x11.XFlush(dpy)
print(f"OWNER {win}", flush=True)

end = time.monotonic() + 5.0
ev = XEvent()
while time.monotonic() < end:
    while x11.XPending(dpy) > 0:
        x11.XNextEvent(dpy, ctypes.byref(ev))
        if ev.type == 30:
            req = ev.xselectionrequest
            out = XEvent()
            out.xselection.type = 31
            out.xselection.display = req.display
            out.xselection.requestor = req.requestor
            out.xselection.selection = req.selection
            out.xselection.target = req.target
            prop = req.property if req.property != 0 else req.target
            out.xselection.time = req.time
            if req.target == a_targets:
                arr = (ctypes.c_ulong * 3)(a_targets, a_text, a_bmp)
                x11.XChangeProperty(dpy, req.requestor, prop, 4, 32, 0, arr, 3)
                out.xselection.property = prop
            elif req.target == a_text:
                data = b"Untouched user text"
                x11.XChangeProperty(dpy, req.requestor, prop, a_text, 8, 0, data, len(data))
                out.xselection.property = prop
            else:
                out.xselection.property = 0
            x11.XSendEvent(dpy, req.requestor, 0, 0, ctypes.byref(out))
            x11.XFlush(dpy)
        elif ev.type == 29:
            print("CLOBBERED", flush=True)
            sys.exit(2)
    time.sleep(0.01)
""";
            using var ownerProc = Process.Start(new ProcessStartInfo("python3", ["-c", partialOwnerScript, displayName]) {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            string? ownerLine = ownerProc != null ? await ownerProc.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)) : null;
            bool ownerReady = ownerLine != null && ownerLine.StartsWith("OWNER ", StringComparison.Ordinal);
            var partialSnap = ownerReady ? await backend.SnapshotAsync(CancellationToken.None) : null;
            using var partialInserter = new GuardedPasteInserter(backend, autoTick: false);
            var partialPaste = ownerReady
                ? await partialInserter.PasteAsync("Must not overwrite", "Must not overwrite", keepCopyOnClipboard: false, CancellationToken.None)
                : new PasteInsertOutcome(true);
            bool clobbered = ownerProc != null && ownerProc.HasExited && ownerProc.ExitCode == 2;
            try { if (ownerProc != null && !ownerProc.HasExited) ownerProc.Kill(); } catch { }
            check("X11 live snapshot fails when offered image/bmp cannot be read and leaves clipboard untouched",
                ownerReady && partialSnap == null && !partialPaste.Inserted && !clobbered,
                $"ownerReady={ownerReady} snapNull={partialSnap == null} inserted={partialPaste.Inserted} clobbered={clobbered}");
        } finally {
            if (xvfb != null) {
                try {
                    if (!xvfb.HasExited) {
                        xvfb.Kill();
                        xvfb.WaitForExit(1000);
                    }
                } catch { }
                xvfb.Dispose();
                if (xvfbPid > 0) {
                    try {
                        if (File.Exists(xLock) &&
                            int.TryParse(File.ReadAllText(xLock).Trim(), out int lockPid) &&
                            lockPid == xvfbPid) {
                            File.Delete(xLock);
                            if (File.Exists(xSock)) File.Delete(xSock);
                        }
                    } catch { }
                }
            }
        }
    }
}
