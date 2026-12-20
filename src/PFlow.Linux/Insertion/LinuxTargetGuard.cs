using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Insertion;

public enum InsertionRoute
{
    CopyCardOnly,
    Ime,
    GuardedClipboardPaste,
}

public sealed record KeyDownCapture(
    long AppId,
    long? WindowId,
    string? AppName,
    bool ImeTakeBegan,
    long ImeFocusGen,
    InsertionRoute Route,
    long WindowActivationGen = 0,
    LinuxLiveCursorSession? LiveSession = null,
    bool SwitchedGnomeSource = false,
    string? ImeTakeNonce = null,
    uint GnomeSwitchOwnerToken = 0,
    Func<bool>? IsCurrentTake = null,
    WindowActivation? StartingWindow = null,
    bool TerminalPaste = false,
    string? TerminalReason = null,
    bool ReplacementTimedOut = false)
{
    internal AccessibleField? Field { get; init; }
    internal long? StartingFcitxGeneration { get; init; }
    internal HyprlandFocusWatch? WindowWatch { get; init; }
}

public sealed record PasteCheckInput(
    LinuxSessionKind Session,
    KeyDownCapture? KeyDown,
    ActiveWindowInfo? Window,
    ImeFocusState? Ime,
    TargetAccessibilitySnapshot? Accessibility,
    GnomeInputSourceStatus? GnomeInputSource = null,
    bool KeysStillHeld = false,
    bool ClipboardUnavailable = false,
    bool Composing = false,
    bool ImeTakeLost = false,
    long WindowActivationGen = 0,
    long ImeFocusGen = 0,
    long LastFocusLoss = 0,
    bool AtDispatch = false);

internal sealed class LinuxRemoteViewers
{
    internal const string UnavailableLog = "Remote viewer list unavailable. Automatic paste disabled.";
    readonly HashSet<string> appIds = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> classes = new(StringComparer.OrdinalIgnoreCase);

    internal bool Matches(string? id) => !string.IsNullOrEmpty(id) &&
        (appIds.Contains(id) || classes.Contains(id) ||
         id.StartsWith("qemu-system-", StringComparison.OrdinalIgnoreCase));

    // Only accept the bytes that passed the Linux shape check at build time.
    internal static LinuxRemoteViewers? Load()
    {
        try {
            var assembly = typeof(LinuxRemoteViewers).Assembly;
            using var stream = assembly.GetManifestResourceStream("remote-viewers.json");
            var hash = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(a => a.Key == "LinuxRemoteViewersSHA256").Value;
            return Read(stream, hash);
        } catch (Exception) {
            return null;
        }
    }

    internal static LinuxRemoteViewers? Read(Stream? stream, string? hash)
    {
        if (stream == null || string.IsNullOrWhiteSpace(hash)) return null;
        try {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), hash, StringComparison.OrdinalIgnoreCase))
                return null;
            using var doc = JsonDocument.Parse(bytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var result = new LinuxRemoteViewers();
            foreach (var product in doc.RootElement.EnumerateObject()) {
                var linux = product.Value.GetProperty("linux");
                foreach (var id in linux.GetProperty("appIds").EnumerateArray()) {
                    var value = id.GetString();
                    if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Contains('*')) return null;
                    result.appIds.Add(value);
                }
                foreach (var id in linux.GetProperty("classes").EnumerateArray()) {
                    var value = id.GetString();
                    if (string.IsNullOrWhiteSpace(value) || value != value.Trim() || value.Contains('*')) return null;
                    result.classes.Add(value);
                }
            }
            return result.appIds.Count + result.classes.Count > 0 ? result : null;
        } catch (Exception) {
            return null;
        }
    }
}

/// Maps Linux desktop facts onto PFlow.Core.Delivery.Decide (refusals 1 to 7 only).
/// AT-SPI is used only to spot a password field, a terminal, or a positively read-only box / open menu;
/// when AT-SPI or window info is missing or unsure, the take goes ahead.
public static class LinuxTargetGuard
{
    public const string GnomeInputSourceNotAddedRefusal =
        "Add pFlow Dictation in GNOME Settings -> Keyboard -> Input Sources and select it to dictate into apps. Your words are on your clipboard. Press Ctrl+V.";
    public const string GnomeInputSourceSwitchedAwayRefusal =
        "pFlow Dictation is not the active input source. Switch back to pFlow Dictation in the top bar to dictate into apps. Your words are on your clipboard. Press Ctrl+V.";
    public const string GnomeImeUnavailableRefusal =
        "pFlow Dictation is not connected to this app on GNOME Wayland. Your words are on your clipboard. Press Ctrl+V.";
    public const string OwnWindowRefusal =
        "Click in the app where the words should go, then dictate.";

    public static InsertionRoute FixedRoute(LinuxSessionKind session) => session switch {
        LinuxSessionKind.HyprlandWlroots => InsertionRoute.GuardedClipboardPaste,
        LinuxSessionKind.X11 => InsertionRoute.GuardedClipboardPaste,
        LinuxSessionKind.GnomeWayland => InsertionRoute.Ime,
        _ => InsertionRoute.CopyCardOnly,
    };

    internal static readonly LinuxRemoteViewers? Viewers = LinuxRemoteViewers.Load();
    public static bool ViewerListAvailable => Viewers != null && NoTypePlaces.ViewerListAvailable;

    internal static string? TerminalReason(ActiveWindowInfo? window, ImeFocusState? ime, TargetAccessibilitySnapshot? access) =>
        TerminalReason(window, ime, access, Viewers);

    internal static string? TerminalReason(ActiveWindowInfo? window, ImeFocusState? ime, TargetAccessibilitySnapshot? access, LinuxRemoteViewers? viewers)
    {
        if (viewers == null || !NoTypePlaces.ViewerListAvailable) return NoTypePlaces.Remote;
        if (viewers.Matches(window?.WindowClass) || viewers.Matches(window?.FocusedClass) || viewers.Matches(window?.Program) ||
            viewers.Matches(ime?.Program) || viewers.Matches(access?.AppName)) return NoTypePlaces.Remote;
        string? reason = NoTypePlaces.Refusal(window?.WindowClass ?? "", window?.FocusedClass ?? "",
            FirstNonEmpty(window?.Program, ime?.Program, access?.AppName), access?.ElementClass);
        if (reason != null) return reason;
        if (string.Equals(window?.Program, "com.mitchellh.ghostty", StringComparison.OrdinalIgnoreCase))
            return NoTypePlaces.Terminal;
        return ime is { IsTerminal: true } ||
            (access is { Available: true } && (access.IsTerminal || access.Role == AtSpiRoles.Terminal))
            ? NoTypePlaces.Terminal : null;
    }

    // Only a native terminal with a stable window identity and the standard paste shortcut.
    // A terminal role alone also matches embedded web terminals and remote viewers.
    internal static bool SupportsTerminalPaste(LinuxSessionKind session, ActiveWindowInfo? window) =>
        SupportsTerminalPaste(session, window, Viewers);

    internal static bool SupportsTerminalPaste(LinuxSessionKind session, ActiveWindowInfo? window, LinuxRemoteViewers? viewers)
    {
        if (viewers == null || !NoTypePlaces.ViewerListAvailable) return false;
        if (window is not { Pid: > 0, WindowId: > 0 } || FixedRoute(session) != InsertionRoute.GuardedClipboardPaste)
            return false;
        // Reject xterm and remote classes before allowing a native terminal paste.
        static bool Blocked(string name, LinuxRemoteViewers v) => v.Matches(name) || name.ToLowerInvariant() is "xterm" or "uxterm" ||
            NoTypePlaces.Refusal(name, "", "", null) == NoTypePlaces.Remote;
        if (Blocked(window.WindowClass, viewers) || Blocked(window.FocusedClass, viewers)) return false;
        return window.Program.ToLowerInvariant() switch {
            "foot" or "footclient" => session == LinuxSessionKind.HyprlandWlroots,
            "kitty" or "alacritty" or "ghostty" or "com.mitchellh.ghostty" => true,
            _ => false
        };
    }

    /// Key-down gate: refuse to start only for a password field or pFlow's own window.
    public static string? RefuseKeyDown(
        ActiveWindowInfo? window,
        ImeFocusState? ime,
        TargetAccessibilitySnapshot? a11y,
        int ownPid)
    {
        if (ime is { IsPassword: true } ||
            (a11y is { Available: true } && (a11y.IsPassword || a11y.Role == AtSpiRoles.PasswordText))) {
            return Delivery.PasswordStatus;
        }
        if (ownPid > 0 && ((window is { Pid: > 0 } && window.Pid == ownPid) ||
                           (a11y is { Available: true, SenderPid: > 0 } && a11y.SenderPid == ownPid))) {
            return OwnWindowRefusal;
        }
        return null;
    }

    public static DeliveryDecision EvaluatePasteTime(PasteCheckInput input) =>
        EvaluatePasteTime(input, Viewers);

    internal static DeliveryDecision EvaluatePasteTime(PasteCheckInput input, LinuxRemoteViewers? viewers)
    {
        string program = FirstNonEmpty(input.Window?.Program, input.Ime?.Program, input.Accessibility?.AppName);
        string? elementClass = input.Accessibility?.ElementClass;

        bool isPassword = input.Ime is { IsPassword: true } ||
            (input.Accessibility is { Available: true } a1 && (a1.IsPassword || a1.Role == AtSpiRoles.PasswordText));

        string? terminalReason = TerminalReason(input.Window, input.Ime, input.Accessibility, viewers);
        if (terminalReason != NoTypePlaces.Remote && input.KeyDown?.TerminalReason != null)
            terminalReason = input.KeyDown.TerminalReason;

        long keyDownApp = input.KeyDown?.AppId ?? 0;
        long? keyDownWindow = input.KeyDown?.WindowId;
        long frontApp = ResolveAppId(input.Window, input.Accessibility);
        long? frontWindow = ResolveWindowId(input.Window);

        if (input.KeyDown is { TerminalPaste: true } startTerm && !isPassword && terminalReason != NoTypePlaces.Remote) {
            if (!SupportsTerminalPaste(input.Session, input.Window, viewers) ||
                startTerm.AppId != frontApp || startTerm.WindowId != frontWindow ||
                !string.Equals(startTerm.AppName, program, StringComparison.OrdinalIgnoreCase))
                return new(false, DeliveryRefusal.FocusChanged, DeliveryCard.CopyOnly, "Focus changed. Your text is in History.", false);

            // Only bypass the top-level terminal rule. Keep the embedded web terminal veto.
            terminalReason = NoTypePlaces.Refusal("", "", "", elementClass);
        }

        // A return to the same window cannot undo an observed loss of the starting field.
        if (input.Session == LinuxSessionKind.HyprlandWlroots && !isPassword && terminalReason != NoTypePlaces.Remote &&
            input.KeyDown is { } origin &&
            (origin.WindowWatch?.Lost == true || origin.Field?.Lost == true ||
             (input.AtDispatch && origin.Field is { } field && input.Accessibility?.UnfocusedFields?.Contains(field) == true) ||
             (origin.StartingWindow != null && origin.WindowActivationGen != input.WindowActivationGen) ||
             (origin.StartingFcitxGeneration is long generation &&
              (input.Ime is not { Connected: true, Focused: true } || input.ImeFocusGen != generation))))
            return new(false, DeliveryRefusal.FocusChanged, DeliveryCard.CopyOnly, "Focus changed. Your text is in History.", false);

        // GNOME Shell reuses its IBus context across native windows. A PID,
        // a cached focus report and even matching caret coordinates can all
        // survive a switch. Only a fresh activation identifies the return.
        bool windowSwitchedMidTake = input.Session == LinuxSessionKind.GnomeWayland &&
            input.KeyDown != null && input.WindowActivationGen != input.KeyDown.WindowActivationGen;
        bool imeFocusMoved = input.Session == LinuxSessionKind.GnomeWayland &&
            input.KeyDown is { ImeTakeBegan: true, ImeFocusGen: > 0 } &&
            input.ImeFocusGen > 0 && input.ImeFocusGen != input.KeyDown.ImeFocusGen;
        bool confirmedReturn = input.KeyDown?.StartingWindow is { } start &&
            input.Accessibility?.Activation is { } current &&
            current.Sender == start.Sender && current.Path == start.Path &&
            current.Order > start.Order && (!imeFocusMoved ||
                (input.LastFocusLoss > 0 && current.Order > input.LastFocusLoss)) &&
            keyDownApp > 0 && frontApp == keyDownApp;

        // Unknown / unreadable front app counts as fine when focus did not move during the take,
        // EXCEPT on Hyprland where a real window at key-down followed by no active window at paste time
        // means the user switched to an empty workspace or bare desktop.
        bool hyprEmptyWorkspace = input.Session == LinuxSessionKind.HyprlandWlroots &&
            input.KeyDown is { AppId: > 0, WindowId: > 0 } &&
            input.Window == null;
        if (hyprEmptyWorkspace) {
            frontApp = keyDownApp + 1;
        } else if (keyDownApp == 0 || frontApp == 0) {
            frontApp = keyDownApp;
        }

        if (input.Session == LinuxSessionKind.GnomeWayland &&
            (input.ImeTakeLost || ((windowSwitchedMidTake || imeFocusMoved) && !confirmedReturn))) {
            keyDownApp = keyDownApp != 0 ? keyDownApp : 1;
            frontApp = keyDownApp + 1;
        }

        bool? fieldEditable = input.Accessibility is { Available: true, ReadOnly: true } ? false : null;
        bool menuOpen = input.Accessibility is { Available: true, IsMenu: true };

        bool gnomeKeysBlocked = false;
        string? gnomeBlockedStatus = null;
        if (input.Session == LinuxSessionKind.GnomeWayland) {
            if (input.GnomeInputSource is { Available: true } gs) {
                if (!gs.IsAdded) {
                    gnomeKeysBlocked = true;
                    gnomeBlockedStatus = GnomeInputSourceNotAddedRefusal;
                } else if (!gs.IsActive) {
                    gnomeKeysBlocked = true;
                    gnomeBlockedStatus = GnomeInputSourceSwitchedAwayRefusal;
                }
            }
            if (!gnomeKeysBlocked && !input.ImeTakeLost &&
                (input.Ime is not { Connected: true, Focused: true } || input.KeyDown is { ImeTakeBegan: false })) {
                gnomeKeysBlocked = true;
                gnomeBlockedStatus = GnomeImeUnavailableRefusal;
            }
        }

        var facts = new DeliveryFacts(
            KeyDownApp: keyDownApp,
            KeyDownWindow: keyDownWindow,
            FrontApp: frontApp,
            FrontWindow: frontWindow,
            Password: isPassword,
            TerminalOrRemoteReason: terminalReason,
            Elevated: false,
            AccessibilityOff: gnomeKeysBlocked,
            KeysStillHeld: input.KeysStillHeld,
            ClipboardUnavailable: input.ClipboardUnavailable,
            Composing: input.Composing,
            FieldEditable: fieldEditable,
            MenuOpen: menuOpen);

        var decision = Delivery.Decide(facts);
        if (!decision.ShouldSend &&
            decision.Refusal == DeliveryRefusal.KeysBlocked &&
            gnomeBlockedStatus != null &&
            !input.KeysStillHeld) {
            if (input.KeyDown?.ReplacementTimedOut == true && input.Ime?.Connected != true)
                return decision with { Status = "To put your words in the app again, sign out and back in once." };
            bool canClip = !input.ClipboardUnavailable;
            string status = canClip
                ? gnomeBlockedStatus
                : gnomeBlockedStatus.Replace("Your words are on your clipboard. Press Ctrl+V.", "Your text is in History.");
            return decision with { Status = status };
        }

        if (decision.ShouldSend && FixedRoute(input.Session) == InsertionRoute.CopyCardOnly) {
            bool canClip = !input.ClipboardUnavailable;
            return new DeliveryDecision(
                false,
                DeliveryRefusal.KeysBlocked,
                canClip ? DeliveryCard.ClipboardPaste : DeliveryCard.CopyOnly,
                canClip ? "This desktop session cannot receive pasted dictation. Press Ctrl+V." : "This desktop session cannot receive pasted dictation. Your text is in History.",
                PutWordsOnClipboard: canClip);
        }

        return decision;
    }

    public static long ResolveAppId(ActiveWindowInfo? window, TargetAccessibilitySnapshot? a11y)
    {
        if (window is { Pid: > 0 }) return window.Pid;
        if (a11y is { Available: true, SenderPid: > 0 }) return a11y.SenderPid;
        string name = FirstNonEmpty(window?.Program, window?.WindowClass, a11y?.AppName);
        if (name.Length == 0) return 0;
        return StablePositiveHash(name);
    }

    public static long? ResolveWindowId(ActiveWindowInfo? window) =>
        window is { WindowId: > 0 } ? window.WindowId : null;

    public static long SpacingWindowKeyFromCapture(KeyDownCapture? capture)
    {
        if (capture == null) return 0;
        if (capture.WindowId is > 0) return capture.WindowId.Value;
        if (capture.AppId > 0) return capture.AppId;
        if (capture.ImeFocusGen > 0) return capture.ImeFocusGen;
        return 0;
    }

    public static long SpacingWindowKey(
        ActiveWindowInfo? window,
        TargetAccessibilitySnapshot? a11y,
        long imeFocusGen,
        KeyDownCapture? fallbackCapture = null)
    {
        if (window is { WindowId: > 0 }) return window.WindowId;
        long appId = ResolveAppId(window, a11y);
        if (appId > 0) return appId;
        if (fallbackCapture is { WindowId: > 0 }) return fallbackCapture.WindowId.Value;
        if (fallbackCapture is { AppId: > 0 }) return fallbackCapture.AppId;
        if (imeFocusGen > 0) return imeFocusGen;
        return 0;
    }

    static long StablePositiveHash(string value)
    {
        unchecked {
            ulong h = 14695981039346656037UL;
            foreach (char c in value) {
                h ^= char.ToLowerInvariant(c);
                h *= 1099511628211UL;
            }
            long id = (long)(h & 0x7FFF_FFFF_FFFF_FFFFUL);
            return id > 0 ? id : 1;
        }
    }

    static string FirstNonEmpty(params string?[] values)
    {
        foreach (string? v in values) {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return "";
    }
}
