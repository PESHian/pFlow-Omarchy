using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Tests;

[SupportedOSPlatform("linux")]
static class DebianPhase2Tests
{
    public static async Task RunAllAsync(Action<string, bool, string?> check)
    {
        TestReplacedEngine(check);
        await TestRejectedPeerAsync(check);
        TestGnomeInputSourceParsing(check);
        TestGnomeInputSourceMonitorEvents(check);
        TestGnomeWaylandTargetGuard(check);
        TestX11GnomeFallbackTargetGuard(check);
        await TestGnomeWaylandCoordinatorRoutesAsync(check);
        await TestIBusPeerBridgeProtocolAsync(check);
        TestAtSpiGnomeWaylandWake(check);
    }

    static void TestGnomeInputSourceParsing(Action<string, bool, string?> check)
    {
        var unavail = GnomeInputSourceMonitor.Parse(null, null, null);
        check("GnomeInputSourceMonitor.Parse returns Unavailable when all inputs null", !unavail.Available && !unavail.IsAdded && !unavail.IsActive, null);

        var usOnly = GnomeInputSourceMonitor.Parse("[('xkb', 'us')]", "@a(ss) []", "xkb:us::eng");
        check("GnomeInputSourceMonitor US only reports not added and not active",
            usOnly.Available && !usOnly.IsAdded && !usOnly.IsActive && usOnly.ActiveSourceId == "xkb:us", usOnly.ToString());

        var addedNotActive = GnomeInputSourceMonitor.Parse("[('xkb', 'us'), ('ibus', 'pflow')]", "@a(ss) []", "xkb:us::eng");
        check("GnomeInputSourceMonitor added-not-active reports IsAdded=true IsActive=false",
            addedNotActive.Available && addedNotActive.IsAdded && !addedNotActive.IsActive && addedNotActive.ActiveSourceId == "xkb:us", addedNotActive.ToString());

        var activeUs = GnomeInputSourceMonitor.Parse("[('xkb', 'us'), ('ibus', 'pflow')]", "[('ibus', 'pflow'), ('xkb', 'us')]", "pflow");
        check("GnomeInputSourceMonitor active on US reports IsAdded=true IsActive=true",
            activeUs.Available && activeUs.IsAdded && activeUs.IsActive && activeUs.ActiveSourceId == "ibus:pflow", activeUs.ToString());

        var activeDe = GnomeInputSourceMonitor.Parse("[('xkb', 'de'), ('ibus', 'pflow')]", "[('ibus', 'pflow'), ('xkb', 'de')]", "pflow");
        check("GnomeInputSourceMonitor active on German layout reports IsAdded=true IsActive=true",
            activeDe.Available && activeDe.IsAdded && activeDe.IsActive && activeDe.ActiveSourceId == "ibus:pflow", activeDe.ToString());

        var switchedAway = GnomeInputSourceMonitor.Parse("[('xkb', 'de'), ('ibus', 'pflow')]", "[('xkb', 'de'), ('ibus', 'pflow')]", "xkb:us::eng");
        check("GnomeInputSourceMonitor switched away reports IsAdded=true IsActive=false",
            switchedAway.Available && switchedAway.IsAdded && !switchedAway.IsActive && switchedAway.ActiveSourceId == "xkb:de", switchedAway.ToString());

        var pwTempSwap = GnomeInputSourceMonitor.Parse("[('xkb', 'us'), ('ibus', 'pflow')]", "[('ibus', 'pflow'), ('xkb', 'us')]", "xkb:us::eng");
        check("GnomeInputSourceMonitor keeps IsActive=true when GNOME temporarily swaps IBus on password focus",
            pwTempSwap.Available && pwTempSwap.IsAdded && pwTempSwap.IsActive && pwTempSwap.ActiveSourceId == "ibus:pflow", pwTempSwap.ToString());

        var gsettingsOnly = GnomeInputSourceMonitor.Parse("[('xkb', 'us'), ('ibus', 'pflow')]", "[('ibus', 'pflow'), ('xkb', 'us')]", null);
        check("GnomeInputSourceMonitor works from GSettings when ibus engine is unavailable",
            gsettingsOnly.Available && gsettingsOnly.IsAdded && gsettingsOnly.IsActive && gsettingsOnly.ActiveSourceId == "ibus:pflow", gsettingsOnly.ToString());
    }

    static void TestGnomeInputSourceMonitorEvents(Action<string, bool, string?> check)
    {
        var sequence = new Queue<GnomeInputSourceStatus>([
            new GnomeInputSourceStatus(IsAdded: true, IsActive: true, ActiveSourceId: "ibus:pflow", Available: true),
            new GnomeInputSourceStatus(IsAdded: true, IsActive: true, ActiveSourceId: "ibus:pflow", Available: true),
            new GnomeInputSourceStatus(IsAdded: true, IsActive: false, ActiveSourceId: "xkb:de", Available: true),
        ]);
        var events = new List<GnomeInputSourceStatus>();
        using var monitor = new GnomeInputSourceMonitor(() => sequence.Count > 0 ? sequence.Dequeue() : GnomeInputSourceStatus.Unavailable, watchGSettings: false);
        monitor.StatusChanged += s => events.Add(s);

        monitor.Start();
        monitor.Refresh(); // unchanged -> no duplicate event
        monitor.Refresh(); // switched away -> fires event

        check("GnomeInputSourceMonitor fires StatusChanged only on transitions",
            events.Count == 2 && events[0].IsActive && !events[1].IsActive && !monitor.Current.IsActive,
            $"count={events.Count}");
    }

    static void TestGnomeWaylandTargetGuard(Action<string, bool, string?> check)
    {
        var a11yOk = TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Entry, "chrome");
        var imeFocused = new ImeFocusState(true, "ibus", true, false, false, "chrome", "", "");
        var imeNotFocused = new ImeFocusState(true, "ibus", false, false, false, "", "", "");
        var addedActive = new GnomeInputSourceStatus(true, true, "ibus:pflow", true);
        var addedInactive = new GnomeInputSourceStatus(true, false, "xkb:de", true);
        var notAdded = new GnomeInputSourceStatus(false, false, "xkb:us", true);
        var keyDownBegan = new KeyDownCapture(LinuxTargetGuard.ResolveAppId(null, a11yOk), null, "chrome", ImeTakeBegan: true, ImeFocusGen: 1, InsertionRoute.Ime);

        var ok = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland, keyDownBegan, null, imeFocused, a11yOk, addedActive));
        check("GNOME Wayland active IBus allows commit",
            ok.ShouldSend && LinuxTargetGuard.FixedRoute(LinuxSessionKind.GnomeWayland) == InsertionRoute.Ime, ok.ToString());

        var switched = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland, keyDownBegan, null, imeNotFocused, a11yOk, addedInactive));
        check("GNOME Wayland switched-away input source refuses with clear warning",
            !switched.ShouldSend && switched.Refusal == DeliveryRefusal.KeysBlocked &&
            switched.Status == LinuxTargetGuard.GnomeInputSourceSwitchedAwayRefusal,
            switched.ToString());

        var missing = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland, keyDownBegan, null, imeNotFocused, a11yOk, notAdded));
        check("GNOME Wayland missing pFlow Dictation source refuses with Setup warning",
            !missing.ShouldSend && missing.Refusal == DeliveryRefusal.KeysBlocked &&
            missing.Status == LinuxTargetGuard.GnomeInputSourceNotAddedRefusal,
            missing.ToString());

        var nonIme = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland, keyDownBegan, null, imeNotFocused, a11yOk, addedActive));
        check("GNOME Wayland non-IME app refuses without clipboard paste",
            !nonIme.ShouldSend && nonIme.Refusal == DeliveryRefusal.KeysBlocked &&
            nonIme.Status == LinuxTargetGuard.GnomeImeUnavailableRefusal,
            nonIme.ToString());

        var a11yPw = new TargetAccessibilitySnapshot(true, false, AtSpiRoles.PasswordText, true, false, true, false, null, "chrome");
        var pwSwitched = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland, keyDownBegan, null, imeNotFocused, a11yPw, addedInactive));
        check("GNOME Wayland password refusal takes precedence over switched-away warning",
            !pwSwitched.ShouldSend && pwSwitched.Refusal == DeliveryRefusal.Password, pwSwitched.ToString());

        var a11yTerm = new TargetAccessibilitySnapshot(true, false, AtSpiRoles.Terminal, true, false, false, true, null, "kgx");
        var termSwitched = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland, keyDownBegan, null, imeNotFocused, a11yTerm, addedInactive));
        check("GNOME Wayland terminal refusal takes precedence over switched-away warning",
            !termSwitched.ShouldSend && termSwitched.Refusal == DeliveryRefusal.TerminalOrRemote &&
            termSwitched.Status == NoTypePlaces.Terminal, termSwitched.ToString());

        var noAtSpi = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.GnomeWayland, keyDownBegan, null, imeFocused,
            TargetAccessibilitySnapshot.Unavailable("no-focus"), addedActive));
        check("GNOME Wayland goes ahead when AT-SPI is unavailable and IBus is ready",
            noAtSpi.ShouldSend, noAtSpi.ToString());
    }

    static void TestX11GnomeFallbackTargetGuard(Action<string, bool, string?> check)
    {
        var win = new ActiveWindowInfo("gedit", "Gedit", "gedit", 1234, WindowId: 99);
        var a11yOk = TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Text, "gedit");
        var keyDown = new KeyDownCapture(1234, 99, "gedit", false, 0, InsertionRoute.GuardedClipboardPaste);

        var x11Paste = LinuxTargetGuard.EvaluatePasteTime(new PasteCheckInput(
            LinuxSessionKind.X11, keyDown, win, null, a11yOk));
        check("X11 always uses single GuardedClipboardPaste route",
            x11Paste.ShouldSend && LinuxTargetGuard.FixedRoute(LinuxSessionKind.X11) == InsertionRoute.GuardedClipboardPaste, x11Paste.ToString());
    }

    static void TestReplacedEngine(Action<string, bool, string?> check)
    {
        const string installed = "/usr/lib/pflow/ibus-engine-pflow";
        const string deleted = installed + " (deleted)";
        var peer = new UnixPeerCred(42, 1000, 1000);
        check("Only a replaced IBus peer can retire", ImeBridge.IsReplacedEngine(peer, 1000, deleted), null);
        check("No signal to unknown process", !ImeBridge.IsReplacedEngine(peer with { Pid = 0 }, 1000, deleted), null);
        check("No signal to another account", !ImeBridge.IsReplacedEngine(peer, 1001, deleted), null);
        check("No signal to another path", !ImeBridge.IsReplacedEngine(peer, 1000, "/tmp/ibus-engine-pflow"), null);
        check("No signal to another deleted file", !ImeBridge.IsReplacedEngine(peer, 1000, "/tmp" + deleted), null);
        check("No signal to a live IBus engine", !ImeBridge.IsReplacedEngine(peer, 1000, installed), null);
        check("No signal for a longer suffix", !ImeBridge.IsReplacedEngine(peer, 1000, deleted + ".bak"), null);
        check("No signal on unreadable path", !ImeBridge.IsReplacedEngine(peer, 1000, null), null);
    }

    sealed class SwitchedSource(GnomeSwitchOutcome outcome = GnomeSwitchOutcome.Switched) : IGnomeInputSourceSwitcher
    {
        public void RecoverIfNeeded() { }
        public GnomeSwitchOutcome SwitchInForTake(out uint ownerToken) { ownerToken = 1; return outcome; }
        public void RestoreIfSwitched(uint ownerToken) { }
        public void Dispose() { }
    }

    static async Task TestGnomeWaylandCoordinatorRoutesAsync(Action<string, bool, string?> check)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"pflow-deb-coord-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(tempDir);
        try {
            var store = new StateStore(tempDir);
            var pasteBackend = new CountingClipboardBackend();
            using var pasteInserter = new GuardedPasteInserter(pasteBackend, autoTick: false);

            var switchedMonitor = new StaticGnomeMonitor(new GnomeInputSourceStatus(true, false, "xkb:de", true));
            var nonImeBridge = new StaticImeBridge(new ImeFocusState(true, "ibus", false, false, false, "", "", ""));
            var winProvider = new StaticWindowProvider(null);
            var a11yProbe = new StaticA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(AtSpiRoles.Entry, "firefox"));

            var switchedCoord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland, winProvider, a11yProbe, nonImeBridge, pasteInserter, store, gnomeInputSource: switchedMonitor);
            await switchedCoord.BeginTakeAsync(CancellationToken.None);
            var switchedRes = await switchedCoord.FinishTakeAsync("Fictional switched take.", store.Preferences, CancellationToken.None);
            check("GNOME Wayland switched-away take refuses with KeysBlocked and never sends Ctrl+V",
                !switchedRes.Inserted &&
                switchedRes.RouteUsed == InsertionRoute.CopyCardOnly &&
                switchedRes.SavedToHistory &&
                switchedRes.Refusal == DeliveryRefusal.KeysBlocked &&
                switchedRes.CopyCard?.Reason == LinuxTargetGuard.GnomeInputSourceSwitchedAwayRefusal &&
                pasteBackend.PasteCalls == 0,
                $"route={switchedRes.RouteUsed} pasteCalls={pasteBackend.PasteCalls}");

            var activeMonitor = new StaticGnomeMonitor(new GnomeInputSourceStatus(true, true, "ibus:pflow", true));
            var replacement = new StaticImeBridge(ImeFocusState.Disconnected) { WaitingForReplacement = true };
            var waiting = new LinuxInsertionCoordinator(LinuxSessionKind.GnomeWayland, winProvider, a11yProbe,
                replacement, pasteInserter, store, gnomeInputSource: activeMonitor, gnomeSwitcher: new SwitchedSource());
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await waiting.BeginTakeAsync(default);
            long elapsed = watch.ElapsedMilliseconds;
            var timeout = await waiting.FinishTakeAsync("Example.", store.Preferences, default);
            check("Unanswered replacement gets a bounded wait and sign-out advice on the Copy card",
                elapsed is >= 2450 and < 5000 && !timeout.Inserted && timeout.SavedToHistory &&
                timeout.RouteUsed == InsertionRoute.CopyCardOnly && pasteBackend.PasteCalls == 0 &&
                timeout.CopyCard?.Reason == "To put your words in the app again, sign out and back in once.",
                $"elapsed={elapsed}, refusal={timeout.Refusal}");

            async Task Probe(bool pending, bool connectedAtStart, bool connectedAtEnd, GnomeSwitchOutcome source)
            {
                var disconnected = ImeFocusState.Disconnected;
                var connected = nonImeBridge.FocusState;
                var engine = new StaticImeBridge(connectedAtStart ? connected : disconnected) { WaitingForReplacement = pending };
                var coord = new LinuxInsertionCoordinator(LinuxSessionKind.GnomeWayland, winProvider, a11yProbe,
                    engine, pasteInserter, new StateStore(Path.Combine(tempDir, Guid.NewGuid().ToString())), gnomeInputSource: switchedMonitor, gnomeSwitcher: new SwitchedSource(source));
                var timer = System.Diagnostics.Stopwatch.StartNew();
                await coord.BeginTakeAsync(default);
                long ms = timer.ElapsedMilliseconds;
                engine.FocusState = connectedAtEnd ? connected : disconnected;
                var result = await coord.FinishTakeAsync("Example.", store.Preferences, default);
                check($"GNOME wait and switched-away advice pending={pending} connected={connectedAtStart}/{connectedAtEnd} source={source}",
                    (pending ? ms is >= 2450 and < 5000 : ms is >= 430 and < 1400) &&
                    result.CopyCard?.Reason == LinuxTargetGuard.GnomeInputSourceSwitchedAwayRefusal, $"ms={ms}, reason={result.CopyCard?.Reason}");
            }
            await Task.WhenAll(Probe(false, false, false, GnomeSwitchOutcome.Switched),
                Probe(true, true, false, GnomeSwitchOutcome.Switched),
                Probe(true, false, true, GnomeSwitchOutcome.AlreadyActive));

            var nonImeCoord = new LinuxInsertionCoordinator(
                LinuxSessionKind.GnomeWayland, winProvider, a11yProbe, nonImeBridge, pasteInserter, store, gnomeInputSource: activeMonitor);
            await nonImeCoord.BeginTakeAsync(CancellationToken.None);
            var nonImeRes = await nonImeCoord.FinishTakeAsync("Fictional non-IME take.", store.Preferences, CancellationToken.None);
            check("GNOME Wayland non-IME app refuses without sending Ctrl+V",
                !nonImeRes.Inserted &&
                nonImeRes.RouteUsed == InsertionRoute.CopyCardOnly &&
                nonImeRes.SavedToHistory &&
                nonImeRes.Refusal == DeliveryRefusal.KeysBlocked &&
                nonImeRes.CopyCard?.Reason == LinuxTargetGuard.GnomeImeUnavailableRefusal &&
                pasteBackend.PasteCalls == 0,
                $"route={nonImeRes.RouteUsed} pasteCalls={pasteBackend.PasteCalls}");
        } finally {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    sealed class ObservedPaths : IEqualityComparer<string>
    {
        public volatile bool CheckedIbus;
        public bool Equals(string? x, string? y) => x == y;
        public int GetHashCode(string path)
        {
            if (path == ImeBridge.IbusEngine) CheckedIbus = true;
            return StringComparer.Ordinal.GetHashCode(path);
        }
    }

    static async Task TestRejectedPeerAsync(Action<string, bool, string?> check)
    {
        string path = $"/tmp/pf-rejected-{Guid.NewGuid():N}";
        using var bridge = new ImeBridge(path, ["/usr/bin/fcitx5"]);
        // Observe the session gate without replacing an installed system executable.
        var paths = new ObservedPaths();
        typeof(ImeBridge).GetField("allowedPeerExes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(bridge, new HashSet<string>(["/usr/bin/fcitx5"], paths));
        bridge.Start();
        using var peer = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await peer.ConnectAsync(new UnixDomainSocketEndPoint(path));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int read = await peer.ReceiveAsync(new byte[1], SocketFlags.None, limit.Token);
        check("Rejected fcitx peer checks IBus eligibility before retirement", read == 0 && paths.CheckedIbus && !bridge.WaitingForReplacement, null);

        if (Environment.OSVersion.Version < new Version(6, 5)) return; // SO_PEERPIDFD
        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(path + "-child"));
        server.Listen(1);
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("python3") {
            ArgumentList = { "-c", "import socket,sys; s=socket.socket(socket.AF_UNIX); s.connect(sys.argv[1]); s.recv(1)", path + "-child" }
        })!;
        using var client = await server.AcceptAsync(limit.Token);
        bool reread = false;
        UnixPeerCredentials.TerminatePeer(client, () => { reread = true; return false; });
        client.Dispose();
        await child.WaitForExitAsync(limit.Token);
        check("Changed executable on second read spares the socket peer", reread && child.ExitCode == 0, null);
    }

    static async Task TestIBusPeerBridgeProtocolAsync(Action<string, bool, string?> check)
    {
        check("ImeBridge session allowlists isolate GNOME IBus and Hyprland fcitx5",
            ImeBridge.DefaultAllowedPeerExes.SequenceEqual(["/usr/lib/pflow/ibus-engine-pflow"]) &&
            ImeBridge.AllowedPeerExesForSession(LinuxSessionKind.GnomeWayland).SequenceEqual(["/usr/lib/pflow/ibus-engine-pflow"]) &&
            ImeBridge.AllowedPeerExesForSession(LinuxSessionKind.HyprlandWlroots).SequenceEqual(["/usr/bin/fcitx5"]) &&
            ImeBridge.AllowedPeerExesForSession(LinuxSessionKind.X11).Length == 0, null);

        string sock = $"/tmp/pf-ibus-{Guid.NewGuid():N}"[..32] + ".sock";
        string? myExe = UnixPeerCredentials.ReadProcessExe(Environment.ProcessId);
        using var bridge = new ImeBridge(sock, myExe != null ? [myExe] : null);
        typeof(ImeBridge).GetField("waitingForReplacement", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(bridge, true);
        bridge.Start();

        using var peer = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await peer.ConnectAsync(new UnixDomainSocketEndPoint(sock));
        await peer.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"hello\",\"engine\":\"ibus\",\"version\":1}\n"));
        await peer.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"focus\",\"focused\":true,\"password\":false,\"terminal\":false,\"program\":\"\",\"left\":\"a\",\"right\":\"\"}\n"));

        for (int i = 0; i < 40 && !bridge.FocusState.Focused; i++) await Task.Delay(25);
        check("Accepted engine clears replacement wait", !bridge.WaitingForReplacement, null);
        check("ImeBridge accepts ibus hello and focus state",
            bridge.FocusState.Connected && bridge.FocusState.Engine == "ibus" && bridge.FocusState.Focused && bridge.FocusState.LeftChar == "a",
            bridge.FocusState.ToString());

        // Simulate peer handling begin_take + commit with boundary spacing.
        var beginTask = bridge.BeginTakeAsync(97u, CancellationToken.None);
        string beginLine = await ReadLineAsync(peer);
        using var beginDoc = JsonDocument.Parse(beginLine);
        string nonce = beginDoc.RootElement.GetProperty("nonce").GetString() ?? "";
        await peer.SendAsync(Encoding.UTF8.GetBytes($"{{\"type\":\"ack\",\"nonce\":\"{nonce}\",\"ok\":true}}\n"));
        var beginAck = await beginTask;

        var commitTask = bridge.CommitAsync("hello", beginAck.Nonce!, CancellationToken.None);
        string commitLine = await ReadLineAsync(peer);
        using var commitDoc = JsonDocument.Parse(commitLine);
        string committedText = commitDoc.RootElement.GetProperty("text").GetString() ?? "";
        await peer.SendAsync(Encoding.UTF8.GetBytes($"{{\"type\":\"ack\",\"nonce\":\"{nonce}\",\"ok\":true}}\n"));
        var commitAck = await commitTask;

        check("ImeBridge commits exact pre-spaced text for IBus without duplicating spacing",
            beginAck.Ok && commitAck.Ok && committedText == "hello",
            $"text={committedText}");
    }

    static void TestAtSpiGnomeWaylandWake(Action<string, bool, string?> check)
    {
        var transport = new WakeRecordingAtSpiTransport();
        using var probe = new AtSpiTargetProbe(transport, checkOs: false);

        // No focused object yet on GNOME Wayland (expectedPid=null) -> calls WakeAppByPidAsync(0).
        var snap1 = probe.ProbeFocused(expectedPid: null);
        check("AtSpiTargetProbe wakes registered apps (pid=0) when GNOME Wayland has no focus yet",
            !snap1.Available && transport.WakePids.Count == 1 && transport.WakePids[0] == 0,
            $"reason={snap1.Reason} wakes={string.Join(",", transport.WakePids)}");

        // Stale focus from prior app -> wakes again after cooldown.
        transport.EmitFocus(":1.10", "/obj/old", true);
        transport.SetInspect("/obj/old", new AtSpiObjectInfo(AtSpiRoles.Entry, [0u], new Dictionary<string, string>(), "firefox"));
        Thread.Sleep(550);
        var snap2 = probe.ProbeFocused(expectedPid: null);
        check("AtSpiTargetProbe wakes registered apps (pid=0) when GNOME Wayland focus is stale",
            !snap2.Available && snap2.Reason == "atspi-focus-stale" && transport.WakePids.Count == 2 && transport.WakePids[1] == 0,
            $"reason={snap2.Reason} wakes={string.Join(",", transport.WakePids)}");

        // LibreOffice Writer pattern: real focused editable Paragraph followed by bogus unfocused RootPane focus event.
        uint focusedEditable = (1u << AtSpiRoles.StateFocused) | (1u << AtSpiRoles.StateEditable);
        transport.SetInspect("/accessible/653", new AtSpiObjectInfo(AtSpiRoles.Paragraph, [focusedEditable], new Dictionary<string, string>(), "soffice"));
        transport.SetInspect("/accessible/11", new AtSpiObjectInfo(46, [0u], new Dictionary<string, string>(), "soffice"));
        transport.EmitFocus(":1.12", "/accessible/653", true);
        transport.EmitFocus(":1.12", "/accessible/11", true);
        var snap3 = probe.ProbeFocused(expectedPid: null);
        check("AtSpiTargetProbe falls through unfocused RootPane to live focused Paragraph",
            snap3.Available && snap3.Confirmed && snap3.Role == AtSpiRoles.Paragraph && snap3.AppName == "soffice",
            snap3.ToString());

        // Once Paragraph also loses StateFocused, probe fails closed again.
        transport.SetInspect("/accessible/653", new AtSpiObjectInfo(AtSpiRoles.Paragraph, [1u << AtSpiRoles.StateEditable], new Dictionary<string, string>(), "soffice"));
        var snap4 = probe.ProbeFocused(expectedPid: null);
        check("AtSpiTargetProbe fails closed once prior Paragraph also loses live StateFocused",
            !snap4.Available && snap4.Reason == "atspi-focus-stale",
            snap4.ToString());
    }

    sealed class WakeRecordingAtSpiTransport : IAtSpiTransport
    {
        readonly Dictionary<string, AtSpiObjectInfo> inspectByPath = new(StringComparer.Ordinal);
        public List<int> WakePids { get; } = [];
        public event Action<string, string, bool>? FocusChanged;
        public event Action<string, string, bool>? WindowActivationChanged { add { } remove { } }
        public event Action<string>? SenderDisconnected { add { } remove { } }
        public void SetInspect(string path, AtSpiObjectInfo info) => inspectByPath[path] = info;
        public void EmitFocus(string sender, string path, bool focused) => FocusChanged?.Invoke(sender, path, focused);
        public Task<bool> StartAsync(CancellationToken cancel) => Task.FromResult(true);
        public Task<int?> GetSenderPidAsync(string sender, CancellationToken cancel) => Task.FromResult<int?>(100);
        public Task<AtSpiObjectInfo?> InspectObjectAsync(string sender, string path, CancellationToken cancel) =>
            Task.FromResult(inspectByPath.TryGetValue(path, out var info) ? info : null);
        public Task<bool> WakeAppByPidAsync(int pid, CancellationToken cancel) { WakePids.Add(pid); return Task.FromResult(true); }
        public void Dispose() { }
    }

    static async Task<string> ReadLineAsync(Socket sock)
    {
        var sb = new StringBuilder();
        byte[] b = new byte[1];
        while (true) {
            int n = await sock.ReceiveAsync(b);
            if (n <= 0) break;
            if (b[0] == (byte)'\n') break;
            sb.Append((char)b[0]);
        }
        return sb.ToString();
    }

    sealed class StaticGnomeMonitor(GnomeInputSourceStatus status) : IGnomeInputSourceMonitor
    {
        public GnomeInputSourceStatus Current => status;
        public event Action<GnomeInputSourceStatus>? StatusChanged { add { } remove { } }
        public void Start() { }
        public GnomeInputSourceStatus Refresh() => status;
        public void Dispose() { }
    }

    sealed class StaticImeBridge(ImeFocusState state) : IImeBridge
    {
        public bool WaitingForReplacement { get; init; }
        public ImeFocusState FocusState { get; set; } = state;
        public bool HasActiveTake => false;
        public long FocusGeneration => 1;
        public Task<ImeAck> BeginTakeAsync(uint triggerEvdevKey, CancellationToken cancel) => Task.FromResult(new ImeAck(false, "no_focus"));
        public Task<ImeAck> UpdatePreeditAsync(uint seq, string text, string takeNonce, CancellationToken cancel) => Task.FromResult(new ImeAck(false, "no_focus"));
        public Task<ImeAck> ClearPreeditAsync(string takeNonce, CancellationToken cancel) => Task.FromResult(new ImeAck(false, "no_focus"));
        public Task<ImeAck> CommitAsync(string text, string takeNonce, CancellationToken cancel) => Task.FromResult(new ImeAck(false, "no_focus"));
        public Task CancelTakeAsync(string takeNonce, CancellationToken cancel) => Task.CompletedTask;
        public void Dispose() { }
    }

    sealed class StaticWindowProvider(ActiveWindowInfo? info) : IActiveWindowProvider
    {
        public ActiveWindowInfo? GetActiveWindow() => info;
    }

    sealed class StaticA11yProbe(TargetAccessibilitySnapshot snap) : IAtSpiTargetProbe
    {
        public TargetAccessibilitySnapshot ProbeFocused(int? expectedPid = null, int timeoutMs = CallDeadline.Default) => snap;
    }

    sealed class CountingClipboardBackend : IClipboardPasteBackend
    {
        public int Calls { get; private set; }
        public int PasteCalls { get; private set; }
        public uint CurrentSequence() { Calls++; return 0; }
        public Task<(ClipboardSnapshot Snapshot, uint Sequence)?> SnapshotAsync(CancellationToken cancel) { Calls++; return Task.FromResult<(ClipboardSnapshot, uint)?>(null); }
        public Task<uint?> SetSecretTextAsync(string text, uint expectedSequence, CancellationToken cancel) { Calls++; return Task.FromResult<uint?>(2); }
        public Task<PasteDispatch> SendPasteAsync(CancellationToken cancel, bool terminal = false) { Calls++; PasteCalls++; return Task.FromResult(PasteDispatch.Failed); }
        public Task<(bool? Restored, uint CurrentSequence)> RestoreAsync(ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken cancel) { Calls++; return Task.FromResult<(bool?, uint)>((false, 0u)); }
        public void Dispose() { }
    }
}
