using System.Diagnostics;
using System.Globalization;
using System.Text;
using PFlow.Core;
using Tmds.DBus.Protocol;

namespace PFlow.Linux.UI;

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public int Packed => (R << 16) | (G << 8) | B;
    public string Hex => $"{R:X2}{G:X2}{B:X2}";
    public string CssHex => $"#{R:X2}{G:X2}{B:X2}";
    public double Rf => R / 255.0;
    public double Gf => G / 255.0;
    public double Bf => B / 255.0;

    public static RgbColor Parse(string hex)
    {
        int rgb = AccentColors.Parse(hex.TrimStart('#'));
        return FromPacked(rgb);
    }

    public static RgbColor FromPacked(int rgb) =>
        new((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
}

public sealed record LinuxPaletteTokens(
    bool IsLight,
    string Canvas,
    string Card,
    string Floating,
    string Input,
    string Border,
    string Segment,
    string Tile,
    string Hover,
    string Selection,
    string Text,
    string Muted,
    string Accent,
    string AccentInk,
    string AccentHover,
    string AccentPressed,
    string GlowPrimary,
    string GlowSecondary,
    string RecordingDot,
    string ListeningDot,
    IReadOnlyList<RgbColor> GradientStops,
    IReadOnlyList<RgbColor> CapsuleStops);

public static class LinuxTheme
{
    public const double MinimumLuminanceOnBlack = 0.10;
    public const string DefaultDarkAccent = "3DFF85";
    public const string DefaultLightAccent = "0E8F63";

    public static bool IsLight(Preferences preferences, bool systemPrefersLight) => preferences.Theme switch {
        "light" => true,
        "system" => systemPrefersLight,
        _ => false,
    };

    public static IReadOnlyList<RgbColor> PaletteStops(string palette, string? customAccent = null, string? waveBlend = null) =>
        palette switch {
            "aurora" => [RgbColor.Parse("4EE5B3"), RgbColor.Parse("65BFFF")],
            "solar" => [RgbColor.Parse("FFBB66"), RgbColor.Parse("FF7188")],
            "custom" => [
                RgbColor.Parse(ValidHex(customAccent, DefaultDarkAccent)),
                RgbColor.Parse(ValidHex(waveBlend, "52F0DD")),
            ],
            _ => [
                RgbColor.Parse("52F0DD"),
                RgbColor.Parse("3DFF85"),
                RgbColor.Parse("9DFF5C"),
                RgbColor.Parse("7C4DFF"),
            ],
        };

    public static RgbColor OnBlack(RgbColor color)
    {
        if (AccentColors.Luminance(color.Packed) >= MinimumLuminanceOnBlack) return color;
        double low = 0, high = 1;
        for (int i = 0; i < 20; i++) {
            double t = (low + high) / 2;
            int blended = AccentColors.Blend(color.Packed, AccentColors.White, t);
            if (AccentColors.Luminance(blended) >= MinimumLuminanceOnBlack) high = t;
            else low = t;
        }
        return RgbColor.FromPacked(AccentColors.Blend(color.Packed, AccentColors.White, high));
    }

    public static LinuxPaletteTokens Resolve(Preferences preferences, bool systemPrefersLight)
    {
        bool light = IsLight(preferences, systemPrefersLight);
        string palette = preferences.Palette ?? "pesh";
        string accentHex = palette switch {
            "aurora" => light ? "0D8A6E" : "4EE5B3",
            "solar" => light ? "C4511E" : "FFBB66",
            "custom" => ValidHex(preferences.CustomAccent ?? preferences.Accent, light ? DefaultLightAccent : DefaultDarkAccent),
            _ => light ? DefaultLightAccent : DefaultDarkAccent,
        };

        int accentPacked = AccentColors.Parse(accentHex);
        int inkPacked = AccentColors.Ink(accentPacked);
        string accentInk = !light && accentHex == DefaultDarkAccent
            ? "051109"
            : light && accentHex == DefaultLightAccent
                ? "FFFFFF"
                : AccentColors.Hex(inkPacked);
        var hover = AccentColors.Hover(accentPacked);
        var pressed = AccentColors.Pressed(accentPacked);

        var stops = PaletteStops(palette, preferences.CustomAccent ?? preferences.Accent, preferences.WaveBlend);
        var capsuleStops = stops.Select(OnBlack).ToArray();

        string glow1 = palette switch {
            "aurora" => light ? "rgba(78, 229, 179, 0.10)" : "rgba(78, 229, 179, 0.11)",
            "solar" => light ? "rgba(255, 187, 102, 0.10)" : "rgba(255, 187, 102, 0.11)",
            "custom" => Rgba(RgbColor.FromPacked(accentPacked), light ? 0.08 : 0.11),
            _ => light ? "rgba(36, 184, 154, 0.10)" : "rgba(82, 240, 221, 0.11)",
        };
        string glow2 = palette switch {
            "aurora" => "rgba(101, 191, 255, 0.07)",
            "solar" => "rgba(255, 113, 136, 0.07)",
            "custom" => Rgba(RgbColor.Parse(ValidHex(preferences.WaveBlend, "7C4DFF")), 0.07),
            _ => light ? "rgba(14, 143, 99, 0.05)" : "rgba(124, 77, 255, 0.08)",
        };

        return new LinuxPaletteTokens(
            IsLight: light,
            Canvas: light ? "#F2F6F8" : "#0B1014",
            Card: light ? "#FFFFFF" : "#131B22",
            Floating: light ? "#FFFFFF" : "#131B22",
            Input: light ? "#F7FAFB" : "#0E151B",
            Border: light ? "#CFDCE4" : "#253440",
            Segment: light ? "#E5EEF2" : "#0E151B",
            Tile: light ? "#EBF2F5" : "#18232C",
            Hover: light ? "#E6F0F4" : "#1A2731",
            Selection: light ? "#D4EFE5" : "#1B3B2E",
            Text: light ? "#131E26" : "#E4EEF4",
            Muted: light ? "#526675" : "#7F96A6",
            Accent: "#" + accentHex,
            AccentInk: "#" + accentInk,
            AccentHover: "#" + AccentColors.Hex(hover.Fill),
            AccentPressed: "#" + AccentColors.Hex(pressed.Fill),
            GlowPrimary: glow1,
            GlowSecondary: glow2,
            RecordingDot: "#E64A59",
            ListeningDot: light ? "#0E8F63" : "#3DFF85",
            GradientStops: stops,
            CapsuleStops: capsuleStops);
    }

    public static string BuildCss(Preferences preferences, bool systemPrefersLight, string baseCss)
    {
        var t = Resolve(preferences, systemPrefersLight);
        string gradient = BuildLinearGradient(t.GradientStops);
        var sb = new StringBuilder(baseCss.Length + 1024);
        sb.AppendLine($"@define-color pflow_canvas {t.Canvas};");
        sb.AppendLine($"@define-color pflow_card {t.Card};");
        sb.AppendLine($"@define-color pflow_floating {t.Floating};");
        sb.AppendLine($"@define-color pflow_input {t.Input};");
        sb.AppendLine($"@define-color pflow_border {t.Border};");
        sb.AppendLine($"@define-color pflow_segment {t.Segment};");
        sb.AppendLine($"@define-color pflow_tile {t.Tile};");
        sb.AppendLine($"@define-color pflow_hover {t.Hover};");
        sb.AppendLine($"@define-color pflow_selection {t.Selection};");
        sb.AppendLine($"@define-color pflow_text {t.Text};");
        sb.AppendLine($"@define-color pflow_muted {t.Muted};");
        sb.AppendLine($"@define-color pflow_accent {t.Accent};");
        sb.AppendLine($"@define-color pflow_accent_ink {t.AccentInk};");
        sb.AppendLine($"@define-color pflow_accent_hover {t.AccentHover};");
        sb.AppendLine($"@define-color pflow_accent_pressed {t.AccentPressed};");
        sb.AppendLine($"@define-color pflow_recording {t.RecordingDot};");
        sb.AppendLine($"@define-color pflow_listening {t.ListeningDot};");
        sb.AppendLine($"@define-color pflow_banner_bg {(t.IsLight ? "#FFF8EB" : "#1C1A12")};");
        sb.AppendLine($"@define-color pflow_banner_border {(t.IsLight ? "#E6C17A" : "#6B5523")};");
        sb.AppendLine();
        sb.AppendLine(".pflow-window {");
        sb.AppendLine($"  background-color: {t.Canvas};");
        sb.AppendLine($"  background-image: radial-gradient(circle at 0% 0%, {t.GlowPrimary}, transparent 55%), radial-gradient(circle at 100% 100%, {t.GlowSecondary}, transparent 55%);");
        sb.AppendLine("}");
        sb.AppendLine($".pflow-gradient-bar {{ background-image: {gradient}; }}");
        sb.AppendLine($".pflow-swatch-pesh {{ background-image: {BuildLinearGradient(PaletteStops("pesh"))}; }}");
        sb.AppendLine($".pflow-swatch-aurora {{ background-image: {BuildLinearGradient(PaletteStops("aurora"))}; }}");
        sb.AppendLine($".pflow-swatch-solar {{ background-image: {BuildLinearGradient(PaletteStops("solar"))}; }}");
        sb.AppendLine($".pflow-swatch-custom {{ background-image: {BuildLinearGradient(PaletteStops("custom", preferences.CustomAccent ?? preferences.Accent, preferences.WaveBlend))}; }}");
        sb.AppendLine();
        sb.Append(baseCss);
        return sb.ToString();
    }

    public static string BuildLinearGradient(IReadOnlyList<RgbColor> stops)
    {
        if (stops.Count == 0) return "linear-gradient(90deg, #52F0DD, #3DFF85, #7C4DFF)";
        if (stops.Count == 1) return $"linear-gradient(90deg, {stops[0].CssHex}, {stops[0].CssHex})";
        var parts = new string[stops.Count];
        for (int i = 0; i < stops.Count; i++) {
            double pct = i * 100.0 / (stops.Count - 1);
            parts[i] = string.Create(CultureInfo.InvariantCulture, $"{stops[i].CssHex} {pct:F0}%");
        }
        return $"linear-gradient(90deg, {string.Join(", ", parts)})";
    }

    public static string LoadBaseCss(string? appBaseDirectory = null)
    {
        string baseDir = appBaseDirectory ?? AppContext.BaseDirectory;
        string[] candidates = [
            Path.Combine(baseDir, "Assets", "pflow-linux.css"),
            "/usr/lib/pflow/Assets/pflow-linux.css",
        ];
        foreach (string path in candidates) {
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        return "";
    }

    static string ValidHex(string? hex, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(hex)) {
            string clean = hex.Trim().TrimStart('#');
            if (clean.Length == 6 && int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)) {
                return clean.ToUpperInvariant();
            }
        }
        return fallback;
    }

    static string Rgba(RgbColor c, double alpha) =>
        string.Create(CultureInfo.InvariantCulture, $"rgba({c.R}, {c.G}, {c.B}, {alpha:F2})");
}

/// Reads and watches the desktop color scheme via org.freedesktop.portal.Settings, with gsettings fallback.
public sealed class SystemThemeMonitor : IDisposable
{
    const string PortalService = "org.freedesktop.portal.Desktop";
    const string PortalPath = "/org/freedesktop/portal/desktop";
    const string PortalInterface = "org.freedesktop.portal.Settings";

    DBusConnection? connection;
    IDisposable? subscription;
    bool disposed;

    public bool PrefersLight { get; private set; }
    public event Action<bool>? Changed;

    public async Task StartAsync(CancellationToken cancel)
    {
        bool? scheme = await TryReadPortalAsync(cancel);
        if (scheme == null) {
            scheme = TryReadGSettingsLight();
        }
        PrefersLight = scheme ?? false;
    }

    async Task<bool?> TryReadPortalAsync(CancellationToken cancel)
    {
        try {
            string? addr = DBusAddress.Session;
            if (string.IsNullOrEmpty(addr)) return null;
            connection = new DBusConnection(addr);
            await connection.ConnectAsync().AsTask().WaitAsync(cancel);

            var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: PortalService,
                path: PortalPath,
                @interface: PortalInterface,
                signature: "ss",
                member: "Read");
            writer.WriteString("org.freedesktop.appearance");
            writer.WriteString("color-scheme");
            var msg = writer.CreateMessage();

            uint? val = await connection.CallMethodAsync(msg, (reply, _) => {
                var r = reply.GetBodyReader();
                var outer = r.ReadVariantValue();
                return UnwrapColorScheme(outer);
            }, null).WaitAsync(cancel);

            subscription = await connection.AddMatchAsync(
                new MatchRule {
                    Type = MessageType.Signal,
                    Sender = PortalService,
                    Path = PortalPath,
                    Interface = PortalInterface,
                    Member = "SettingChanged",
                },
                static (Message m, object? _) => {
                    var r = m.GetBodyReader();
                    string ns = r.ReadString();
                    string key = r.ReadString();
                    var v = r.ReadVariantValue();
                    return (Ns: ns, Key: key, Scheme: UnwrapColorScheme(v));
                },
                note => {
                    if (!note.HasValue) return;
                    var data = note.Value;
                    if (data.Ns == "org.freedesktop.appearance" && data.Key == "color-scheme" && data.Scheme.HasValue) {
                        bool next = data.Scheme.Value == 2;
                        if (next != PrefersLight) {
                            PrefersLight = next;
                            Changed?.Invoke(next);
                        }
                    }
                }).AsTask().WaitAsync(cancel);

            if (val == 2) return true;
            if (val == 1) return false;
            return null;
        } catch {
            return null;
        }
    }

    internal static uint? UnwrapColorScheme(VariantValue value)
    {
        while (value.Type == VariantValueType.Variant) {
            value = value.GetVariantValue();
        }
        return value.Type switch {
            VariantValueType.UInt32 => value.GetUInt32(),
            VariantValueType.Int32 => (uint)Math.Max(0, value.GetInt32()),
            _ => null,
        };
    }

    static bool? TryReadGSettingsLight()
    {
        try {
            using var proc = Process.Start(new ProcessStartInfo("gsettings", "get org.gnome.desktop.interface color-scheme") {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (proc == null || !proc.WaitForExit(300) || proc.ExitCode != 0) return null;
            string output = proc.StandardOutput.ReadToEnd().Trim().Trim('\'');
            if (output.Contains("prefer-dark", StringComparison.OrdinalIgnoreCase)) return false;
            if (output.Contains("prefer-light", StringComparison.OrdinalIgnoreCase) ||
                output.Equals("default", StringComparison.OrdinalIgnoreCase)) return true;
            return null;
        } catch {
            return null;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { subscription?.Dispose(); } catch { }
        try { connection?.Dispose(); } catch { }
    }
}
