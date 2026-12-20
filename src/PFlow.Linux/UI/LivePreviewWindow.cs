using PFlow.Core;

namespace PFlow.Linux.UI;

/// Non-focusing floating Live Preview card shown on every session type when live text is on.
/// Uses gtk4-layer-shell on wlroots/Hyprland and X11OverrideOverlayWindow on X11 and GNOME Wayland
/// (via XWayland). Never takes focus, never moves, and never touches the app or clipboard while talking.
public sealed class LivePreviewWindow : IDisposable
{
    public const int CardWidth = 380;
    public const int CardHeight = 168;
    public const int BottomMarginPx = 62;
    const string DefaultNote = "Finished text lands once when you stop talking.";

    readonly Gtk.Window? window;
    readonly Gtk.Box? dot;
    readonly Gtk.Label? captionLabel;
    readonly Gtk.Label? wordsLabel;
    readonly X11OverrideOverlayWindow? x11Overlay;
    readonly object textSync = new();

    string captionText = "Listening";
    string wordsText = "";
    bool disposed;

    public bool IsVisible => x11Overlay != null ? x11Overlay.IsVisible : (window?.GetVisible() ?? false);

    public LivePreviewWindow(Gtk.Application app, string? peshMarkPath = null)
    {
        if (!GtkLayerShell.IsSupported()) {
            x11Overlay = new X11OverrideOverlayWindow(
                "pFlow Live Preview",
                CardWidth,
                CardHeight,
                BottomMarginPx,
                acceptClicks: false,
                drawCallback: DrawX11Card);
            return;
        }

        window = Gtk.Window.New();
        window.SetApplication(app);
        window.SetTitle("pFlow Live Preview");
        window.SetDecorated(false);
        window.SetResizable(false);
        window.SetFocusable(false);
        window.SetCanFocus(false);
        window.SetHideOnClose(true);
        window.SetDefaultSize(CardWidth, CardHeight);
        window.SetSizeRequest(CardWidth, CardHeight);
        window.AddCssClass("pflow-transparent-surface");

        GtkLayerShell.ConfigureOverlay(
            window.Handle.DangerousGetHandle(),
            "pflow-live-preview",
            BottomMarginPx,
            GtkLayerShell.KeyboardModeNone);

        var card = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        card.AddCssClass("pflow-floating-card");
        card.SetSizeRequest(CardWidth, CardHeight);

        var header = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        if (!string.IsNullOrEmpty(peshMarkPath) && File.Exists(peshMarkPath)) {
            var mark = Gtk.Image.NewFromFile(peshMarkPath);
            mark.SetPixelSize(16);
            mark.SetValign(Gtk.Align.Center);
            header.Append(mark);
        }

        dot = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        dot.AddCssClass("pflow-listening-dot");
        dot.SetValign(Gtk.Align.Center);
        header.Append(dot);

        captionLabel = Gtk.Label.New("Listening");
        captionLabel.AddCssClass("pflow-muted");
        captionLabel.SetXalign(0);
        captionLabel.SetHexpand(true);
        header.Append(captionLabel);

        var rule = Gtk.Box.New(Gtk.Orientation.Horizontal, 0);
        rule.AddCssClass("pflow-rule");

        wordsLabel = Gtk.Label.New("");
        wordsLabel.AddCssClass("pflow-live-words");
        wordsLabel.SetWrap(true);
        wordsLabel.SetWrapMode(Pango.WrapMode.WordChar);
        wordsLabel.SetLines(3);
        wordsLabel.SetEllipsize(Pango.EllipsizeMode.Start);
        wordsLabel.SetMaxWidthChars(42);
        wordsLabel.SetXalign(0);
        wordsLabel.SetYalign(1);
        wordsLabel.SetSizeRequest(CardWidth - 36, 80);
        wordsLabel.SetVexpand(false);

        var noteLabel = Gtk.Label.New(DefaultNote);
        noteLabel.AddCssClass("pflow-small-muted");
        noteLabel.SetWrap(true);
        noteLabel.SetXalign(0);

        card.Append(header);
        card.Append(rule);
        card.Append(wordsLabel);
        card.Append(noteLabel);

        window.SetChild(card);
    }

    public void Begin(string? listenerLabel = null)
    {
        string caption = string.IsNullOrWhiteSpace(listenerLabel) ? "Listening" : $"Listening · {listenerLabel}";
        lock (textSync) {
            captionText = caption;
            wordsText = "";
        }
        if (x11Overlay != null) {
            x11Overlay.RequestRedraw();
            return;
        }
        captionLabel?.SetLabel(caption);
        wordsLabel?.SetLabel("");
        dot?.RemoveCssClass("pflow-recording-dot");
        dot?.AddCssClass("pflow-listening-dot");
    }

    public void ShowText(string text)
    {
        string tail = LivePreviewText.Tail(text);
        lock (textSync) wordsText = tail;
        if (x11Overlay != null) {
            x11Overlay.RequestRedraw();
            return;
        }
        wordsLabel?.SetLabel(tail);
    }

    public void Finishing()
    {
        lock (textSync) captionText = "Finishing…";
        if (x11Overlay != null) {
            x11Overlay.RequestRedraw();
            return;
        }
        captionLabel?.SetLabel("Finishing…");
    }

    public void Reveal()
    {
        if (x11Overlay != null) {
            x11Overlay.Reveal();
            return;
        }
        window?.SetVisible(true);
    }

    public void Conceal()
    {
        if (x11Overlay != null) {
            x11Overlay.Conceal();
            return;
        }
        window?.SetVisible(false);
    }

    public void Clear()
    {
        if (x11Overlay != null) {
            x11Overlay.Conceal();
            Begin();
            return;
        }
        window?.SetVisible(false);
        Begin();
    }

    void DrawX11Card(nint cr)
    {
        string caption, words;
        lock (textSync) {
            caption = captionText;
            words = wordsText;
        }
        X11OverrideOverlayWindow.FillRect(cr, 0, 0, CardWidth, CardHeight, 0x0B / 255.0, 0x10 / 255.0, 0x14 / 255.0);
        X11OverrideOverlayWindow.StrokeRect(cr, 0.5, 0.5, CardWidth - 1.0, CardHeight - 1.0, 1.0, 0x25 / 255.0, 0x33 / 255.0, 0x40 / 255.0);
        X11OverrideOverlayWindow.FillCircle(cr, 20.0, 20.0, 4.0, 0x3D / 255.0, 0xE6 / 255.0, 0x85 / 255.0);
        X11OverrideOverlayWindow.DrawText(cr, 32.0, 12.0, CardWidth - 48, 1, "Sans 9.5", 0x9C / 255.0, 0xAA / 255.0, 0xB8 / 255.0, caption);
        X11OverrideOverlayWindow.FillRect(cr, 14.0, 34.0, CardWidth - 28.0, 1.0, 0x1D / 255.0, 0x28 / 255.0, 0x32 / 255.0);
        X11OverrideOverlayWindow.DrawText(cr, 16.0, 42.0, CardWidth - 32, 4, "Sans 10.5", 0xEE / 255.0, 0xF4 / 255.0, 0xF8 / 255.0, words, ellipsizeStart: true);
        X11OverrideOverlayWindow.DrawText(cr, 16.0, CardHeight - 24.0, CardWidth - 32, 1, "Sans 8.5", 0x7A / 255.0, 0x8A / 255.0, 0x99 / 255.0, DefaultNote);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { x11Overlay?.Dispose(); } catch { }
        try { window?.Destroy(); } catch { }
    }
}
