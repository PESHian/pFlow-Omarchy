using PFlow.Linux.Speech;
using System.Globalization;
using System.Runtime.InteropServices;
using PFlow.Core;
using PFlow.Windows;
using PFlow.Linux.Audio;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;

namespace PFlow.Linux.UI;

/// GTK4 Settings window sharing wording and section order with Mac and Windows.
public sealed class SettingsWindow : IDisposable
{
    static readonly (string Code, string Name)[] Languages = [
        ("en", "English"), ("es", "Spanish"), ("fr", "French"), ("de", "German"),
        ("it", "Italian"), ("pt", "Portuguese"), ("zh", "Chinese"), ("ja", "Japanese"),
        ("ko", "Korean"), ("hi", "Hindi"), ("ar", "Arabic"),
    ];

    readonly StateStore store;
    readonly LinuxPaths paths;
    readonly LinuxReports reports;
    CancellationTokenSource? modelDownload;
    Action? refreshReportSection;
    Action? refreshTemplatesPage;
    readonly LinuxSessionKind session;
    readonly LinuxKeyTrigger? keyTrigger;
    readonly TroubleshootingLog troubleshootingLog;
    readonly ListenerSession listeners;
    readonly string? peshMarkPath;
    readonly bool hasAltGr;
    readonly Func<bool> isBusy;
    readonly Func<string> keyHelperStatus;
    readonly Func<string, Task<bool>> copyToClipboard;
    readonly Action onAppearanceChanged;
    readonly Action<bool> onTroubleshootingToggled;

    readonly Gtk.Window window;
    readonly Gtk.Stack pageStack;
    readonly Gtk.Box homePageHost;
    readonly Gtk.Box subPageHost;
    readonly Gtk.Label subPageTitle;
    readonly SetupBanner setupBanner;
    readonly List<Gtk.DrawingArea> themedDrawings = [];
    readonly Dictionary<string, Gtk.Button> themeButtons = new();
    readonly Dictionary<string, Gtk.Button> paletteButtons = new();
    readonly Dictionary<string, Gtk.Button> waveButtons = new();
    Gtk.DropDown? soundPicker;
    SoundPreview? soundPreview;

    Gtk.Box? customColorsRow;
    Gtk.Label? shortcutHelpLabel;
    Gtk.Label? learnTitleLabel;
    Gtk.Label? learnDetailLabel;
    Gtk.Label? shortcutNoticeLabel;
    Gtk.Label? keyHelperStatusLabel;
    Gtk.DropDown? keyDropDown;
    Gtk.Button? learnKeyBtn;
    Gtk.Button? cancelLearnBtn;
    Gtk.Label? templateSubtitleLabel;
    IReadOnlyList<LinuxActivationKey> offeredKeys = [];
    bool updatingKeyPicker;
    CancellationTokenSource? learnCts;
    uint historyCopiedResetTimerId;
    bool systemPrefersLight;
    bool disposed;

    public Gtk.Window Window => window;
    public bool IsVisible => window.GetVisible();
    public event Action? Closed;

    internal SettingsWindow(
        Gtk.Application app,
        StateStore store,
        LinuxPaths paths,
        LinuxSessionKind session,
        LinuxKeyTrigger? keyTrigger,
        IGnomeInputSourceMonitor? gnomeMonitor,
        TroubleshootingLog troubleshootingLog,
        ListenerSession listeners,
        bool hasAltGr,
        Func<bool> isBusy,
        Func<string> keyHelperStatus,
        Func<string, Task<bool>> copyToClipboard,
        Action onAppearanceChanged,
        Action<bool> onTroubleshootingToggled,
        string? peshMarkPath = null, LinuxReports? reports = null)
    {
        this.store = store;
        this.paths = paths;
        this.reports = reports ?? new LinuxReports(paths, line => troubleshootingLog.Append(line));
        this.reports.AvailabilityChanged += OnReportAvailabilityChanged;
        this.session = session;
        this.keyTrigger = keyTrigger;
        this.troubleshootingLog = troubleshootingLog;
        this.listeners = listeners;
        listeners.Open();
        this.hasAltGr = hasAltGr;
        this.isBusy = isBusy;
        this.keyHelperStatus = keyHelperStatus;
        this.copyToClipboard = copyToClipboard;
        this.onAppearanceChanged = onAppearanceChanged;
        this.onTroubleshootingToggled = onTroubleshootingToggled;
        this.peshMarkPath = peshMarkPath;

        window = Gtk.Window.New();
        window.SetApplication(app);
        window.SetTitle("pFlow · by Pesh");
        window.SetDefaultSize(470, 740);
        window.AddCssClass("pflow-window");

        var headerBar = Gtk.HeaderBar.New();
        var titleRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        var titleLbl = Gtk.Label.New("pFlow · by Pesh");
        titleLbl.AddCssClass("pflow-title");
        var linuxBadge = Gtk.Label.New("LINUX");
        linuxBadge.AddCssClass("pflow-linux-badge");
        titleRow.Append(titleLbl);
        titleRow.Append(linuxBadge);
        headerBar.SetTitleWidget(titleRow);
        window.SetTitlebar(headerBar);

        pageStack = Gtk.Stack.New();
        pageStack.SetTransitionType(Gtk.StackTransitionType.SlideLeftRight);
        pageStack.SetTransitionDuration(160);

        setupBanner = new SetupBanner(gnomeMonitor);
        homePageHost = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        homePageHost.Append(BuildHomeScroll());
        pageStack.AddNamed(homePageHost, "home");

        var subPageWrapper = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        var subBar = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        subBar.SetMarginTop(12);
        subBar.SetMarginBottom(8);
        subBar.SetMarginStart(18);
        subBar.SetMarginEnd(18);
        var backBtn = Gtk.Button.NewWithLabel("← Back");
        backBtn.AddCssClass("pflow-btn");
        backBtn.OnClicked += (_, _) => ShowHome();
        subPageTitle = Gtk.Label.New("");
        subPageTitle.AddCssClass("pflow-title");
        subPageTitle.SetHexpand(true);
        subPageTitle.SetXalign(0.5f);
        subBar.Append(backBtn);
        subBar.Append(subPageTitle);
        subPageHost = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        subPageHost.SetVexpand(true);
        subPageWrapper.Append(subBar);
        subPageWrapper.Append(subPageHost);
        pageStack.AddNamed(subPageWrapper, "sub");

        window.SetChild(pageStack);
        window.OnCloseRequest += (_, _) => {
            CancelKeyLearn();
            Closed?.Invoke();
            return false;
        };
    }

    public void Present()
    {
        UpdateKeyHelperStatus(keyHelperStatus());
        ShowHome();
        window.Present();
    }

    public void OpenHistoryPage()
    {
        UpdateKeyHelperStatus(keyHelperStatus());
        ShowSubPage("View history", BuildHistoryPage());
        window.Present();
    }

    public void UpdateGnomeStatus(GnomeInputSourceStatus? status) => setupBanner.Apply(status);

    public void UpdateKeyHelperStatus(string status)
    {
        if (keyHelperStatusLabel == null) return;
        bool healthy = string.Equals(status, PFlowLinuxApp.KeyHelperConnected, StringComparison.Ordinal);
        keyHelperStatusLabel.SetVisible(!healthy && !string.IsNullOrWhiteSpace(status));
        if (!healthy) keyHelperStatusLabel.SetLabel(status);
    }

    public void NotifyThemeChanged(bool systemLight)
    {
        systemPrefersLight = systemLight;
        foreach (var d in themedDrawings) d.QueueDraw();
        SyncSegmentVisuals();
    }

    public void ShowHome()
    {
        CancelKeyLearn();
        StopHistoryCopiedTimer();
        refreshTemplatesPage = null;
        refreshReportSection?.Invoke();
        RefreshTemplateSubtitle();
        pageStack.SetVisibleChildName("home");
    }

    void ShowSubPage(string title, Gtk.Widget content, Action? onModelChanged = null)
    {
        CancelKeyLearn();
        StopHistoryCopiedTimer();
        refreshTemplatesPage = onModelChanged;
        subPageTitle.SetLabel(title);
        while (subPageHost.GetFirstChild() is { } child) subPageHost.Remove(child);
        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetVexpand(true);
        scroll.SetChild(content);
        subPageHost.Append(scroll);
        pageStack.SetVisibleChildName("sub");
    }

    Gtk.Widget BuildHomeScroll()
    {
        var scroll = Gtk.ScrolledWindow.New();
        scroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
        scroll.SetVexpand(true);

        var root = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        root.SetMarginTop(18);
        root.SetMarginBottom(24);
        root.SetMarginStart(20);
        root.SetMarginEnd(20);

        root.Append(BuildHeader());
        root.Append(setupBanner.Widget);
        var copy = SettingsCopy.Shared;
        if (listeners.Offer) root.Append(BuildSpeechSection());
        root.Append(BuildAppearanceSection());
        root.Append(BuildNavRow("T", copy.Pages.Templates.Title, CurrentTemplateSubtitle(), () => {
            var (page, refresh) = BuildTemplatesPage(store.Preferences, reports, SavePreferences, ShowHome, RefreshTemplateSubtitle);
            ShowSubPage(copy.Pages.Templates.Title, page, refresh);
        }, out templateSubtitleLabel));
        root.Append(BuildNavRow("≡", copy.Pages.Statistics.Title, copy.Pages.Statistics.Subtitle, () => ShowSubPage(copy.Pages.Statistics.Title, BuildStatisticsPage()), out _));
        root.Append(BuildNavRow("↺", copy.Pages.History.Title, copy.Pages.History.Subtitle, () => ShowSubPage(copy.Pages.History.Title, BuildHistoryPage()), out _));
        root.Append(BuildNavRow("Aa", copy.Pages.Dictionary.Title, copy.Pages.Dictionary.Subtitle, () => ShowSubPage(copy.Pages.Dictionary.Title, BuildDictionaryPage()), out _));
        root.Append(BuildShortcutSection());
        root.Append(BuildLiveTextSection());
        root.Append(BuildDictationSection());
        if (!listeners.Offer) root.Append(BuildSpeechSection());
        root.Append(BuildReportSection());
        root.Append(BuildGeneralSection());
        root.Append(BuildUpdatesSection());
        root.Append(BuildTroubleshootingSection());
        root.Append(BuildPrivacySection());

        scroll.SetChild(root);
        return scroll;
    }

    Gtk.Widget BuildHeader()
    {
        var header = Gtk.Box.New(Gtk.Orientation.Vertical, 14);
        header.SetMarginBottom(16);

        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        if (!string.IsNullOrEmpty(peshMarkPath) && File.Exists(peshMarkPath)) {
            var pig = Gtk.Image.NewFromFile(peshMarkPath);
            pig.SetPixelSize(56);
            pig.SetValign(Gtk.Align.Center);
            row.Append(pig);
        }

        var idBox = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
        idBox.SetValign(Gtk.Align.Center);
        idBox.SetHexpand(true);
        var brand = Gtk.Label.New("pFlow");
        brand.AddCssClass("pflow-brand-title");
        brand.SetXalign(0);
        var sub = Gtk.Label.New("BY PESH · LINUX");
        sub.AddCssClass("pflow-brand-sub");
        sub.SetXalign(0);
        idBox.Append(brand);
        idBox.Append(sub);
        row.Append(idBox);

        var mark = Gtk.DrawingArea.New();
        mark.SetSizeRequest(26, 22);
        mark.SetContentWidth(26);
        mark.SetContentHeight(22);
        mark.SetValign(Gtk.Align.Center);
        mark.SetDrawFunc((_, cr, w, h) => {
            var stops = LinuxTheme.Resolve(store.Preferences, systemPrefersLight).GradientStops;
            WaveformCairo.DrawHeaderMark(cr.Handle.DangerousGetHandle(), w, h, stops);
        });
        themedDrawings.Add(mark);
        row.Append(mark);

        var line = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        line.AddCssClass("pflow-gradient-bar");

        header.Append(row);
        header.Append(line);
        return header;
    }

    Gtk.Widget BuildAppearanceSection()
    {
        var (container, body) = CreateSection(SettingsCopy.Shared.Sections.Appearance.ToUpperInvariant());

        var topRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        var title = Gtk.Label.New("Appearance");
        title.AddCssClass("pflow-title");
        title.SetXalign(0);
        title.SetHexpand(true);
        topRow.Append(title);

        var segBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 2);
        segBox.AddCssClass("pflow-segment-box");
        foreach (string mode in new[] { "dark", "light", "system" }) {
            string cap = char.ToUpperInvariant(mode[0]) + mode[1..];
            var btn = Gtk.Button.NewWithLabel(cap);
            btn.AddCssClass("pflow-segment-btn");
            btn.OnClicked += (_, _) => {
                store.Preferences.Theme = mode;
                SaveAndApplyAppearance();
            };
            themeButtons[mode] = btn;
            segBox.Append(btn);
        }
        topRow.Append(segBox);
        body.Append(topRow);

        var palRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        palRow.SetHomogeneous(true);
        palRow.SetMarginTop(12);
        foreach (string pal in new[] { "pesh", "aurora", "solar", "custom" }) {
            string cap = char.ToUpperInvariant(pal[0]) + pal[1..];
            var inner = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
            var swatch = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
            swatch.AddCssClass("pflow-swatch");
            swatch.AddCssClass($"pflow-swatch-{pal}");
            var lbl = Gtk.Label.New(cap);
            lbl.AddCssClass("pflow-small-muted");
            inner.Append(swatch);
            inner.Append(lbl);

            var btn = Gtk.Button.New();
            btn.SetChild(inner);
            btn.AddCssClass("pflow-choice-card");
            btn.OnClicked += (_, _) => {
                store.Preferences.Palette = pal;
                store.Preferences.Accent = pal switch {
                    "aurora" => "4EE5B3",
                    "solar" => "FFBB66",
                    "custom" => store.Preferences.CustomAccent ?? LinuxTheme.DefaultDarkAccent,
                    _ => LinuxTheme.DefaultDarkAccent,
                };
                SaveAndApplyAppearance();
            };
            paletteButtons[pal] = btn;
            palRow.Append(btn);
        }
        body.Append(palRow);

        customColorsRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        customColorsRow.SetHomogeneous(true);
        customColorsRow.SetMarginTop(8);
        customColorsRow.Append(BuildHexColorPicker("Accent", () => store.Preferences.CustomAccent ?? LinuxTheme.DefaultDarkAccent, hex => {
            store.Preferences.CustomAccent = hex;
            store.Preferences.Accent = hex;
            SaveAndApplyAppearance();
        }));
        customColorsRow.Append(BuildHexColorPicker("Wave blend", () => store.Preferences.WaveBlend, hex => {
            store.Preferences.WaveBlend = hex;
            SaveAndApplyAppearance();
        }));
        body.Append(customColorsRow);

        var waveTitle = Gtk.Label.New("Waveform");
        waveTitle.AddCssClass("pflow-title");
        waveTitle.SetXalign(0);
        waveTitle.SetMarginTop(12);
        body.Append(waveTitle);

        var waveRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        waveRow.SetHomogeneous(true);
        waveRow.SetMarginTop(8);
        foreach (string waveStyle in new[] { "wave", "lines" }) {
            string cap = waveStyle == "wave" ? "Wave" : "Lines";
            var inner = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
            var preview = Gtk.DrawingArea.New();
            preview.SetSizeRequest((int)Waveform.ThumbnailWidth, (int)Waveform.ThumbnailHeight);
            preview.SetContentWidth((int)Waveform.ThumbnailWidth);
            preview.SetContentHeight((int)Waveform.ThumbnailHeight);
            preview.SetHalign(Gtk.Align.Center);
            string capturedStyle = waveStyle;
            preview.SetDrawFunc((_, cr, w, h) => {
                var stops = LinuxTheme.Resolve(store.Preferences, systemPrefersLight).GradientStops;
                WaveformCairo.DrawPreview(cr.Handle.DangerousGetHandle(), w, h, capturedStyle, stops);
            });
            themedDrawings.Add(preview);
            var lbl = Gtk.Label.New(cap);
            lbl.AddCssClass("pflow-small-muted");
            inner.Append(preview);
            inner.Append(lbl);

            var btn = Gtk.Button.New();
            btn.SetChild(inner);
            btn.AddCssClass("pflow-choice-card");
            btn.OnClicked += (_, _) => {
                store.Preferences.Waveform = capturedStyle;
                SaveAndApplyAppearance();
            };
            waveButtons[waveStyle] = btn;
            waveRow.Append(btn);
        }
        body.Append(waveRow);

        SyncSegmentVisuals();
        return container;
    }

    Gtk.Widget BuildHexColorPicker(string label, Func<string> getter, Action<string> setter)
    {
        var box = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        var lbl = Gtk.Label.New(label);
        lbl.AddCssClass("pflow-small-muted");
        var entry = Gtk.Entry.New();
        entry.SetText("#" + getter().TrimStart('#'));
        entry.SetMaxLength(7);
        entry.SetHexpand(true);
        entry.OnActivate += (_, _) => ApplyHex(entry.GetText(), setter);
        var apply = Gtk.Button.NewWithLabel("Set");
        apply.AddCssClass("pflow-btn");
        apply.OnClicked += (_, _) => ApplyHex(entry.GetText(), setter);
        box.Append(lbl);
        box.Append(entry);
        box.Append(apply);
        return box;
    }

    static void ApplyHex(string raw, Action<string> setter)
    {
        string clean = raw.Trim().TrimStart('#');
        if (clean.Length == 6 && int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)) {
            setter(clean.ToUpperInvariant());
        }
    }

    Gtk.Widget BuildNavRow(string badgeText, string title, string subtitle, Action onClick, out Gtk.Label subtitleLabel)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        var badge = Gtk.Label.New(badgeText);
        badge.AddCssClass("pflow-nav-badge");
        badge.SetValign(Gtk.Align.Center);

        var textCol = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
        textCol.SetHexpand(true);
        var titleLbl = Gtk.Label.New(title);
        titleLbl.AddCssClass("pflow-title");
        titleLbl.SetXalign(0);
        subtitleLabel = MakeMutedLabel(subtitle);
        textCol.Append(titleLbl);
        textCol.Append(subtitleLabel);

        var chevron = Gtk.Label.New("›");
        chevron.AddCssClass("pflow-chevron");
        chevron.SetValign(Gtk.Align.Center);

        row.Append(badge);
        row.Append(textCol);
        row.Append(chevron);

        var btn = Gtk.Button.New();
        btn.SetChild(row);
        btn.AddCssClass("pflow-nav-row");
        btn.SetMarginBottom(8);
        btn.OnClicked += (_, _) => onClick();
        return btn;
    }

    Gtk.Widget BuildShortcutSection()
    {
        var copy = SettingsCopy.Shared;
        var (container, body) = CreateSection(copy.Sections.Shortcut.ToUpperInvariant());

        offeredKeys = BuildKeyOptions();
        keyDropDown = Gtk.DropDown.NewFromStrings(offeredKeys.Select(k => k.Name).ToArray());
        SelectCurrentKeyInDropdown();
        keyDropDown.OnNotify += (sender, args) => {
            if (args.Pspec.GetName() != "selected" || updatingKeyPicker) return;
            uint idx = keyDropDown.GetSelected();
            if (idx < offeredKeys.Count) {
                _ = ApplySelectedKeyAsync(offeredKeys[(int)idx]);
            }
        };

        shortcutHelpLabel = MakeMutedLabel(BuildShortcutHelp());
        body.Append(BuildDetailRow(MakeTitleLabel(copy.Shortcut.ActivationKey), shortcutHelpLabel, keyDropDown));

        body.Append(MakeRule());

        learnTitleLabel = MakeTitleLabel(copy.Shortcut.UseAnotherKey);
        learnDetailLabel = MakeMutedLabel(copy.Shortcut.UseAnotherKeyDetail);
        var btnRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
        learnKeyBtn = Gtk.Button.NewWithLabel(copy.Shortcut.PressKey);
        learnKeyBtn.AddCssClass("pflow-btn");
        learnKeyBtn.AddCssClass("pflow-btn-sm");
        learnKeyBtn.OnClicked += (_, _) => _ = BeginKeyLearnAsync();

        cancelLearnBtn = Gtk.Button.NewWithLabel(copy.Shortcut.Cancel);
        cancelLearnBtn.AddCssClass("pflow-btn");
        cancelLearnBtn.AddCssClass("pflow-btn-sm");
        cancelLearnBtn.SetVisible(false);
        cancelLearnBtn.OnClicked += (_, _) => CancelKeyLearn();

        btnRow.Append(learnKeyBtn);
        btnRow.Append(cancelLearnBtn);
        body.Append(BuildDetailRow(learnTitleLabel, learnDetailLabel, btnRow));

        string? moved = LinuxActivationKeys.MovedNote(store.Preferences.MovedActivationKey, hasAltGr);
        shortcutNoticeLabel = MakeMutedLabel(moved ?? "");
        shortcutNoticeLabel.SetMarginTop(4);
        shortcutNoticeLabel.SetVisible(!string.IsNullOrEmpty(moved));
        body.Append(shortcutNoticeLabel);

        if (store.Preferences.MovedActivationKey != null) {
            string movedKey = store.Preferences.MovedActivationKey;
            store.Preferences.MovedActivationKey = null;
            if (!SavePreferences()) {
                store.Preferences.MovedActivationKey = movedKey;
            }
        }

        keyHelperStatusLabel = MakeSmallMutedLabel("");
        keyHelperStatusLabel.SetMarginTop(4);
        body.Append(keyHelperStatusLabel);
        UpdateKeyHelperStatus(keyHelperStatus());

        return container;
    }

    void ShowShortcutNotice(string text)
    {
        if (shortcutNoticeLabel == null) return;
        shortcutNoticeLabel.SetLabel(text);
        shortcutNoticeLabel.SetVisible(!string.IsNullOrEmpty(text));
    }

    IReadOnlyList<LinuxActivationKey> BuildKeyOptions()
    {
        var list = LinuxActivationKeys.Offered(hasAltGr).ToList();
        var current = LinuxActivationKeys.Resolve(store.Preferences.ActivationKey, hasAltGr);
        if (!list.Any(k => k.Id == current.Id)) list.Add(current);
        return list;
    }

    void SelectCurrentKeyInDropdown()
    {
        if (keyDropDown == null) return;
        updatingKeyPicker = true;
        try {
            var current = LinuxActivationKeys.Resolve(store.Preferences.ActivationKey, hasAltGr);
            int idx = -1;
            for (int i = 0; i < offeredKeys.Count; i++) {
                if (offeredKeys[i].Id == current.Id) { idx = i; break; }
            }
            if (idx >= 0) keyDropDown.SetSelected((uint)idx);
        } finally {
            updatingKeyPicker = false;
        }
    }

    string BuildShortcutHelp()
    {
        var current = LinuxActivationKeys.Resolve(store.Preferences.ActivationKey, hasAltGr);
        return SettingsCopy.Shared.Shortcut.HelpLine(current.Name);
    }

    async Task ApplySelectedKeyAsync(LinuxActivationKey key)
    {
        if (isBusy()) {
            SelectCurrentKeyInDropdown();
            ShowShortcutNotice("Finish or cancel dictation before changing the shortcut.");
            return;
        }
        bool ok = keyTrigger != null
            ? await keyTrigger.ApplyKeyAsync(store, store.Preferences, key, hasAltGr, CancellationToken.None)
            : SaveKeyWithoutDaemon(key);
        GLib.Functions.IdleAdd(0, () => {
            if (!ok) {
                SelectCurrentKeyInDropdown();
                ShowShortcutNotice("Key helper refused that key.");
            } else {
                UpdateKeyHelperStatus(keyHelperStatus());
                shortcutHelpLabel?.SetLabel(BuildShortcutHelp());
                ShowShortcutNotice(SettingsCopy.Shared.Shortcut.SavedLine(key.Name));
            }
            return false;
        });
    }

    bool SaveKeyWithoutDaemon(LinuxActivationKey key)
    {
        if (LinuxActivationKeys.Refusal(key.EvdevCode, hasAltGr) != null) return false;
        store.Preferences.ActivationKey = key.Id;
        LinuxSettingsStore.SavePreferences(store, hasAltGr);
        return true;
    }

    async Task BeginKeyLearnAsync()
    {
        if (keyTrigger == null) {
            ShowShortcutNotice("Connect the key helper to choose a key.");
            return;
        }
        if (isBusy()) {
            ShowShortcutNotice("Finish or cancel dictation first.");
            return;
        }
        CancelKeyLearn();
        var shortcut = SettingsCopy.Shared.Shortcut;
        learnCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        learnKeyBtn?.SetVisible(false);
        keyDropDown?.SetSensitive(false);
        cancelLearnBtn?.SetVisible(true);
        learnTitleLabel?.SetLabel(shortcut.LearningTitle);
        learnDetailLabel?.SetLabel("Press a key and let go. Click Cancel to stop.");
        ShowShortcutNotice("");

        LearnKeyResult result;
        try {
            result = await keyTrigger.LearnAndSaveAsync(store, store.Preferences, hasAltGr, learnCts.Token);
        } catch (OperationCanceledException) {
            result = new LearnKeyResult(LearnKeyStatus.Canceled, Message: shortcut.Canceled);
        } catch (Exception ex) {
            result = new LearnKeyResult(LearnKeyStatus.Unavailable, Message: PrivateLog.Scrub(ex.Message));
        }

        GLib.Functions.IdleAdd(0, () => {
            learnKeyBtn?.SetVisible(true);
            keyDropDown?.SetSensitive(true);
            cancelLearnBtn?.SetVisible(false);
            learnTitleLabel?.SetLabel(shortcut.UseAnotherKey);
            learnDetailLabel?.SetLabel(shortcut.UseAnotherKeyDetail);
            if (result.Status == LearnKeyStatus.Learned && result.Key != null) {
                offeredKeys = BuildKeyOptions();
                if (keyDropDown != null) {
                    updatingKeyPicker = true;
                    try {
                        keyDropDown.SetModel(Gtk.StringList.New(offeredKeys.Select(k => k.Name).ToArray()));
                    } finally {
                        updatingKeyPicker = false;
                    }
                    SelectCurrentKeyInDropdown();
                }
                UpdateKeyHelperStatus(keyHelperStatus());
                shortcutHelpLabel?.SetLabel(BuildShortcutHelp());
                ShowShortcutNotice(shortcut.SavedLine(result.Key.Name));
            } else {
                ShowShortcutNotice(result.Message ?? "No usable key was detected.");
            }
            return false;
        });
    }

    void CancelKeyLearn()
    {
        if (learnCts == null) return;
        try { learnCts.Cancel(); } catch { }
        learnCts.Dispose();
        learnCts = null;
        if (keyTrigger != null) _ = keyTrigger.CancelLearnAsync(CancellationToken.None);
        var shortcut = SettingsCopy.Shared.Shortcut;
        learnKeyBtn?.SetVisible(true);
        keyDropDown?.SetSensitive(true);
        cancelLearnBtn?.SetVisible(false);
        learnTitleLabel?.SetLabel(shortcut.UseAnotherKey);
        learnDetailLabel?.SetLabel(shortcut.UseAnotherKeyDetail);
    }

    Gtk.Widget BuildLiveTextSection()
    {
        var copy = SettingsCopy.Shared;
        var (container, body) = CreateSection(copy.Sections.LiveText.ToUpperInvariant());

        AddCheck(body, copy.Switches.Live.Title, copy.Switches.Live.Line,
            LiveTextModes.ShowsPreview(store.Preferences.LiveTextMode), v => store.Preferences.LiveTextMode = v ? LiveTextModes.Show : LiveTextModes.Off);
        return container;
    }

    internal void UpdateSoundAvailability()
    {
        if (isBusy()) soundPreview?.Cancel();
        soundPicker?.SetSensitive(!isBusy());
    }

    Gtk.Widget BuildDictationSection()
    {
        var copy = SettingsCopy.Shared;
        var (container, body) = CreateSection(copy.Sections.Dictation.ToUpperInvariant());
        var prefs = store.Preferences;
        AddCheck(body, copy.Switches.Clipboard.Title, copy.Switches.Clipboard.Line,
            prefs.CopyDictationToClipboard, v => prefs.CopyDictationToClipboard = v);
        body.Append(MakeRule());
        var soundRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        var player = new PulseAudioCuePlayer(choice: () => prefs.RecordingSound);
        soundPreview = new SoundPreview(prefs, isBusy, player.Play);
        AddCheck(body, SoundPreference.Label, copy.Switches.Sounds.Line, prefs.Sounds, v => {
            SoundPreference.Apply(prefs, v);
            soundRow.SetVisible(v);
            if (!v) soundPreview.Cancel();
        });
        var title = MakeBodyLabel(copy.Dictation.Sound);
        title.SetHexpand(true);
        soundRow.Append(title);
        var sounds = RecordingSound.All;
        var picker = soundPicker = Gtk.DropDown.NewFromStrings(sounds.Select(x => x.Name).ToArray());
        picker.SetSelected((uint)Array.IndexOf(sounds, RecordingSound.Resolve(prefs.RecordingSound)));
        picker.OnNotify += (sender, args) => {
            if (args.Pspec.GetName() != "selected" || picker.GetSelected() >= sounds.Length) return;
            var previous = prefs.RecordingSound;
            var choice = sounds[picker.GetSelected()];
            if (choice == RecordingSound.Resolve(previous)) return;
            prefs.RecordingSound = choice.Id;
            if (SavePreferences()) _ = soundPreview.Play();
            else {
                prefs.RecordingSound = previous;
                picker.SetSelected((uint)Array.IndexOf(sounds, RecordingSound.Resolve(previous)));
            }
        };
        UpdateSoundAvailability();
        soundRow.Append(picker);
        soundRow.SetVisible(prefs.Sounds);
        body.Append(soundRow);
        body.Append(MakeRule());
        AddCheck(body, copy.Switches.Paragraphs.Title, copy.Switches.Paragraphs.Line,
            prefs.Paragraphs, v => prefs.Paragraphs = v);
        body.Append(MakeRule());
        AddCheck(body, copy.Switches.Cleanup.Title, copy.Switches.Cleanup.Line,
            prefs.Cleanup, v => prefs.Cleanup = v);
        return container;
    }

    Gtk.Widget BuildSpeechSection()
    {
        var copy = SettingsCopy.Shared;
        var (container, body) = CreateSection(copy.Sections.Speech.ToUpperInvariant());

        var langTitle = MakeTitleLabel(copy.Speech.Language);
        body.Append(langTitle);

        var langDrop = Gtk.DropDown.NewFromStrings(Languages.Select(x => x.Name).ToArray());
        int langIdx = Array.FindIndex(Languages, x => x.Code.Equals(store.Preferences.Language, StringComparison.OrdinalIgnoreCase));
        langDrop.SetSelected((uint)Math.Max(0, langIdx));
        bool revertingLang = false;
        langDrop.OnNotify += (sender, args) => {
            if (args.Pspec.GetName() != "selected" || revertingLang) return;
            uint idx = langDrop.GetSelected();
            if (idx < Languages.Length) {
                string previous = store.Preferences.Language;
                string next = Languages[(int)idx].Code;
                if (string.Equals(previous, next, StringComparison.OrdinalIgnoreCase)) return;
                if (!isBusy()) store.Preferences.Language = next;
                if (store.Preferences.Language != next || !SavePreferences()) {
                    store.Preferences.Language = previous;
                    int prevIdx = Array.FindIndex(Languages, x => x.Code.Equals(previous, StringComparison.OrdinalIgnoreCase));
                    revertingLang = true;
                    langDrop.SetSelected((uint)Math.Max(0, prevIdx));
                    revertingLang = false;
                } else _ = listeners.LanguageChanged();
            }
        };
        body.Append(langDrop);

        ListenerList(body, langDrop);
        return container;
    }

    void ListenerList(Gtk.Box body, Gtk.DropDown language)
    {
        var rows = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        var heading = MakeTitleLabel("Speech listeners");
        heading.SetMarginTop(10);
        body.Append(heading);
        body.Append(rows);
        Gtk.ProgressBar? activeProgress = null;
        Gtk.Label? activeStatus = null;
        void Progress(long bytes)
        {
            if (listeners.Downloading is not { } pack || activeProgress == null || activeStatus == null) return;
            activeProgress.SetFraction((double)bytes / pack.Bytes);
            activeStatus.SetLabel($"Downloading… {bytes / 1000000} of {Math.Round(pack.Bytes / 1e6)} MB");
        }
        void Render()
        {
            while (rows.GetFirstChild() is { } child) rows.Remove(child);
            activeProgress = null;
            activeStatus = null;
            string label = Languages.FirstOrDefault(x => x.Code == listeners.Language).Name ?? listeners.Language;
            var recommended = listeners.Recommended;
            bool canAct = !listeners.Checking && listeners.Pending == null;
            language.SetSensitive(!listeners.Checking && (listeners.Pending == null || listeners.Downloading != null));
            if (listeners.MessagePack == null && listeners.Message.Length > 0)
                rows.Append(MakeListenerNotice(listeners.Message));
            string saved = SpeechListeners.Resolve(store.Preferences.SpeechListener);
            var picked = saved == SpeechListeners.Parakeet ? ListenerPack.Parakeet
                : saved == SpeechListeners.Base ? ListenerPack.Base
                : ListenerPack.Small;
            var order = listeners.DisplayOrder;
            for (int i = 0; i < order.Length; i++) {
                if (i > 0) rows.Append(MakeRule());
                var pack = order[i];
                bool ready = listeners.Ready(pack), active = pack == listeners.Active;
                bool downloading = listeners.Downloading == pack;
                bool paused = !downloading && pack != ListenerPack.Base && listeners.Partial(pack) > 0;
                bool unsupported = pack == ListenerPack.Parakeet && recommended != pack;
                string? packMessage = listeners.MessagePack == pack && listeners.Message.Length > 0 ? listeners.Message : null;
                string? badge = active ? "In use" : null;
                if (downloading) {
                    activeProgress = Gtk.ProgressBar.New();
                    activeStatus = MakeMutedLabel("");
                    Progress(listeners.Received);
                    rows.Append(BuildListenerBlock(pack.Name, activeStatus, false, null,
                        [MakeListenerAction("Stop", $"Stop downloading {pack.Name}", listeners.Stop)], activeProgress));
                    continue;
                }
                if (unsupported) {
                    string detail = paused && packMessage != null ? packMessage
                        : paused ? $"Not for {label}. Download paused."
                        : $"Not for {label}.";
                    Gtk.Button[] buttons = paused && canAct ? [MakeListenerAction("Delete", $"Delete {pack.Name} download", () => listeners.Delete(pack))] : [];
                    rows.Append(BuildListenerBlock(pack.Name, MakeMutedLabel(detail), active, badge, buttons));
                    continue;
                }
                if (listeners.Checking && !active) {
                    rows.Append(BuildListenerBlock(pack.Name, MakeMutedLabel("Checking…"), false, null, []));
                    continue;
                }
                if (pack == ListenerPack.Base && !ready) {
                    rows.Append(BuildListenerBlock(pack.Name, MakeMutedLabel("Reinstall pFlow to add Whisper Base."), false, null, []));
                    continue;
                }
                if (listeners.Pending == pack) {
                    rows.Append(BuildListenerBlock(pack.Name, MakeMutedLabel(packMessage ?? "Checking…"), active, badge, []));
                    continue;
                }
                bool needsSize = !ready && !active && pack != ListenerPack.Base;
                string title = needsSize ? $"{pack.Name} · {Math.Round(pack.Bytes / 1e6)} MB" : pack.Name;
                string line = packMessage ?? (paused ? "Download paused."
                    : listeners.DamageNotice(pack) is { } damageNotice ? damageNotice
                    : listeners.Lost(pack)
                        ? $"Couldn’t keep {pack.Name}. Download it again below."
                    : listeners.Offer && pack == recommended && !active
                        ? (!ready ? $"Recommended for {label}. Dictate while it downloads." : $"Recommended for {label}.")
                    : pack == ListenerPack.Base && active
                        ? $"Can miss words and finish long recordings slower. For {label}, try {recommended.Name}."
                    : pack == ListenerPack.Base ? "Smallest. Can miss words."
                    : pack == ListenerPack.Small ? "Many languages, like Chinese and Arabic"
                    : "English and 24 more languages");
                string? note = active && pack != picked ? $"{picked.Name} can’t be used right now. pFlow uses this one instead." : null;
                var actions = new List<Gtk.Button>();
                if (canAct && !active) {
                    string choice = listeners.ChoiceLabel(pack, paused);
                    string accessible = choice switch {
                        "Try again" => $"Try again: {pack.Name}",
                        "Use" => $"Use {pack.Name}",
                        "Resume" => $"Resume downloading {pack.Name}",
                        "Download again" => $"Download again: {pack.Name}",
                        "Download and use" => $"Download and use {pack.Name} ({Math.Round(pack.Bytes / 1e6)} MB)",
                        _ => throw new InvalidOperationException(choice),
                    };
                    actions.Add(MakeListenerAction(choice, accessible, () => _ = listeners.Use(pack)));
                    if (paused)
                        actions.Add(MakeListenerAction("Delete", $"Delete {pack.Name} download", () => listeners.Delete(pack)));
                    else if (listeners.Offer && pack == recommended)
                        actions.Add(MakeListenerAction("Not now", $"Not now: {pack.Name}", () => { listeners.Offer = false; Render(); }));
                }
                rows.Append(BuildListenerBlock(title, MakeMutedLabel(line), active, badge, [..actions], note: note));
            }
        }
        listeners.Changed += Render; listeners.Progress += Progress;
        Closed += () => { listeners.Offer = false; listeners.Changed -= Render; listeners.Progress -= Progress; };
        Render();
    }

    Gtk.Widget BuildGeneralSection()
    {
        var copy = SettingsCopy.Shared;
        var (container, body) = CreateSection(copy.Sections.General.ToUpperInvariant());
        AddSwitch(body, copy.Switches.Login.Title, copy.Switches.Login.Line,
            LinuxAutostart.IsEnabled(paths), enabled => {
                try { LinuxAutostart.SetEnabled(paths, enabled); return true; }
                catch (Exception ex) { ShowErrorDialog("Settings were not saved", ex.Message); return false; }
            });
        return container;
    }

    Gtk.Widget BuildUpdatesSection()
    {
        var (container, body) = CreateSection(SettingsCopy.Shared.Sections.Updates.ToUpperInvariant());
        body.Append(MakeTitleLabel($"pFlow {paths.Identity.Version}"));
        return container;
    }

    Gtk.Widget BuildTroubleshootingSection()
    {
        var copy = SettingsCopy.Shared;
        var (container, body) = CreateSection(copy.Sections.Troubleshooting.ToUpperInvariant());
        bool on = store.Preferences.TroubleshootingLog;

        var saveBox = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        saveBox.SetMarginTop(6);
        saveBox.SetVisible(on);

        var saveBtn = Gtk.Button.NewWithLabel(LinuxTroubleshootingExport.ButtonLabel);
        saveBtn.AddCssClass("pflow-btn");
        saveBtn.AddCssClass("pflow-btn-sm");
        var savedMsg = MakeSmallMutedLabel("");
        savedMsg.SetVisible(false);

        saveBtn.OnClicked += (_, _) => PromptSaveTroubleshootingLog(window, savedMsg, paths, path => {
            var header = LinuxTroubleshootingExport.BuildHeader(paths, session, store.Preferences, keyHelperStatus());
            return LinuxTroubleshootingExport.WriteToPath(path, troubleshootingLog, header).Message;
        });

        saveBox.Append(MakeRule());
        saveBox.Append(BuildDetailRow(MakeTitleLabel(LinuxTroubleshootingExport.SaveTitle), MakeMutedLabel(LinuxTroubleshootingExport.SaveDetail), saveBtn));
        saveBox.Append(savedMsg);
        AddSwitch(body, LinuxTroubleshootingExport.Title, LinuxTroubleshootingExport.NoteLine, on, next => {
            store.Preferences.TroubleshootingLog = next;
            if (!SavePreferences()) {
                store.Preferences.TroubleshootingLog = !next;
                return false;
            }
            onTroubleshootingToggled(next);
            saveBox.SetVisible(next);
            savedMsg.SetVisible(false);
            return true;
        });
        body.Append(saveBox);
        return container;
    }

    internal static void PromptSaveTroubleshootingLog(
        Gtk.Window window, Gtk.Label savedMsg, LinuxPaths paths, Func<string?, string> save)
    {
        savedMsg.SetLabel("");
        void Report(string message)
        {
            savedMsg.SetLabel(message);
            savedMsg.SetVisible(true);
        }

        Gtk.FileChooserDialog? dialog = null;
        try {
            dialog = Gtk.FileChooserDialog.NewWithProperties([]);
            dialog.SetTitle("Save the troubleshooting log");
            dialog.SetTransientFor(window);
            dialog.SetModal(true);
            dialog.SetDestroyWithParent(true);
            dialog.SetAction(Gtk.FileChooserAction.Save);
            dialog.AddButton("Cancel", (int)Gtk.ResponseType.Cancel);
            dialog.AddButton("Save", (int)Gtk.ResponseType.Accept);
            dialog.SetDefaultResponse((int)Gtk.ResponseType.Accept);
            string downloads = paths.ResolveDownloadsDirectory();
            if (Directory.Exists(downloads))
                dialog.SetCurrentFolder(Gio.FileHelper.NewForPath(downloads));
            dialog.SetCurrentName(TroubleshootingLog.SuggestedName(DateTime.Now));
            dialog.OnResponse += (_, args) => {
                try {
                    if (args.ResponseId == (int)Gtk.ResponseType.Accept)
                        Report(save(dialog.GetFile()?.GetPath()));
                } catch {
                    Report(LinuxTroubleshootingExport.Failed);
                } finally { dialog.Destroy(); }
            };
            dialog.Present();
        } catch {
            dialog?.Destroy();
            Report(LinuxTroubleshootingExport.Failed);
        }
    }

    Gtk.Widget BuildPrivacySection()
    {
        var copy = SettingsCopy.Shared;
        var (container, body) = CreateSection(copy.Sections.Privacy.ToUpperInvariant());
        body.Append(MakeMutedLabel(copy.Privacy.Offline));
        return container;
    }

    static Gtk.Box MakeRule()
    {
        var rule = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        rule.AddCssClass("pflow-rule");
        rule.SetMarginTop(4);
        rule.SetMarginBottom(4);
        return rule;
    }

    static Gtk.Label MakeTitleLabel(string text)
    {
        var label = Gtk.Label.New(text);
        label.AddCssClass("pflow-title");
        label.SetWrap(true);
        label.SetXalign(0);
        return label;
    }

    static Gtk.Box BuildDetailRow(Gtk.Label title, Gtk.Label detail, Gtk.Widget right)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 12);
        var left = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
        left.SetHexpand(true);
        left.SetValign(Gtk.Align.Center);
        left.Append(title);
        left.Append(detail);
        right.SetValign(Gtk.Align.Center);
        row.Append(left);
        row.Append(right);
        return row;
    }

    static Gtk.Button MakeListenerAction(string label, string accessibleName, Action action)
    {
        var button = Gtk.Button.NewWithLabel(label);
        button.AddCssClass("pflow-btn");
        button.AddCssClass("pflow-btn-sm");
        button.SetTooltipText(accessibleName);
        button.ResetRelation(Gtk.AccessibleRelation.LabelledBy);
        var prop = Gtk.AccessibleProperty.Label;
        using var value = new GObject.Value(accessibleName);
        gtk_accessible_update_property_value(button.Handle.DangerousGetHandle(), 1, ref prop, value.Handle.DangerousGetHandle());
        button.OnClicked += (_, _) => action();
        return button;
    }

    static Gtk.Widget MakeListenerNotice(string message)
    {
        var box = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        box.AddCssClass("pflow-listener-notice");
        box.Append(MakeBodyLabel(message));
        return box;
    }

    static Gtk.Widget BuildListenerBlock(string title, Gtk.Label detail, bool active, string? badge, Gtk.Button[] buttons, Gtk.ProgressBar? bar = null, string? note = null)
    {
        var block = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        block.AddCssClass("pflow-listener-block");
        if (active) block.AddCssClass("active");

        var top = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        var name = MakeTitleLabel(title);
        name.SetHexpand(true);
        name.SetValign(Gtk.Align.Center);
        top.Append(name);

        bool buttonInline = badge == null && buttons.Length == 1 && (buttons[0].GetLabel()?.Length ?? 0) <= 14;
        if (badge != null) {
            var pill = Gtk.Label.New(badge);
            pill.AddCssClass("pflow-in-use-pill");
            pill.SetValign(Gtk.Align.Center);
            top.Append(pill);
        } else if (buttonInline) {
            buttons[0].SetValign(Gtk.Align.Center);
            top.Append(buttons[0]);
        }

        block.Append(top);
        block.Append(detail);
        if (note != null) block.Append(MakeMutedLabel(note));
        if (bar != null) {
            bar.SetMarginTop(4);
            block.Append(bar);
        }
        if (buttons.Length > 0 && !buttonInline) {
            var group = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
            group.SetMarginTop(4);
            foreach (var button in buttons) group.Append(button);
            block.Append(group);
        }
        return block;
    }

    [DllImport("libgtk-4.so.1")]
    static extern void gtk_accessible_update_property_value(nint widget, int count, ref Gtk.AccessibleProperty property, nint values);

    Gtk.Widget BuildDictionaryPage()
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        box.SetMarginTop(12);
        box.SetMarginBottom(20);
        box.SetMarginStart(20);
        box.SetMarginEnd(20);

        box.Append(MakeMutedLabel("Learned terms bias Whisper. Exact replacements change only whole words or phrases and never cascade."));

        var termsBuf = Gtk.TextBuffer.New(null);
        termsBuf.SetText(string.Join('\n', store.Preferences.DictionaryTerms), -1);
        var termsView = Gtk.TextView.NewWithBuffer(termsBuf);
        termsView.SetWrapMode(Gtk.WrapMode.WordChar);
        var termsScroll = Gtk.ScrolledWindow.New();
        termsScroll.SetMinContentHeight(96);
        termsScroll.SetChild(termsView);
        box.Append(termsScroll);

        var termsStatus = MakeSmallMutedLabel("");
        var saveTermsBtn = Gtk.Button.NewWithLabel("Save learned terms");
        saveTermsBtn.AddCssClass("pflow-btn");
        saveTermsBtn.SetHalign(Gtk.Align.Start);
        saveTermsBtn.OnClicked += (_, _) => {
            termsBuf.GetBounds(out var s, out var e);
            string raw = termsBuf.GetText(s, e, false) ?? "";
            var previous = store.Preferences.DictionaryTerms;
            store.Preferences.DictionaryTerms = raw.Split('\n')
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (SavePreferences()) {
                termsStatus.SetLabel($"Saved {store.Preferences.DictionaryTerms.Count} learned terms.");
            } else {
                store.Preferences.DictionaryTerms = previous;
                termsStatus.SetLabel("Settings were not saved.");
            }
        };
        box.Append(saveTermsBtn);
        box.Append(termsStatus);

        var swapHeading = Gtk.Label.New("HEARD → WRITE");
        swapHeading.AddCssClass("pflow-section-heading");
        swapHeading.SetXalign(0);
        box.Append(swapHeading);

        var listBox = Gtk.ListBox.New();
        listBox.SetSelectionMode(Gtk.SelectionMode.Single);
        var listScroll = Gtk.ScrolledWindow.New();
        listScroll.SetMinContentHeight(120);
        listScroll.SetChild(listBox);

        void RefreshList()
        {
            while (listBox.GetFirstChild() is { } child) listBox.Remove(child);
            foreach (var entry in store.Preferences.DictionaryReplacements) {
                var lbl = Gtk.Label.New($"{entry.Heard} → {entry.Replacement}");
                lbl.SetXalign(0);
                lbl.SetMarginTop(6);
                lbl.SetMarginBottom(6);
                lbl.SetMarginStart(8);
                listBox.Append(lbl);
            }
        }
        RefreshList();
        box.Append(listScroll);

        var heardEntry = Gtk.Entry.New();
        heardEntry.SetPlaceholderText("Heard");
        var replaceEntry = Gtk.Entry.New();
        replaceEntry.SetPlaceholderText("Replace with");
        box.Append(MakeSmallMutedLabel("Heard"));
        box.Append(heardEntry);
        box.Append(MakeSmallMutedLabel("Replace with"));
        box.Append(replaceEntry);

        var btnRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        var addBtn = Gtk.Button.NewWithLabel("Save replacement");
        addBtn.AddCssClass("pflow-accent-btn");
        addBtn.OnClicked += (_, _) => {
            string h = (heardEntry.GetText() ?? "").Trim();
            string r = (replaceEntry.GetText() ?? "").Trim();
            if (h.Length == 0 || r.Length == 0) return;
            var previous = store.Preferences.DictionaryReplacements
                .Select(x => new DictionaryEntry { Heard = x.Heard, Replacement = x.Replacement })
                .ToList();
            var existing = store.Preferences.DictionaryReplacements.FirstOrDefault(x => x.Heard.Equals(h, StringComparison.OrdinalIgnoreCase));
            if (existing == null) store.Preferences.DictionaryReplacements.Insert(0, new() { Heard = h, Replacement = r });
            else existing.Replacement = r;
            if (!SavePreferences()) {
                store.Preferences.DictionaryReplacements = previous;
                return;
            }
            heardEntry.SetText("");
            replaceEntry.SetText("");
            RefreshList();
        };

        var delBtn = Gtk.Button.NewWithLabel("Delete selected replacement");
        delBtn.AddCssClass("pflow-btn");
        delBtn.OnClicked += (_, _) => {
            var sel = listBox.GetSelectedRow();
            if (sel == null) return;
            int idx = sel.GetIndex();
            if (idx >= 0 && idx < store.Preferences.DictionaryReplacements.Count) {
                var removed = store.Preferences.DictionaryReplacements[idx];
                store.Preferences.DictionaryReplacements.RemoveAt(idx);
                if (!SavePreferences()) {
                    store.Preferences.DictionaryReplacements.Insert(idx, removed);
                    return;
                }
                RefreshList();
            }
        };

        btnRow.Append(addBtn);
        btnRow.Append(delBtn);
        box.Append(btnRow);
        return box;
    }

    static Gtk.Button ReportButton(string title, Action click)
    {
        var button = Gtk.Button.NewWithLabel(title);
        button.AddCssClass("pflow-btn");
        button.SetHalign(Gtk.Align.Start);
        button.OnClicked += (_, _) => click();
        return button;
    }

    Gtk.Widget BuildReportSection()
    {
        var (container, body) = CreateSection("REPORT TEMPLATES");
        var prefs = store.Preferences;
        var installed = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        AddSwitch(installed, TemplateAvailability.UseLocalAISwitchTitle, TemplateAvailability.UseLocalAISwitchLine,
            prefs.UseLocalAI, enabled => {
                if (!reports.SetEnabled(prefs, enabled, SavePreferences)) return false;
                RefreshTemplateSubtitle();
                return true;
            });
        var missing = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        missing.Append(MakeTitleLabel("Local AI model · 2.5 GB"));
        var missingLine = MakeMutedLabel("");
        missing.Append(missingLine);
        var status = MakeSmallMutedLabel("");
        var progress = Gtk.ProgressBar.New();
        var download = Gtk.Button.NewWithLabel("Download");
        download.AddCssClass("pflow-btn");
        download.SetHalign(Gtk.Align.Start);
        var cancel = ReportButton("Cancel", () => modelDownload?.Cancel());
        download.OnClicked += (_, _) => Start();
        missing.Append(download);
        missing.Append(progress);
        missing.Append(cancel);
        missing.Append(status);
        body.Append(installed);
        body.Append(missing);
        void Refresh()
        {
            bool ready = reports.Availability(prefs).FilesPresent;
            installed.SetVisible(ready);
            missing.SetVisible(!ready);
            missingLine.SetLabel(reports.UnavailableStatus);
            download.SetVisible(reports.EngineInstalled && !reports.Downloading);
            progress.SetVisible(reports.Downloading);
            cancel.SetVisible(reports.Downloading);
            if (!reports.EngineInstalled) status.SetLabel("Reinstall pFlow to get the text engine.");
        }
        refreshReportSection = Refresh;
        void Post(Action update) => GLib.Functions.IdleAdd(0, () => {
            if (!disposed) update();
            return false;
        });
        async void Start()
        {
            if (reports.Downloading) return;
            modelDownload = new CancellationTokenSource();
            status.SetLabel(LinuxReports.DownloadStatus(0));
            progress.SetFraction(0);
            var updates = new Progress<double>(n => Post(() => {
                if (!reports.Downloading) return;
                progress.SetFraction(n);
                status.SetLabel(LinuxReports.DownloadStatus(n));
            }));
            string note = "";
            try {
                var task = reports.Download(updates, modelDownload.Token);
                Refresh();
                await task;
            } catch (OperationCanceledException) { note = "Download canceled."; }
              catch { note = "Download failed. Try again."; }
            Post(() => {
                modelDownload?.Dispose();
                modelDownload = null;
                status.SetLabel(note);
                Refresh();
                RefreshTemplateSubtitle();
                refreshTemplatesPage?.Invoke();
            });
        }
        Refresh();
        return container;
    }

    void OnReportAvailabilityChanged() => GLib.Functions.IdleAdd(0, () => {
        if (disposed) return false;
        refreshReportSection?.Invoke();
        RefreshTemplateSubtitle();
        refreshTemplatesPage?.Invoke();
        return false;
    });

    internal static (Gtk.Box Page, Action Refresh) BuildTemplatesPage(
        Preferences prefs, LinuxReports reports, Func<bool> savePreferences, Action showHome, Action refreshSubtitle)
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        box.SetMarginTop(12);
        box.SetMarginBottom(20);
        box.SetMarginStart(20);
        box.SetMarginEnd(20);
        var getModel = ReportButton("Get the text model in Settings", showHome);
        box.Append(getModel);
        box.Append(MakeMutedLabel("For one take, say ‘Template’ and the name before you start."));
        var content = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        box.Append(content);
        bool editing = false;
        void Clear()
        {
            while (content.GetFirstChild() is { } c) content.Remove(c);
        }
        void Choices(bool tryClear = true)
        {
            editing = false;
            if (tryClear && reports.ClearUnavailable(prefs, savePreferences))
                refreshSubtitle();
            Clear();
            Gtk.CheckButton? first = null;
            var current = MakeBodyLabel("");
            void Update() => current.SetLabel("In use: " + (prefs.Templates.FirstOrDefault(t => t.Id == prefs.ActiveTemplateId)?.Name ?? "Plain dictation"));
            void AddChoice(string label, DictationTemplate? tpl)
            {
                var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 6);
                var radio = Gtk.CheckButton.NewWithLabel(label);
                radio.SetHexpand(true);
                if (first == null) first = radio;
                else radio.SetGroup(first);
                radio.SetActive(prefs.ActiveTemplateId == tpl?.Id);
                var availability = reports.Availability(prefs);
                radio.SetSensitive(TemplateAvailability.CanChoose(tpl, availability));
                radio.OnToggled += (_, _) => {
                    if (!radio.GetActive()) return;
                    if (!TemplateAvailability.CanChoose(tpl, reports.Availability(prefs))) { Choices(); return; }
                    var previous = prefs.ActiveTemplateId;
                    prefs.ActiveTemplateId = tpl?.Id;
                    if (!savePreferences()) { prefs.ActiveTemplateId = previous; Choices(tryClear: false); return; }
                    Update();
                    refreshSubtitle();
                };
                row.Append(radio);
                if (tpl != null) row.Append(ReportButton("Edit", () => Edit(tpl)));
                content.Append(row);
                if (TemplateAvailability.UnavailableReason(tpl, availability) is { } why)
                    content.Append(MakeSmallMutedLabel(why));
            }
            AddChoice("Plain dictation", null);
            foreach (var template in prefs.Templates) AddChoice(template.Name, template);
            Update();
            content.Append(current);
            content.Append(ReportButton("New template", () => Edit(null)));
        }
        void Edit(DictationTemplate? original)
        {
            editing = true;
            Clear();
            content.Append(BuildReportEditor(original, updated => {
                var before = prefs.Templates;
                prefs.Templates = original == null ? [.. before, updated]
                    : before.Select(t => t.Id == updated.Id ? updated : t).ToList();
                if (!savePreferences()) { prefs.Templates = before; return false; }
                refreshSubtitle();
                Choices();
                return true;
            }, () => Choices()));
        }
        void RefreshPage()
        {
            getModel.SetVisible(!reports.Availability(prefs).FilesPresent);
            if (!editing) Choices();
        }
        RefreshPage();
        return (box, RefreshPage);
    }

    internal static Gtk.Box BuildReportEditor(DictationTemplate? original, Func<DictationTemplate, bool> save, Action cancel)
    {
        var editor = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        static Gtk.TextView Field(Gtk.Box parent, string label, string value, int rows)
        {
            var view = Gtk.TextView.New();
            view.SetTooltipText(label);
            view.SetWrapMode(Gtk.WrapMode.WordChar);
            view.SetTopMargin(6);
            view.SetBottomMargin(6);
            view.SetLeftMargin(10);
            view.SetRightMargin(10);
            view.GetBuffer().SetText(value, -1);
            var scroll = Gtk.ScrolledWindow.New();
            scroll.AddCssClass("pflow-text-field");
            scroll.SetOverflow(Gtk.Overflow.Hidden);
            scroll.SetMinContentHeight(rows * 24);
            scroll.SetChild(view);
            parent.Append(scroll);
            return view;
        }
        static string Read(Gtk.TextView view)
        {
            var buffer = view.GetBuffer();
            buffer.GetBounds(out var start, out var end);
            return buffer.GetText(start, end, false).ReplaceLineEndings("\n").Trim();
        }
        editor.Append(MakeBodyLabel("Name"));
        var name = Gtk.Entry.New();
        name.SetText(original?.Name ?? "");
        editor.Append(name);
        editor.Append(MakeBodyLabel("Spoken names"));
        editor.Append(MakeSmallMutedLabel("One per line."));
        var spoken = Field(editor, "Spoken names", string.Join("\n", original?.VoiceTriggers ?? []), 2);
        editor.Append(MakeBodyLabel("Prompt"));
        var prompt = Field(editor, "Prompt", original?.Prompt ?? "", 4);
        editor.Append(MakeBodyLabel("Example reports"));
        var examples = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        editor.Append(examples);
        var fields = new List<Gtk.TextView>();
        void Add(string text) => fields.Add(Field(examples, $"Example report {fields.Count + 1}", text, 5));
        if (original?.Examples is { Count: > 0 } saved)
            foreach (var example in saved) Add(example);
        else Add("");
        editor.Append(ReportButton("Add example", () => { Add(""); fields[^1].GrabFocus(); }));
        var error = MakeSmallMutedLabel("");
        editor.Append(error);
        editor.Append(ReportButton("Save", () => {
            var aliases = Read(spoken).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var updated = (original ?? new DictationTemplate()).WithReport(name.GetText().Trim(), [.. aliases], Read(prompt),
                fields.Select(Read).Where(t => t.Length != 0).ToList());
            if (!updated.IsValid) {
                error.SetLabel("Enter a name, a prompt and at least one example report.");
                return;
            }
            if (!save(updated)) error.SetLabel("Template was not saved. Try again.");
        }));
        editor.Append(ReportButton("Cancel", cancel));
        return editor;
    }

    Gtk.Widget BuildHistoryPage()
    {
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        box.SetMarginTop(12);
        box.SetMarginBottom(20);
        box.SetMarginStart(20);
        box.SetMarginEnd(20);

        var search = Gtk.SearchEntry.New();
        search.SetPlaceholderText("Search past dictations");
        box.Append(search);

        var listBox = Gtk.ListBox.New();
        listBox.SetSelectionMode(Gtk.SelectionMode.Single);
        var listScroll = Gtk.ScrolledWindow.New();
        listScroll.SetMinContentHeight(170);
        listScroll.SetChild(listBox);
        box.Append(listScroll);

        var emptyLabel = MakeMutedLabel("No dictations yet. Your takes appear here.");
        box.Append(emptyLabel);

        var detailBuf = Gtk.TextBuffer.New(null);
        var detailView = Gtk.TextView.NewWithBuffer(detailBuf);
        detailView.SetEditable(false);
        detailView.SetWrapMode(Gtk.WrapMode.WordChar);
        var detailScroll = Gtk.ScrolledWindow.New();
        detailScroll.SetMinContentHeight(150);
        detailScroll.SetChild(detailView);
        box.Append(detailScroll);

        var statusLabel = MakeSmallMutedLabel("");
        box.Append(statusLabel);

        var btnRow = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        var copyBtn = Gtk.Button.NewWithLabel("Copy");
        copyBtn.AddCssClass("pflow-accent-btn");
        copyBtn.SetSensitive(false);
        var delBtn = Gtk.Button.NewWithLabel("Delete");
        delBtn.AddCssClass("pflow-btn");
        delBtn.SetSensitive(false);
        btnRow.Append(copyBtn);
        btnRow.Append(delBtn);
        box.Append(btnRow);

        IReadOnlyList<Transcript> visibleItems = [];
        Transcript? selected = null;

        void Refresh()
        {
            string query = search.GetText() ?? "";
            visibleItems = LinuxHistoryFormatting.Filter(store.History, query);
            while (listBox.GetFirstChild() is { } c) listBox.Remove(c);
            foreach (var item in visibleItems) {
                var rowBox = Gtk.Box.New(Gtk.Orientation.Vertical, 2);
                rowBox.AddCssClass("pflow-history-row");
                var meta = MakeSmallMutedLabel(
                    LinuxHistoryFormatting.When(item.CreatedAt, DateTimeOffset.Now) + "  ·  " + LinuxHistoryFormatting.Status(item.InsertionStatus));
                var words = MakeBodyLabel(LinuxHistoryFormatting.Words(item.Text));
                words.SetEllipsize(Pango.EllipsizeMode.End);
                words.SetWrap(false);
                rowBox.Append(meta);
                rowBox.Append(words);
                listBox.Append(rowBox);
            }
            emptyLabel.SetLabel(LinuxHistoryFormatting.EmptyHistoryMessage(query));
            emptyLabel.SetVisible(visibleItems.Count == 0);
            selected = null;
            detailBuf.SetText("", -1);
            statusLabel.SetLabel("");
            StopHistoryCopiedTimer();
            copyBtn.SetLabel("Copy");
            copyBtn.SetSensitive(false);
            delBtn.SetSensitive(false);
        }

        listBox.OnRowSelected += (_, args) => {
            if (args.Row == null) return;
            int idx = args.Row.GetIndex();
            if (idx >= 0 && idx < visibleItems.Count) {
                selected = visibleItems[idx];
                detailBuf.SetText(selected.Text, -1);
                statusLabel.SetLabel(selected.InsertionStatus);
                StopHistoryCopiedTimer();
                copyBtn.SetLabel("Copy");
                copyBtn.SetSensitive(true);
                delBtn.SetSensitive(true);
            }
        };

        search.OnSearchChanged += (_, _) => Refresh();

        copyBtn.OnClicked += (_, _) => {
            if (selected == null) return;
            string text = selected.Text;
            _ = copyToClipboard(text).ContinueWith(t => {
                bool ok = t.IsCompletedSuccessfully && t.Result;
                GLib.Functions.IdleAdd(0, () => {
                    if (disposed) return false;
                    StopHistoryCopiedTimer();
                    copyBtn.SetLabel(ok ? "Copied" : "Could not copy");
                    historyCopiedResetTimerId = GLib.Functions.TimeoutAdd(0, 1200, () => {
                        historyCopiedResetTimerId = 0;
                        if (!disposed) copyBtn.SetLabel("Copy");
                        return false;
                    });
                    return false;
                });
            });
        };

        delBtn.OnClicked += (_, _) => {
            if (selected == null) return;
            try {
                store.Delete(selected.Id);
            } catch (Exception ex) {
                ShowErrorDialog("History was not updated", ex.Message);
                return;
            }
            Refresh();
        };

        Refresh();
        return box;
    }

    Gtk.Widget BuildStatisticsPage()
    {
        var stats = UsageStatistics.From(store.History, DateOnly.FromDateTime(DateTime.Today));
        var box = Gtk.Box.New(Gtk.Orientation.Vertical, 10);
        box.SetMarginTop(14);
        box.SetMarginBottom(20);
        box.SetMarginStart(20);
        box.SetMarginEnd(20);

        var kpis = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        kpis.SetHomogeneous(true);
        foreach (var (caption, val) in new[] {
            ("Words dictated", stats.Total.Words.ToString("N0")),
            ("Dictations", stats.Total.Dictations.ToString("N0")),
            ("Time tracked", LinuxHistoryFormatting.UsageTime(stats.Total)),
            ("WPM tracked", LinuxHistoryFormatting.Pace(stats.Total)),
        }) {
            var col = Gtk.Box.New(Gtk.Orientation.Vertical, 3);
            var num = Gtk.Label.New(val);
            num.AddCssClass("pflow-stat-number");
            num.SetXalign(0);
            var cap = MakeSmallMutedLabel(caption);
            col.Append(num);
            col.Append(cap);
            kpis.Append(col);
        }
        box.Append(kpis);

        var dailyHeading = Gtk.Label.New("DAILY ACTIVITY");
        dailyHeading.AddCssClass("pflow-section-heading");
        dailyHeading.SetXalign(0);
        box.Append(dailyHeading);

        var chart = Gtk.DrawingArea.New();
        chart.SetSizeRequest(380, 140);
        chart.SetContentHeight(140);
        chart.SetDrawFunc((_, cr, w, h) => DrawUsageChart(cr.Handle.DangerousGetHandle(), w, h, stats.RecentDays));
        box.Append(chart);

        box.Append(MakeSmallMutedLabel("Last 7 calendar days · words per day"));
        box.Append(MakeSmallMutedLabel(LinuxHistoryFormatting.TimingNote(stats.Total)));

        box.Append(BuildUsageTable(stats.ActiveDays.Select(d => (d.Date.ToString("MMM d, yyyy"), d.Totals))));
        box.Append(MakeSmallMutedLabel("Most recent 30 active days"));

        var appHeading = Gtk.Label.New("BY APP · ALL TIME");
        appHeading.AddCssClass("pflow-section-heading");
        appHeading.SetXalign(0);
        box.Append(appHeading);
        box.Append(BuildUsageTable(stats.Applications.Select(a => (a.Name, a.Totals))));

        box.Append(MakeSmallMutedLabel("Statistics come from saved history on this computer. Deleting a dictation removes it from these totals."));
        return box;
    }

    void DrawUsageChart(nint cr, int width, int height, IReadOnlyList<DailyUsage> days)
    {
        if (cr == 0 || days.Count == 0 || width <= 60 || height <= 40) return;
        var tokens = LinuxTheme.Resolve(store.Preferences, systemPrefersLight);
        var border = RgbColor.Parse(tokens.Border);
        int maxWords = Math.Max(1, days.Max(d => d.Totals.Words));

        double left = 8, right = width - 8, top = 12, bottom = height - 22;
        cairo_set_source_rgba(cr, border.Rf, border.Gf, border.Bf, 0.7);
        cairo_set_line_width(cr, 1.0);
        for (int i = 0; i <= 3; i++) {
            double y = bottom - (bottom - top) * i / 3.0;
            cairo_move_to(cr, left, y);
            cairo_line_to(cr, right, y);
            cairo_stroke(cr);
        }

        double slot = (right - left) / days.Count;
        nint pat = WaveformCairo.CreateHorizontalGradient(left, right, tokens.GradientStops, 1.0);
        cairo_set_source(cr, pat);
        for (int i = 0; i < days.Count; i++) {
            int words = days[i].Totals.Words;
            if (words <= 0) continue;
            double barH = Math.Max(3, (bottom - top) * words / maxWords);
            double barW = Math.Min(22, slot * 0.52);
            double x = left + slot * (i + 0.5) - barW / 2.0;
            WaveformCairo.RoundedRectPath(cr, x, bottom - barH, barW, barH, 3);
            cairo_fill(cr);
        }
        cairo_pattern_destroy(pat);
    }

    static Gtk.Widget BuildUsageTable(IEnumerable<(string Name, Usage Totals)> rows)
    {
        var grid = Gtk.Grid.New();
        grid.SetColumnSpacing(12);
        grid.SetRowSpacing(6);
        string[] headers = ["Day / app", "Words", "Time", "WPM"];
        for (int c = 0; c < headers.Length; c++) {
            var h = MakeSmallMutedLabel(headers[c]);
            h.SetXalign(c == 0 ? 0 : 1);
            if (c == 0) h.SetHexpand(true);
            grid.Attach(h, c, 0, 1, 1);
        }
        int r = 1;
        foreach (var (name, usage) in rows) {
            var c0 = MakeBodyLabel(name); c0.SetXalign(0); c0.SetHexpand(true);
            var c1 = MakeBodyLabel(usage.Words.ToString("N0")); c1.SetXalign(1);
            var c2 = MakeBodyLabel(LinuxHistoryFormatting.UsageTime(usage)); c2.SetXalign(1);
            var c3 = MakeBodyLabel(LinuxHistoryFormatting.Pace(usage)); c3.SetXalign(1);
            grid.Attach(c0, 0, r, 1, 1);
            grid.Attach(c1, 1, r, 1, 1);
            grid.Attach(c2, 2, r, 1, 1);
            grid.Attach(c3, 3, r, 1, 1);
            r++;
        }
        if (r == 1) {
            grid.Attach(MakeMutedLabel("No dictations yet."), 0, 1, 4, 1);
        }
        return grid;
    }

    void AddCheck(Gtk.Box parent, string label, string note, bool initial, Action<bool> onChanged) =>
        AddSwitch(parent, label, note, initial, next => {
            onChanged(next);
            if (SavePreferences()) return true;
            onChanged(!next);
            return false;
        });

    internal static void AddSwitch(Gtk.Box parent, string label, string note, bool initial, Func<bool, bool> save)
    {
        var row = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        row.SetMarginTop(6);
        var title = Gtk.Label.New(label);
        title.AddCssClass("pflow-title");
        title.SetXalign(0);
        title.SetHexpand(true);
        var state = Gtk.Label.New(initial ? "On" : "Off");
        var toggle = Gtk.Switch.New();
        toggle.SetActive(initial);
        toggle.OnStateSet += (_, args) => {
            // SetActive also emits state-set. Ignore the nested rollback
            // signal so a rejected write never makes a second save attempt.
            if (args.State == initial) return true;
            if (!save(args.State)) {
                toggle.SetActive(initial);
                return true;
            }
            initial = args.State;
            state.SetLabel(args.State ? "On" : "Off");
            return false;
        };
        row.Append(title);
        row.Append(state);
        row.Append(toggle);
        parent.Append(row);
        parent.Append(MakeMutedLabel(note));
    }

    (Gtk.Box Container, Gtk.Box Body) CreateSection(string heading)
    {
        var wrap = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
        wrap.SetMarginBottom(14);
        var lbl = Gtk.Label.New(heading);
        lbl.AddCssClass("pflow-section-heading");
        lbl.SetXalign(0);
        var card = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        card.AddCssClass("pflow-card");
        wrap.Append(lbl);
        wrap.Append(card);
        return (wrap, card);
    }

    void SyncSegmentVisuals()
    {
        foreach (var (k, b) in themeButtons) SetActiveClass(b, store.Preferences.Theme == k);
        foreach (var (k, b) in paletteButtons) SetActiveClass(b, store.Preferences.Palette == k);
        foreach (var (k, b) in waveButtons) SetActiveClass(b, store.Preferences.Waveform == k);
        customColorsRow?.SetVisible(store.Preferences.Palette == "custom");
    }

    static void SetActiveClass(Gtk.Widget widget, bool active)
    {
        if (active) widget.AddCssClass("active");
        else widget.RemoveCssClass("active");
    }

    bool SavePreferences()
    {
        try {
            LinuxSettingsStore.SavePreferences(store, hasAltGr);
            return true;
        } catch (Exception ex) {
            ShowErrorDialog("Settings were not saved", ex.Message);
            return false;
        }
    }

    void ShowErrorDialog(string title, string detail)
    {
        try {
            var dlg = Gtk.AlertDialog.NewWithProperties([]);
            dlg.SetMessage(title);
            dlg.SetDetail(detail);
            dlg.Show(window);
        } catch { }
    }

    void StopHistoryCopiedTimer()
    {
        if (historyCopiedResetTimerId != 0) {
            try { GLib.Functions.SourceRemove(historyCopiedResetTimerId); } catch { }
            historyCopiedResetTimerId = 0;
        }
    }

    void SaveAndApplyAppearance()
    {
        SavePreferences();
        SyncSegmentVisuals();
        onAppearanceChanged();
        foreach (var d in themedDrawings) d.QueueDraw();
    }

    string CurrentTemplateSubtitle()
    {
        var active = store.Preferences.Templates.FirstOrDefault(t => t.Id == store.Preferences.ActiveTemplateId);
        string? name = TemplateAvailability.CanChoose(active, reports.Availability(store.Preferences)) ? active?.Name : null;
        return SettingsCopy.Shared.Pages.Templates.Subtitle(name);
    }

    void RefreshTemplateSubtitle() => templateSubtitleLabel?.SetLabel(CurrentTemplateSubtitle());

    static Gtk.Label MakeBodyLabel(string text)
    {
        var l = Gtk.Label.New(text);
        l.AddCssClass("pflow-body");
        l.SetWrap(true);
        l.SetXalign(0);
        return l;
    }

    static Gtk.Label MakeMutedLabel(string text)
    {
        var l = Gtk.Label.New(text);
        l.AddCssClass("pflow-muted");
        l.SetWrap(true);
        l.SetXalign(0);
        return l;
    }

    static Gtk.Label MakeSmallMutedLabel(string text)
    {
        var l = Gtk.Label.New(text);
        l.AddCssClass("pflow-small-muted");
        l.SetWrap(true);
        l.SetXalign(0);
        return l;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        reports.AvailabilityChanged -= OnReportAvailabilityChanged;
        modelDownload?.Cancel();
        CancelKeyLearn();
        StopHistoryCopiedTimer();
        try { window.Destroy(); } catch { }
    }

    const string CairoLib = "libcairo.so.2";
    [DllImport(CairoLib)] static extern void cairo_set_source_rgba(nint cr, double r, double g, double b, double a);
    [DllImport(CairoLib)] static extern void cairo_set_source(nint cr, nint pattern);
    [DllImport(CairoLib)] static extern void cairo_set_line_width(nint cr, double width);
    [DllImport(CairoLib)] static extern void cairo_move_to(nint cr, double x, double y);
    [DllImport(CairoLib)] static extern void cairo_line_to(nint cr, double x, double y);
    [DllImport(CairoLib)] static extern void cairo_stroke(nint cr);
    [DllImport(CairoLib)] static extern void cairo_fill(nint cr);
    [DllImport(CairoLib)] static extern void cairo_pattern_destroy(nint pattern);
}
