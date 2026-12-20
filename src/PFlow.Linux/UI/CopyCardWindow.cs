using PFlow.Linux.Insertion;
using PFlow.Core;

namespace PFlow.Linux.UI;

/// Floating card shown whenever a finished take could not be delivered into the app.
/// - wlroots/Hyprland: gtk4-layer-shell non-focusing overlay.
/// - X11 and GNOME Wayland (with XWayland): X11OverrideOverlayWindow (never takes focus).
/// - GNOME Wayland with XWayland off (no X display): sends an org.freedesktop.Notifications
///   desktop notification saying words were kept with one action; tapping it opens a focusable
///   GTK4 card window whose Copy button puts the words on the clipboard.
/// Closes on Copy, on the next take, or after 3 minutes.
public sealed class CopyCardWindow : IDisposable
{
    public const int CardWidth = 400;
    public const int X11CardHeight = 224;
    public const int BottomMarginPx = 62;
    public static readonly TimeSpan AutoExpireAfter = TimeSpan.FromMinutes(3);

    const int CloseBtnX = CardWidth - 34;
    const int CloseBtnY = 10;
    const int CloseBtnSize = 24;
    const int CopyBtnX = 16;
    const int CopyBtnY = X11CardHeight - 40;
    const int CopyBtnW = 112;
    const int CopyBtnH = 28;

    readonly Gtk.Application? gtkApp;
    readonly string? peshMarkPath;
    readonly bool useGtkUi;
    readonly X11OverrideOverlayWindow? x11Overlay;
    readonly Func<string, bool>? x11ShowOverride;
    readonly Action<string, string, string, string, string?>? requestedCardShowOverride;
    readonly Action? requestedCardHideOverride;
    readonly Func<string, Task<bool>> copyToClipboard;
    readonly Func<string, Task<bool>> copyFocusedToClipboard;
    readonly ICopyCardNotifier? notifier;
    readonly TroubleshootingLog? log;
    readonly object stateSync = new();

    Gtk.Window? window;
    Gtk.Label? titleLabel;
    Gtk.Label? reasonLabel;
    Gtk.TextBuffer? wordsBuffer;
    Gtk.Label? hintLabel;
    Gtk.Button? copyButton;

    string currentText = "";
    string cardTitleText = InsertionPrompt.Title;
    string cardReasonText = "";
    string cardHintText = InsertionPrompt.Hint;
    string? afterCopy;
    string copyButtonText = InsertionPrompt.Copy;
    bool usingFocusedGtkCard;
    bool requestedCardVisible;
    bool notificationActive;
    Timer? expiryTimer;
    uint copiedResetTimerId;
    bool disposed;

    public bool IsVisible =>
        x11Overlay != null
            ? (x11Overlay.IsVisible || (window?.GetVisible() ?? false))
            : (x11ShowOverride != null
                ? requestedCardVisible
                : (window?.GetVisible() ?? false));

    public bool HasActiveNotification { get { lock (stateSync) return notificationActive; } }
    internal bool ExpiryTimerScheduled { get { lock (stateSync) return expiryTimer != null; } }

    public CopyCardWindow(
        Gtk.Application app,
        Func<string, Task<bool>> copyToClipboard,
        Func<string, Task<bool>>? copyFocusedToClipboard = null,
        ICopyCardNotifier? notifier = null,
        string? peshMarkPath = null,
        TroubleshootingLog? log = null)
    {
        gtkApp = app;
        this.peshMarkPath = peshMarkPath;
        this.copyToClipboard = copyToClipboard;
        this.copyFocusedToClipboard = copyFocusedToClipboard ?? copyToClipboard;
        this.notifier = notifier;
        this.log = log;
        useGtkUi = true;

        if (this.notifier != null) {
            this.notifier.OpenCardRequested += OnNotificationOpenRequested;
            this.notifier.NotificationClosed += OnNotificationClosed;
        }

        if (!GtkLayerShell.IsSupported()) {
            x11Overlay = new X11OverrideOverlayWindow(
                InsertionPrompt.Title,
                CardWidth,
                X11CardHeight,
                BottomMarginPx,
                acceptClicks: true,
                drawCallback: DrawX11Card,
                clickCallback: OnX11Click);
            return;
        }

        BuildGtkWindow(layerShellOverlay: true);
    }

    /// Headless-testable constructor exercising the exact X11-overlay -> desktop-notification -> on-demand card flow.
    internal CopyCardWindow(
        Func<string, bool> tryShowX11Overlay,
        Action<string, string, string, string, string?> showRequestedGtkCard,
        Action hideRequestedGtkCard,
        Func<string, Task<bool>> copyToClipboard,
        Func<string, Task<bool>> copyFocusedToClipboard,
        ICopyCardNotifier? notifier = null,
        TroubleshootingLog? log = null)
    {
        x11ShowOverride = tryShowX11Overlay;
        requestedCardShowOverride = showRequestedGtkCard;
        requestedCardHideOverride = hideRequestedGtkCard;
        this.copyToClipboard = copyToClipboard;
        this.copyFocusedToClipboard = copyFocusedToClipboard;
        this.notifier = notifier;
        this.log = log;
        useGtkUi = false;

        if (this.notifier != null) {
            this.notifier.OpenCardRequested += OnNotificationOpenRequested;
            this.notifier.NotificationClosed += OnNotificationClosed;
        }
    }

    FailedRecordings? failures;
    RetryCard? retry;
    Gtk.Button? closeButton, deleteButton;
    Gtk.ScrolledWindow? scroll;
    bool layerSurface;
    long generation;
    internal string ButtonLabel => copyButtonText;
    internal string? CopyName => retry?.Words != null || afterCopy != null ? "Copy the finished text" : null;
    internal RetryCard? DisplayedRetry => retry;

    internal void Bind(FailedRecordings queue)
    {
        failures = queue;
        queue.Changed += QueueChanged;
        QueueChanged();
    }

    void QueueChanged() => DispatchUi(() => _ = RefreshAsync());

    async Task RefreshAsync()
    {
        if (disposed || (retry == null && currentText.Length != 0)) return;
        var next = failures?.Current;
        if (next == null) {
            if (retry != null) Dismiss();
            return;
        }
        if (next.Version == retry?.Version) return;
        StopTimers();
        long ticket = ++generation;
        afterCopy = null;
        retry = next;
        currentText = next.Words ?? "";
        cardTitleText = next.Title;
        cardReasonText = next.Detail;
        cardHintText = "";
        copyButtonText = next.Words == null ? "Try again" : "Copy";
        usingFocusedGtkCard = false;
        if (x11Overlay != null) {
            x11Overlay.SetTitle(next.Title);
            if (x11Overlay.Reveal()) { x11Overlay.RequestRedraw(); return; }
        } else if (x11ShowOverride?.Invoke(next.Title) == true) return;
        else if (layerSurface && window != null) {
            PopulateGtkWindow(next.Title, next.Detail, currentText, next.Notice);
            window.SetVisible(true);
            return;
        }
        if (notifier == null) return;
        // An unfocused Wayland client cannot own the clipboard on GNOME. Only
        // finished words get the existing, user-initiated "Show words" action.
        bool shown;
        if (next.Words != null) {
            shown = await notifier.NotifyKeptWordsAsync(next.Title, next.Detail);
        } else {
            var actions = new Dictionary<string, Action>();
            if (next.NoticeOnly) actions["Close"] = () => failures?.CloseResult(next.Version);
            if (next.CanTry) actions["Try again"] = () => PressRetry(next.Version);
            if (next.CanTry || next.Busy) actions["Delete recording"] = () => PressDelete(next.Version);
            shown = await notifier.NotifyActionsAsync(next.Title, (next.Detail + " " + next.Notice).Trim(), actions);
        }
        if (ticket == generation) notificationActive = shown;
        else if (shown && retry == null && currentText.Length == 0) await notifier.CloseAsync();
    }

    internal void PressRetry(long id) => _ = failures?.TryAsync(id);
    internal void PressDelete(long id) => failures?.Delete(id);
    void Primary()
    {
        if (retry is { Words: null } failure) PressRetry(failure.Version);
        else _ = CopyWordsAsync();
    }

    internal void Close()
    {
        if (retry is { CanClose: false }) return;
        var closing = retry;
        Dismiss();
        if (closing != null) failures?.CloseResult(closing.Version);
        QueueChanged();
    }

    internal static (string Title, string Reason, string Hint) CardLines(string status, DeliveryCard card,
        bool terminal = false, bool saved = true)
    {
        if (status.StartsWith("Focus changed.", StringComparison.Ordinal))
            return (terminal ? "Not put in" : InsertionPrompt.Title, "Focus changed.", saved ? "Saved in History" : "Kept until pFlow quits (History can't be saved now)");
        if (status is Insertion.GuardedPasteInserter.NoKeyboard or Insertion.GuardedPasteInserter.KeyboardLost) {
            string title = status == Insertion.GuardedPasteInserter.NoKeyboard ? InsertionPrompt.Title : LinuxHistoryFormatting.CheckTheField;
            string detail = status == Insertion.GuardedPasteInserter.KeyboardLost ? Insertion.GuardedPasteInserter.AmbiguousTerminalSend : status;
            return (title, detail, saved ? "Saved in History" : "Kept until pFlow quits (History can't be saved now)");
        }
        if (terminal) {
            if (!saved) {
                string reason = status == Delivery.PasswordStatus ? "Dictation is off in password fields." :
                    status.StartsWith("Focus changed.", StringComparison.Ordinal) ? "Focus changed." : InsertionPrompt.Reason(status);
                return ("Not put in", reason, "Kept until pFlow quits (History can't be saved now)");
            }
            return InsertionPrompt.CardLines(status, card, terminal: true);
        }
        status = Insertion.LinuxInsertionCoordinator.PasteStatus(status, null);
        var lines = InsertionPrompt.CardLines(status.Replace("Ctrl+Shift+V", "Ctrl+V"), card);
        if (status.Contains("Ctrl+Shift+V")) lines.Hint = lines.Hint.Replace("Ctrl+V", "Ctrl+Shift+V");
        return lines;
    }

    public void ShowWords(string text, string status, DeliveryCard card = DeliveryCard.CopyOnly,
        string? terminalHint = null, bool saved = true) =>
        _ = ShowWordsAsync(text, status, card, terminalHint, saved);

    /// Shows the refusal card without taking focus. On sessions without layer-shell or X11 (GNOME with
    /// XWayland off), sends a desktop notification with one action that opens a focusable card on tap.
    /// Returns true if a card or notification was shown; false if nothing could be shown.
    public async Task<bool> ShowWordsAsync(string text, string status, DeliveryCard card = DeliveryCard.CopyOnly,
        string? terminalHint = null, bool saved = true)
    {
        if (disposed) return false;
        StopTimers();
        generation++;
        retry = null;
        afterCopy = terminalHint;
        var (cardTitle, cardReason, cardHint) = CardLines(status, card, terminalHint != null, saved);
        lock (stateSync) {
            currentText = text;
            cardTitleText = cardTitle;
            cardReasonText = cardReason;
            cardHintText = cardHint;
            copyButtonText = InsertionPrompt.Copy;
            usingFocusedGtkCard = false;
            notificationActive = false;
        }

        bool shown = false;
        if (x11Overlay != null) {
            x11Overlay.SetTitle(cardTitle);
            shown = x11Overlay.Reveal();
            if (shown) {
                if (notifier != null) _ = notifier.CloseAsync();
                HideGtkCardIfOpen();
            }
        } else if (x11ShowOverride != null) {
            shown = x11ShowOverride(cardTitle);
            if (shown) {
                if (notifier != null) _ = notifier.CloseAsync();
                HideGtkCardIfOpen();
            }
        } else if (layerSurface && window != null) {
            PopulateGtkWindow(cardTitle, cardReason, text, cardHint);
            window.SetVisible(true);
            shown = true;
        }

        if (!shown) {
            // No non-focusing overlay is available (GNOME with XWayland disabled): never steal focus
            // unasked; notify via org.freedesktop.Notifications with one tap to open the card.
            string body = status.StartsWith("Couldn't save to History.") ? status : BuildNotificationBody(cardReason);
            if (notifier != null) {
                shown = await notifier.NotifyKeptWordsAsync(cardTitle, body);
            }
            lock (stateSync) notificationActive = shown;
            log?.Append(shown ? "copy card notification sent" : "copy card notification unavailable");
        }

        if (shown && !HasActiveNotification) {
            ScheduleExpiryTimer();
        }
        return shown;
    }

    public async Task<bool> CopyWordsAsync()
    {
        long ticket = generation;
        string text;
        bool focusedCard;
        lock (stateSync) {
            text = currentText;
            focusedCard = usingFocusedGtkCard;
        }
        if (string.IsNullOrEmpty(text)) return false;

        bool ok = false;
        try {
            ok = await (focusedCard ? copyFocusedToClipboard(text) : copyToClipboard(text));
        } catch {
            ok = false;
        }
        if (ok) {
            DispatchUi(() => {
                if (ticket != generation) return;
                if (retry is { Words: not null, UnsavedLive: false } result) {
                    lock (stateSync) {
                        copyButtonText = InsertionPrompt.Copied;
                        cardReasonText = result.Detail;
                    }
                    SetCopyLabel(copyButtonText);
                    reasonLabel?.SetLabel(cardReasonText);
                    x11Overlay?.RequestRedraw();
                    return;
                }
                if (afterCopy == null) { Close(); return; }
                lock (stateSync) {
                    copyButtonText = InsertionPrompt.Copied;
                    if (afterCopy.Length != 0) cardHintText = afterCopy;
                }
                SetCopyLabel(copyButtonText);
                hintLabel?.SetLabel(cardHintText);
                ScheduleExpiryTimer();
                x11Overlay?.RequestRedraw();
            });
            return true;
        }

        DispatchUi(() => {
            if (disposed || generation != ticket) return;
            if (retry != null) {
                cardReasonText = "Couldn't copy your words. Try again.";
                copyButtonText = InsertionPrompt.Copy;
                SetCopyLabel(copyButtonText);
                reasonLabel?.SetLabel(cardReasonText);
                x11Overlay?.RequestRedraw();
                return;
            }
            lock (stateSync) copyButtonText = "Could not copy";
            if (x11Overlay != null && x11Overlay.IsVisible) {
                x11Overlay.RequestRedraw();
            } else {
                copyButton?.SetLabel("Could not copy");
            }
            if (!useGtkUi) return;
            if (copiedResetTimerId != 0) {
                GLib.Functions.SourceRemove(copiedResetTimerId);
            }
            copiedResetTimerId = GLib.Functions.TimeoutAdd(0, 1800, () => {
                copiedResetTimerId = 0;
                if (!disposed) {
                    lock (stateSync) copyButtonText = InsertionPrompt.Copy;
                    if (x11Overlay != null && x11Overlay.IsVisible) x11Overlay.RequestRedraw();
                    else copyButton?.SetLabel(InsertionPrompt.Copy);
                }
                return false;
            });
        });
        return false;
    }

    public void Dismiss()
    {
        generation++;
        retry = null;
        StopTimers();
        bool hadNotification;
        lock (stateSync) {
            currentText = "";
            cardReasonText = "";
            usingFocusedGtkCard = false;
            hadNotification = notificationActive;
            notificationActive = false;
        }
        if (hadNotification && notifier != null) {
            _ = notifier.CloseAsync();
        }
        if (x11Overlay != null) {
            x11Overlay.Conceal();
        }
        HideGtkCardIfOpen();
    }

    void OnNotificationClosed()
    {
        long ticket = generation;
        DispatchUi(() => {
            if (disposed || generation != ticket) return;
            bool dropWords;
            lock (stateSync) {
                // Only drop kept words if the notification was still the active surface (not if
                // tapping it already opened the focused GTK card).
                dropWords = notificationActive && !usingFocusedGtkCard;
                if (dropWords) {
                    currentText = "";
                    cardReasonText = "";
                    notificationActive = false;
                }
            }
            if (dropWords) {
                StopTimers();
                if (retry is { NoticeOnly: true }) Close();
                else if (retry == null) QueueChanged();
            }
        });
    }

    void OnNotificationOpenRequested(string? activationToken)
    {
        long ticket = generation;
        DispatchUi(() => {
            if (disposed || generation != ticket) return;
            string title, reason, words, hint;
            lock (stateSync) {
                if (retry is { Words: null } || string.IsNullOrEmpty(currentText)) return;
                title = cardTitleText;
                reason = cardReasonText;
                words = currentText;
                hint = cardHintText;
                usingFocusedGtkCard = true;
                notificationActive = false;
            }
            if (notifier != null) {
                _ = notifier.CloseAsync();
            }

            if (requestedCardShowOverride != null) {
                requestedCardVisible = true;
                requestedCardShowOverride(title, reason, words, hint, activationToken);
                return;
            }

            if (window == null && gtkApp != null) {
                BuildGtkWindow(layerShellOverlay: false);
            }
            if (window != null) {
                PopulateGtkWindow(title, reason, words, hint);
                if (!string.IsNullOrWhiteSpace(activationToken)) {
                    window.SetStartupId(activationToken);
                }
                window.Present();
            }
        });
    }

    internal static (bool Focusable, int KeyboardMode) InputPolicy(bool layerShellOverlay) =>
        (!layerShellOverlay, GtkLayerShell.KeyboardModeNone);

    void BuildGtkWindow(bool layerShellOverlay)
    {
        if (gtkApp == null) return;
        layerSurface = layerShellOverlay;
        window = Gtk.Window.New();
        window.SetApplication(gtkApp);
        window.SetTitle(InsertionPrompt.Title);
        window.SetDecorated(!layerShellOverlay);
        window.SetResizable(false);
        var input = InputPolicy(layerShellOverlay);
        window.SetFocusable(input.Focusable);
        window.SetCanFocus(input.Focusable);
        window.SetHideOnClose(true);
        window.OnCloseRequest += (_, _) => { Close(); return true; };
        window.SetDefaultSize(CardWidth, -1);
        if (layerShellOverlay) {
            window.AddCssClass("pflow-transparent-surface");
            // KEYBOARD_MODE_NONE on layer-shell: never takes keyboard focus while still receiving pointer clicks on Copy/Close.
            GtkLayerShell.ConfigureOverlay(
                window.Handle.DangerousGetHandle(),
                "pflow-copy-card",
                BottomMarginPx,
                input.KeyboardMode);
        }

        var keyCtrl = Gtk.EventControllerKey.New();
        keyCtrl.OnKeyPressed += (_, args) => {
            if (args.Keyval == 0xff1b) { // GDK_KEY_Escape
                Close();
                return true;
            }
            return false;
        };
        window.AddController(keyCtrl);

        var card = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        card.AddCssClass("pflow-floating-card");
        card.SetSizeRequest(CardWidth, -1);

        var header = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        if (!string.IsNullOrEmpty(peshMarkPath) && File.Exists(peshMarkPath)) {
            var mark = Gtk.Image.NewFromFile(peshMarkPath);
            mark.SetPixelSize(16);
            mark.SetValign(Gtk.Align.Center);
            header.Append(mark);
        }

        titleLabel = Gtk.Label.New(InsertionPrompt.Title);
        titleLabel.AddCssClass("pflow-title");
        titleLabel.SetXalign(0);
        titleLabel.SetHexpand(true);
        header.Append(titleLabel);

        var closeBtn = closeButton = Gtk.Button.NewWithLabel("×");
        closeBtn.SetTooltipText("Close");
        closeBtn.AddCssClass("pflow-close-btn");
        closeBtn.OnClicked += (_, _) => Close();
        header.Append(closeBtn);

        var rule = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        rule.AddCssClass("pflow-rule");

        reasonLabel = Gtk.Label.New("");
        reasonLabel.AddCssClass("pflow-muted");
        reasonLabel.SetWrap(true);
        reasonLabel.SetXalign(0);

        wordsBuffer = Gtk.TextBuffer.New(null);
        var wordsView = Gtk.TextView.NewWithBuffer(wordsBuffer);
        wordsView.SetEditable(false);
        wordsView.SetCursorVisible(false);
        wordsView.SetWrapMode(Gtk.WrapMode.WordChar);
        wordsView.AddCssClass("pflow-copy-words");

        var wordsScroll = scroll = Gtk.ScrolledWindow.New();
        wordsScroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        wordsScroll.SetMinContentHeight(56);
        wordsScroll.SetMaxContentHeight(156);
        wordsScroll.SetPropagateNaturalHeight(true);
        wordsScroll.SetChild(wordsView);

        hintLabel = Gtk.Label.New(InsertionPrompt.Hint);
        hintLabel.AddCssClass("pflow-small-muted");
        hintLabel.SetWrap(true);
        hintLabel.SetXalign(0);

        var buttons = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        copyButton = Gtk.Button.NewWithLabel(InsertionPrompt.Copy);
        copyButton.AddCssClass("pflow-accent-btn");
        copyButton.OnClicked += (_, _) => Primary();

        buttons.Append(copyButton);
        deleteButton = Gtk.Button.NewWithLabel("Delete recording");
        deleteButton.OnClicked += (_, _) => { if (retry != null) PressDelete(retry.Version); };
        buttons.Append(deleteButton);

        card.Append(header);
        card.Append(rule);
        card.Append(reasonLabel);
        card.Append(wordsScroll);
        card.Append(hintLabel);
        card.Append(buttons);

        window.SetChild(card);
    }

    void PopulateGtkWindow(string title, string reason, string words, string hint)
    {
        window?.SetTitle(title);
        titleLabel?.SetLabel(title);
        reasonLabel?.SetLabel(reason);
        wordsBuffer?.SetText(words, -1);
        hintLabel?.SetLabel(hint);
        bool failure = retry is { Words: null };
        if (layerSurface && window != null)
            GtkLayerShell.SetCardLayer(window.Handle.DangerousGetHandle(), retry != null);
        closeButton?.SetVisible(retry?.CanClose ?? true);
        scroll?.SetVisible(!failure);
        deleteButton?.SetVisible(failure && (retry!.CanTry || retry.Busy));
        copyButton?.SetVisible(!failure || retry!.CanTry || retry.Busy);
        copyButton?.SetSensitive(!failure || retry!.CanTry);
        SetCopyLabel(failure ? "Try again" : InsertionPrompt.Copy);
    }

    void SetCopyLabel(string caption)
    {
        if (copyButton == null) return;
        copyButton.SetLabel(caption);
        copyButton.SetTooltipText(CopyName);
        if (CopyName is { } label) {
            // GTK otherwise gives the visible child label precedence over the accessible name.
            copyButton.ResetRelation(Gtk.AccessibleRelation.LabelledBy);
            var property = Gtk.AccessibleProperty.Label;
            using var value = new GObject.Value(label);
            gtk_accessible_update_property_value(copyButton.Handle.DangerousGetHandle(), 1, ref property, value.Handle.DangerousGetHandle());
        } else copyButton.ResetProperty(Gtk.AccessibleProperty.Label);
    }

    [System.Runtime.InteropServices.DllImport("libgtk-4.so.1")]
    static extern void gtk_accessible_update_property_value(nint button, int count, ref Gtk.AccessibleProperty property, nint values);

    void HideGtkCardIfOpen()
    {
        if (requestedCardHideOverride != null) {
            requestedCardVisible = false;
            requestedCardHideOverride();
            return;
        }
        wordsBuffer?.SetText("", -1);
        reasonLabel?.SetLabel("");
        window?.SetVisible(false);
    }

    internal static string BuildNotificationBody(string cardReason)
    {
        string trimmed = (cardReason ?? "").Trim();
        if (trimmed.Length == 0) return "Your words were kept in History.";
        if (trimmed.Contains("History", StringComparison.OrdinalIgnoreCase)) return trimmed;
        return $"{trimmed} Your words were kept in History.";
    }

    void ScheduleExpiryTimer()
    {
        StopTimers();
        if (disposed) return;
        long ticket = generation;
        var timer = new Timer(_ => {
            DispatchUi(() => { if (ticket == generation) Close(); });
        }, null, AutoExpireAfter, Timeout.InfiniteTimeSpan);
        lock (stateSync) {
            if (disposed) {
                timer.Dispose();
                return;
            }
            expiryTimer = timer;
        }
    }

    internal static bool HitsDelete(RetryCard card, int x, int y) =>
        card.Words == null && (card.CanTry || card.Busy) &&
        x >= 140 && x < 310 && y >= CopyBtnY && y <= CopyBtnY + CopyBtnH;

    void OnX11Click(int x, int y)
    {
        if (x >= CloseBtnX && x <= CloseBtnX + CloseBtnSize && y >= CloseBtnY && y <= CloseBtnY + CloseBtnSize) {
            long ticket = generation;
            DispatchUi(() => { if (ticket == generation) Close(); });
            return;
        }
        if (x >= CopyBtnX && x <= CopyBtnX + CopyBtnW && y >= CopyBtnY && y <= CopyBtnY + CopyBtnH) {
            long ticket = generation;
            DispatchUi(() => { if (ticket == generation) Primary(); });
        } else if (retry is { } card && HitsDelete(card, x, y)) {
            PressDelete(card.Version);
        }
    }

    void DrawX11Card(nint cr)
    {
        string title, reason, words, hint, btnLabel;
        lock (stateSync) {
            title = cardTitleText;
            reason = cardReasonText;
            words = currentText;
            hint = cardHintText;
            btnLabel = copyButtonText;
        }

        X11OverrideOverlayWindow.FillRect(cr, 0, 0, CardWidth, X11CardHeight, 0x0B / 255.0, 0x10 / 255.0, 0x14 / 255.0);
        X11OverrideOverlayWindow.StrokeRect(cr, 0.5, 0.5, CardWidth - 1.0, X11CardHeight - 1.0, 1.0, 0x25 / 255.0, 0x33 / 255.0, 0x40 / 255.0);

        X11OverrideOverlayWindow.DrawText(cr, 16.0, 12.0, CardWidth - 60, 1, "Sans Bold 10.5", 0xEE / 255.0, 0xF4 / 255.0, 0xF8 / 255.0, title);
        if (retry is { Words: null } failure) {
            X11OverrideOverlayWindow.DrawText(cr, 16, 44, CardWidth - 32, 4, "Sans 9", .9, .9, .9, reason);
            X11OverrideOverlayWindow.DrawText(cr, 16, 113, CardWidth - 32, 4, "Sans 9", .9, .9, .9, failure.Notice);
            if (failure.NoticeOnly)
                X11OverrideOverlayWindow.DrawText(cr, CloseBtnX + 6, CloseBtnY + 2, 16, 1, "Sans Bold 11", .7, .7, .7, "×");
            if (failure.CanTry) DrawButton(cr, CopyBtnX, CopyBtnW, "Try again");
            if (failure.CanTry || failure.Busy) DrawButton(cr, 140, 170, "Delete recording");
            return;
        }
        X11OverrideOverlayWindow.DrawText(cr, CloseBtnX + 6, CloseBtnY + 2, 16, 1, "Sans Bold 11", 0x9C / 255.0, 0xAA / 255.0, 0xB8 / 255.0, "×");
        X11OverrideOverlayWindow.FillRect(cr, 14.0, 36.0, CardWidth - 28.0, 1.0, 0x1D / 255.0, 0x28 / 255.0, 0x32 / 255.0);

        X11OverrideOverlayWindow.DrawText(cr, 16.0, 44.0, CardWidth - 32, 2, "Sans 9.2", 0xA8 / 255.0, 0xB6 / 255.0, 0xC4 / 255.0, reason);

        X11OverrideOverlayWindow.FillRect(cr, 16.0, 82.0, CardWidth - 32, 68.0, 0x12 / 255.0, 0x19 / 255.0, 0x20 / 255.0);
        X11OverrideOverlayWindow.StrokeRect(cr, 16.5, 82.5, CardWidth - 33, 67.0, 1.0, 0x1F / 255.0, 0x2B / 255.0, 0x36 / 255.0);
        X11OverrideOverlayWindow.DrawText(cr, 24.0, 90.0, CardWidth - 48, 3, "Sans 9.5", 0xEE / 255.0, 0xF4 / 255.0, 0xF8 / 255.0, words);

        X11OverrideOverlayWindow.DrawText(cr, 16.0, 156.0, CardWidth - 32, 1, "Sans 8.5", 0x7A / 255.0, 0x8A / 255.0, 0x99 / 255.0, hint);

        DrawButton(cr, CopyBtnX, CopyBtnW, btnLabel);
    }

    static void DrawButton(nint cr, int x, int width, string label)
    {
        X11OverrideOverlayWindow.FillRect(cr, x, CopyBtnY, width, CopyBtnH, 0x2B / 255.0, 0x8A / 255.0, 0x5B / 255.0);
        X11OverrideOverlayWindow.DrawText(cr, x + 12, CopyBtnY + 6, width - 24, 1, "Sans Bold 9.5", 0xFF / 255.0, 0xFF / 255.0, 0xFF / 255.0, label);
    }

    void DispatchUi(Action action)
    {
        if (!useGtkUi) {
            try { action(); } catch { }
            return;
        }
        GLib.Functions.IdleAdd(0, () => {
            try { action(); } catch { }
            return false;
        });
    }

    void StopTimers()
    {
        Timer? timer;
        uint copyId;
        lock (stateSync) {
            timer = expiryTimer;
            expiryTimer = null;
            copyId = copiedResetTimerId;
            copiedResetTimerId = 0;
        }
        try { timer?.Dispose(); } catch { }
        if (copyId != 0) {
            try { GLib.Functions.SourceRemove(copyId); } catch { }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (failures != null) failures.Changed -= QueueChanged;
        StopTimers();
        if (notifier != null) {
            notifier.OpenCardRequested -= OnNotificationOpenRequested;
            notifier.NotificationClosed -= OnNotificationClosed;
            try { notifier.Dispose(); } catch { }
        }
        try { x11Overlay?.Dispose(); } catch { }
        try { window?.Destroy(); } catch { }
    }
}
