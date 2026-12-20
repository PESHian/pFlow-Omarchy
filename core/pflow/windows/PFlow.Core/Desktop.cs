namespace PFlow.Core;

/// The card shown when a finished take could not go into the app: the words,
/// a plain line saying why, a Copy button. Nothing here touches the clipboard;
/// the words are also in History. Pure text rules, so a test can read them.
public static class InsertionPrompt
{
    public const string Title = "pFlow couldn't type this";
    public const string Hint = "Copy it, or select the words and press Ctrl+C.";
    public const string Copy = "Copy", Copied = "Copied";

    /// The sentences every refusal ends with. They say where the words are,
    /// which the card itself now shows, so the reason line drops them.
    static readonly string[] Trailers = [
        "Your text is in History.", "Open History to copy your dictation.", "Your words are in History.",
        "Click where you want it and press Ctrl+V.", "Press Ctrl+V.", "Your words are on your clipboard."
    ];

    /// Plain words for each known outcome; the status strings themselves stay
    /// as they are in History and the log.
    static readonly (string Status, string Plain)[] PlainReasons = [
        ("Focus changed.", "You switched to another window before pFlow could paste."),
        ("This field is no longer editable.", "That box stopped taking text before pFlow could paste."),
        ("Saved to History.", "pFlow can't type into that kind of box."),
        ("Couldn't reach that box.", "That box did not let pFlow in."),
        ("Dictation is off in password fields.", "pFlow never types into a password box."),
        ("Insertion could not be confirmed;", "pFlow could not check that the words went in. Look at the box before you paste."),
        ("Release the shortcut keys first.", "The shortcut keys were still held down, so pFlow did not paste."),
        ("The clipboard changed before insertion.", "The clipboard changed while pFlow was about to paste."),
        ("The text selection could not be checked.", "pFlow could not tell what was selected in that box."),
        ("Clipboard restore was blocked.", "The words went in, but your old clipboard could not be put back."),
        ("Kept in History. Recognition stopped before it finished, so nothing was typed.", "Recognition stopped before it finished, so nothing was typed."),
        ("Click in the app where the words should go", "The cursor was in pFlow's own window. Click where the words should go, then dictate."),
        ("The clipboard is busy.", "Another app was holding the clipboard, so pFlow did not paste."),
    ];

    /// Outcomes where the words were sent into the app: inserted and checked,
    /// typed or pasted without a check, or pasted but not confirmed. The words are most
    /// likely there, so a card offering them again would have the person put
    /// them in twice.
    static readonly string[] WentIn = ["Inserted", "Typed into the app", "Pasted into the app", "Insertion could not be confirmed", "Clipboard restore was blocked"];

    /// True when a take's outcome needs the card: nothing was sent into the app.
    public static bool Needed(string status, bool typedLive) =>
        !typedLive && !WentIn.Any(x => status.StartsWith(x, StringComparison.Ordinal));

    /// The card's words and reason for an outcome, or null when no card is due. The
    /// one place that decides; every path that ends a take goes through it.
    public static (string Text, string Reason)? Offer(string text, string status, bool typedLive) =>
        Needed(status, typedLive) && !string.IsNullOrWhiteSpace(text) ? (text, status) : null;

    /// The plain line under the title: known outcomes in plain words, anything
    /// else without its trailing instructions.
    public static string Reason(string status)
    {
        string line = status.Trim();
        foreach (var (known, plain) in PlainReasons)
            if (line.StartsWith(known, StringComparison.Ordinal)) return plain;
        bool trimmed;
        do {
            trimmed = false;
            foreach (string trailer in Trailers) {
                if (line.EndsWith(trailer, StringComparison.Ordinal)) {
                    line = line[..^trailer.Length].TrimEnd();
                    trimmed = true;
                }
            }
        } while (trimmed);
        return line.Length == 0 ? "The words could not go into that box." : line;
    }

    public static (string Title, string Reason, string Hint) CardLines(string status, DeliveryCard card, bool terminal = false) => card switch {
        _ when terminal => ("Not put in", status, status.EndsWith(" in History.", StringComparison.Ordinal) ? "" : "Saved in History"),
        DeliveryCard.ClipboardPaste => ("Words on clipboard", Reason(status), Delivery.PressPaste),
        DeliveryCard.ClickAndPaste => ("Words on clipboard", Reason(status), Delivery.ClickAndPaste),
        _ => (Title, Reason(status), Hint)
    };
}

/// When the words card hides on its own behind a full-screen app. Full screen
/// means the window covers its monitor exactly and has no caption and no thick
/// frame. A maximized window is not full screen: it keeps its caption and
/// frame, and with an auto-hiding taskbar its rect is the monitor plus the
/// frame, never the monitor exactly. (The shell's own "busy" state is not
/// used: on the test VM it reports busy behind a plain maximized window.) The
/// card is never hidden before the person could read it.
public static class CardAutoHide
{
    public const int MinimumShownSeconds = 10;
    public static bool FullScreen(bool coversMonitorExactly, bool hasCaptionOrThickFrame) => coversMonitorExactly && !hasCaptionOrThickFrame;
    public static bool Hide(bool fullScreen, double shownSeconds) => fullScreen && shownSeconds >= MinimumShownSeconds;
}

/// The one short notice at a fresh start: where pFlow is and how to dictate.
public static class StartNotice
{
    public const string Title = "pFlow is running";
    public const string Settings = "Settings";
    public static string Body(string activationKey) =>
        $"Find it in the tray, near the clock. Hold {activationKey} and speak; let go to put the words in.";
}

/// pFlow's row under Settings > Apps > Installed apps, for the signed-in
/// account only (HKCU). Pure values; the app writes them to the registry when
/// it runs from the install folder, so Setup and the in-app updater both keep
/// the version current by starting the installed copy.
public static class UninstallEntry
{
    /// The installed release's row and name (AppIdentity.Release); pFlow Dev never writes one.
    public static readonly string KeyPath = AppIdentity.Release.UninstallKey!, DisplayName = AppIdentity.Release.DisplayName;
    public const string Publisher = "Pesh", UninstallSwitch = "--uninstall";

    public static IReadOnlyDictionary<string, object> Values(string executable, string installRoot, Version version, long installedBytes, DateTimeOffset installed) => new Dictionary<string, object> {
        ["DisplayName"] = DisplayName,
        ["Publisher"] = Publisher,
        ["DisplayVersion"] = $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}",
        ["DisplayIcon"] = executable + ",0",
        ["InstallLocation"] = installRoot,
        ["InstallDate"] = installed.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
        ["UninstallString"] = "\"" + executable + "\" " + UninstallSwitch,
        ["QuietUninstallString"] = "\"" + executable + "\" " + UninstallSwitch + " --quiet",
        // REG_DWORD, in KB, as Installed apps expects.
        ["EstimatedSize"] = (int)Math.Min(int.MaxValue, (installedBytes + 1023) / 1024),
        ["NoModify"] = 1, ["NoRepair"] = 1,
    };

    /// Folders in Programs that belong to pFlow: the install, a staged install,
    /// and the previous/failed copies the installer keeps beside it.
    public static bool OwnsFolder(string name)
    {
        string folder = AppIdentity.Release.InstallFolder!;
        return name.Equals(folder, StringComparison.OrdinalIgnoreCase) || IsStaging(name)
            || IsPrevious(name) || IsRemoving(name) || Numbered(name, ".failed-");
    }

    public static bool IsRollback(string name) => name.Equals(AppIdentity.Release.InstallFolder + ".rollback", StringComparison.OrdinalIgnoreCase) || Numbered(name, ".rollback-");
    public static bool IsStaging(string name) => name.Equals(AppIdentity.Release.InstallFolder + ".new", StringComparison.OrdinalIgnoreCase) || Numbered(name, ".new-");
    public static bool IsPrevious(string name) => Numbered(name, ".previous-");
    public static bool IsRemoving(string name) => Numbered(name, ".removing-");

    static bool Numbered(string name, string suffix)
    {
        string prefix = AppIdentity.Release.InstallFolder + suffix;
        return name.Length == prefix.Length + 32 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);
    }

    public const string ConfirmQuestion = "Remove pFlow from this PC?";
    public const string KeepDataQuestion = "Keep your settings, History and downloaded listeners for a later install?\n\nYes keeps them on this PC. No deletes them.";
    public const string Done = "pFlow was removed.";
    /// A running copy that will not quit (it may be finishing a dictation or putting the clipboard back) is never ended by force.
    public const string CannotQuit = "pFlow is still busy, so nothing was removed. Quit pFlow from its tray icon, then run the uninstall again.";
    public const string CannotInspect = "A running pFlow could not be checked (it may be running as administrator), so nothing was removed. Quit it, then run the uninstall again.";
    /// Only copies running from the folder being removed are asked to quit; another pFlow elsewhere is left alone.
    public static bool RunsFrom(string? processPath, string installRoot) => processPath != null && InstalledCopies.Inside(processPath, installRoot);
}
