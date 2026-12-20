using System.Diagnostics;
using PFlow.Linux.Insertion;

namespace PFlow.Linux.UI;

public sealed record SetupBannerContent(
    bool Visible,
    string Title,
    string Body);

public static class SetupBannerModel
{
    public static SetupBannerContent FromStatus(GnomeInputSourceStatus? status)
    {
        if (status == null || !status.NeedsSetupBanner) {
            return new(Visible: false, Title: "", Body: "");
        }
        if (!status.Available) {
            return new(
                Visible: true,
                Title: "Could not check GNOME input sources",
                Body: "Select pFlow Dictation in Keyboard Settings to insert words. Until then, words copy to your clipboard.");
        }
        if (!status.IsAdded) {
            return new(
                Visible: true,
                Title: "Add pFlow Dictation in GNOME",
                Body: "Open Keyboard Settings, click +, and select pFlow Dictation to insert words.");
        }
        return new(
            Visible: true,
            Title: "Switch to pFlow Dictation",
            Body: "Pick pFlow Dictation in the top bar to insert words. Until then, words copy to your clipboard.");
    }
}

/// Banner shown at the top of Settings on GNOME Wayland when pFlow Dictation is not yet added or selected.
public sealed class SetupBanner
{
    readonly Gtk.Box root;
    readonly Gtk.Label titleLabel;
    readonly Gtk.Label bodyLabel;

    public Gtk.Widget Widget => root;

    public SetupBanner(IGnomeInputSourceMonitor? monitor)
    {
        root = Gtk.Box.New(Gtk.Orientation.Vertical, 8);
        root.AddCssClass("pflow-banner");
        root.SetMarginBottom(14);

        titleLabel = Gtk.Label.New("");
        titleLabel.AddCssClass("pflow-title");
        titleLabel.SetWrap(true);
        titleLabel.SetXalign(0);

        bodyLabel = Gtk.Label.New("");
        bodyLabel.AddCssClass("pflow-muted");
        bodyLabel.SetWrap(true);
        bodyLabel.SetXalign(0);

        var actions = Gtk.Box.New(Gtk.Orientation.Horizontal, 8);
        var openSettingsBtn = Gtk.Button.NewWithLabel("Open Keyboard Settings");
        openSettingsBtn.AddCssClass("pflow-accent-btn");
        openSettingsBtn.OnClicked += (_, _) => LaunchGnomeKeyboardSettings();

        var refreshBtn = Gtk.Button.NewWithLabel("Check again");
        refreshBtn.AddCssClass("pflow-btn");
        refreshBtn.OnClicked += (_, _) => {
            if (monitor == null) return;
            _ = Task.Run(() => {
                var status = monitor.Refresh();
                GLib.Functions.IdleAdd(0, () => {
                    Apply(status);
                    return false;
                });
            });
        };

        actions.Append(openSettingsBtn);
        actions.Append(refreshBtn);

        root.Append(titleLabel);
        root.Append(bodyLabel);
        root.Append(actions);

        Apply(monitor?.Current);
    }

    public void Apply(GnomeInputSourceStatus? status)
    {
        var model = SetupBannerModel.FromStatus(status);
        root.SetVisible(model.Visible);
        if (!model.Visible) return;
        titleLabel.SetLabel(model.Title);
        bodyLabel.SetLabel(model.Body);
    }

    static void LaunchGnomeKeyboardSettings()
    {
        try {
            Process.Start(new ProcessStartInfo("gnome-control-center", "keyboard") {
                UseShellExecute = false,
            });
        } catch { }
    }
}
