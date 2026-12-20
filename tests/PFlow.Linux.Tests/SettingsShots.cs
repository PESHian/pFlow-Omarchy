using System.Diagnostics;
using System.Runtime.Versioning;
using PFlow.Core;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;
using PFlow.Linux.UI;

namespace PFlow.Linux.Tests;

[SupportedOSPlatform("linux")]
static class SettingsShots
{
    sealed class StaticGnomeMonitor(GnomeInputSourceStatus status) : IGnomeInputSourceMonitor
    {
        public GnomeInputSourceStatus Current => status;
        public event Action<GnomeInputSourceStatus>? StatusChanged { add { } remove { } }
        public void Start() { }
        public GnomeInputSourceStatus Refresh() => status;
        public void Dispose() { }
    }

    internal static void RunGtkChecks(Action<string, bool, string?> check,
        string? shotDir = null, string? prefix = null, string theme = "dark", int width = 470, int height = 820, bool warnings = false)
    {
        string root = Directory.CreateTempSubdirectory("pflow-settings-gtk-").FullName;
        try {
            var env = new Dictionary<string, string?> {
                ["HOME"] = Path.Combine(root, "home"),
                ["XDG_CONFIG_HOME"] = Path.Combine(root, "cfg"),
                ["XDG_DATA_HOME"] = Path.Combine(root, "data"),
                ["XDG_STATE_HOME"] = Path.Combine(root, "state"),
            };
            Directory.CreateDirectory(env["HOME"]!);
            Directory.CreateDirectory(env["XDG_CONFIG_HOME"]!);
            var paths = new LinuxPaths(LinuxAppIdentity.Release, k => env.GetValueOrDefault(k), AppContext.BaseDirectory);
            paths.EnsurePrivateDirectories();
            var store = LinuxSettingsStore.Open(paths.ConfigDirectory);
            store.Preferences.Theme = theme;
            store.Preferences.Language = "en";
            store.Preferences.SpeechListener = SpeechListeners.Parakeet;
            store.Preferences.ListenerNoticeSeen = true;
            store.Preferences.TroubleshootingLog = warnings;
            LinuxSettingsStore.SavePreferences(store);

            var files = new ListenerFiles(Path.Combine(root, "models"), Path.Combine(root, "user"), Path.Combine(root, "shared"));
            var packs = warnings ? new[] { ListenerPack.Base } : [ListenerPack.Base, ListenerPack.Small, ListenerPack.Parakeet];
            foreach (var pack in packs) {
                string folder = files.Account.Folder(pack);
                Directory.CreateDirectory(folder);
                foreach (var file in pack.Files) {
                    using var f = File.Create(Path.Combine(folder, file.FileName));
                    f.SetLength(file.Bytes);
                }
            }
            using var speech = new LinuxSpeechManager(
                _ => warnings ? throw new FileNotFoundException() : Task.FromResult<IParakeetEngine>(new Program.FakeParakeet(_ => "")),
                (_, _) => warnings ? throw new FileNotFoundException() : Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "")),
                "X64",
                startBase: _ => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "")));
            var listeners = new ListenerSession(store, files, speech, action => action(), () => LinuxSettingsStore.SavePreferences(store), default);
            listeners.Scan().GetAwaiter().GetResult();
            if (!warnings) {
                listeners.Open();
                listeners.Offer = false;
            }

            var log = TroubleshootingLog.Start(paths.StateDirectory, on: warnings, new DiagnosticRecorder());
            var gnome = warnings
                ? new StaticGnomeMonitor(new GnomeInputSourceStatus(IsAdded: false, IsActive: false, ActiveSourceId: "xkb:us", Available: true))
                : null;
            string? mark = Path.Combine(AppContext.BaseDirectory, "Assets", "PeshMark.png");
            if (!File.Exists(mark)) mark = null;

            using var app = Gtk.Application.New("dev.pesh.pflow.tests.shots", Gio.ApplicationFlags.NonUnique);
            SettingsWindow? win = null;
            app.OnActivate += (_, _) => {
                var css = Gtk.CssProvider.New();
                if (Gdk.Display.GetDefault() is { } display) {
                    Gtk.StyleContext.AddProviderForDisplay(display, css, 800);
                }
                string baseCss = LinuxTheme.LoadBaseCss(AppContext.BaseDirectory);
                css.LoadFromString(LinuxTheme.BuildCss(store.Preferences, theme == "light", baseCss));

                win = new SettingsWindow(
                    app, store, paths,
                    warnings ? LinuxSessionKind.GnomeWayland : LinuxSessionKind.HyprlandWlroots,
                    keyTrigger: null, gnomeMonitor: gnome, troubleshootingLog: log, listeners: listeners,
                    hasAltGr: false, isBusy: () => false,
                    keyHelperStatus: () => warnings ? "Key helper offline — check pflow-keyd." : PFlowLinuxApp.KeyHelperConnected,
                    copyToClipboard: _ => Task.FromResult(true),
                    onAppearanceChanged: () => { },
                    onTroubleshootingToggled: _ => { },
                    peshMarkPath: mark);
                win.Window.SetDefaultSize(width, height);
                win.Window.SetSizeRequest(width, height);
                win.Present();

                GLib.Functions.TimeoutAdd(0, 350, () => {
                    try {
                        VerifyRenderedWindow(win.Window, width, warnings, check);
                        if (shotDir != null && prefix != null) {
                            CaptureScrolled(win.Window, shotDir, prefix, () => {
                                win.Window.Close();
                                app.Quit();
                            });
                            return false;
                        }
                    } finally {
                        if (shotDir == null) {
                            win.Window.Close();
                            app.Quit();
                        }
                    }
                    return false;
                });
            };
            app.RunWithSynchronizationContext(null);
            win?.Dispose();
        } finally {
            Directory.Delete(root, true);
        }
    }

    static void VerifyRenderedWindow(Gtk.Window window, int width, bool warnings, Action<string, bool, string?> check)
    {
        var scroll = FindFirst<Gtk.ScrolledWindow>(window);
        check("Rendered Settings window has home ScrolledWindow", scroll != null, null);
        if (scroll == null) return;
        var root = scroll.GetChild();
        if (root is Gtk.Viewport vp) root = vp.GetChild();
        check("Rendered Settings home root box exists", root is Gtk.Box, null);
        if (root is not Gtk.Box homeBox) return;

        var copy = SettingsCopy.Shared;
        var allLabels = new List<string>();
        int overflowCount = 0;
        string? firstOverflow = null;
        Gtk.Widget? appearanceSection = null;
        Gtk.Widget? speechSection = null;

        for (var child = homeBox.GetFirstChild(); child != null; child = child.GetNextSibling()) {
            if (!child.GetVisible()) continue;
            var texts = CollectVisibleLabelTexts(child);
            allLabels.AddRange(texts);
            if (texts.Any(t => t.Equals(copy.Sections.Appearance, StringComparison.OrdinalIgnoreCase)))
                appearanceSection = child;
            if (texts.Any(t => t.Equals(copy.Sections.Speech, StringComparison.OrdinalIgnoreCase)))
                speechSection = child;
            foreach (var w in WalkWidgets(child)) {
                if (!w.GetVisible()) continue;
                int allocW = w.GetWidth();
                if (allocW > width) {
                    overflowCount++;
                    firstOverflow ??= $"{w.GetType().Name} width={allocW} > {width}";
                }
            }
        }

        check($"Rendered Settings fits within {width}px with no horizontal overflow", overflowCount == 0, firstOverflow);
        check("Rendered Appearance card has zero muted help labels",
            appearanceSection != null && !WalkWidgets(appearanceSection).Any(w => w.GetVisible() && w.HasCssClass("pflow-muted")), null);

        string joined = string.Join("\n", allLabels);
        check("Rendered Settings hides legacy wordy copy",
            !joined.Contains("Colors follow you", StringComparison.Ordinal) &&
            !joined.Contains("Processing time", StringComparison.Ordinal) &&
            !joined.Contains("system default input", StringComparison.Ordinal) &&
            !joined.Contains("Double-tap within 300", StringComparison.Ordinal), null);
        check("Rendered Privacy card discloses failed-recording retention",
            joined.Contains("Recordings are deleted after processing. If pFlow can't turn one into words, it keeps it so you can try again, until you delete it or quit pFlow.", StringComparison.Ordinal), null);

        bool helperShown = joined.Contains("Key helper", StringComparison.Ordinal);
        check("Key helper status is shown only when it is a warning", helperShown == warnings, $"shown={helperShown} warnings={warnings}");

        if (!warnings && speechSection != null) {
            // Count rendered words inside Speech card (excluding section header, counting dropdown selected item as "English").
            var speechWords = new List<string>();
            foreach (var w in WalkWidgets(speechSection)) {
                if (!w.GetVisible()) continue;
                if (w is Gtk.DropDown) { speechWords.Add("English"); continue; }
                if (IsInside<Gtk.DropDown>(w)) continue;
                if (w is Gtk.Label lbl && !lbl.HasCssClass("pflow-section-header")) {
                    string text = lbl.GetLabel() ?? "";
                    if (text.Length > 0) speechWords.Add(text);
                }
            }
            int count = speechWords.Sum(SettingsCopy.CountWords);
            check("Rendered Speech card word count stays within shared limit",
                count <= copy.WordLimits.SpeechCard, $"{count}/{copy.WordLimits.SpeechCard}: {string.Join(" | ", speechWords)}");
        }
    }

    static void CaptureScrolled(Gtk.Window window, string shotDir, string prefix, Action done)
    {
        Directory.CreateDirectory(shotDir);
        var scroll = FindFirst<Gtk.ScrolledWindow>(window)!;
        var vadj = scroll.GetVadjustment()!;
        double upper = vadj.GetUpper();
        double page = vadj.GetPageSize();
        double max = Math.Max(0, upper - page);
        var stops = new (string Name, double Value)[] {
            ("top", 0),
            ("mid", Math.Round(max / 2)),
            ("bot", max),
        };
        int idx = 0;
        void CaptureNext()
        {
            if (idx >= stops.Length) { done(); return; }
            var (name, pos) = stops[idx++];
            vadj.SetValue(pos);
            GLib.Functions.TimeoutAdd(0, 260, () => {
                int scale = Math.Max(1, window.GetScaleFactor());
                int w = window.GetWidth() * scale;
                int h = window.GetHeight() * scale;
                string outPath = Path.Combine(shotDir, $"{prefix}-{name}.png");
                using var proc = Process.Start(new ProcessStartInfo("import") {
                    ArgumentList = { "-window", "root", "-crop", $"{w}x{h}+0+0", "+repage", outPath }
                })!;
                proc.WaitForExit();
                CaptureNext();
                return false;
            });
        }
        CaptureNext();
    }

    static T? FindFirst<T>(Gtk.Widget root) where T : Gtk.Widget
        => WalkWidgets(root).OfType<T>().FirstOrDefault();

    static bool IsInside<T>(Gtk.Widget widget) where T : Gtk.Widget
    {
        for (var p = widget.GetParent(); p != null; p = p.GetParent())
            if (p is T) return true;
        return false;
    }

    static IEnumerable<Gtk.Widget> WalkWidgets(Gtk.Widget root)
    {
        yield return root;
        for (var c = root.GetFirstChild(); c != null; c = c.GetNextSibling()) {
            foreach (var d in WalkWidgets(c)) yield return d;
        }
    }

    static List<string> CollectVisibleLabelTexts(Gtk.Widget root)
    {
        var list = new List<string>();
        foreach (var w in WalkWidgets(root)) {
            if (!w.GetVisible() || IsInside<Gtk.DropDown>(w)) continue;
            if (w is Gtk.Label lbl) {
                string t = lbl.GetLabel() ?? "";
                if (t.Length > 0) list.Add(t);
            }
        }
        return list;
    }
}
