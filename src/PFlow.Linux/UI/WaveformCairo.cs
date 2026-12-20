using System.Runtime.InteropServices;
using PFlow.Core;

namespace PFlow.Linux.UI;

/// Draws the 70x22 Linux capsule pill and the 100x20 Settings waveform preview from one shared
/// PFlow.Core.Waveform math routine onto any Cairo context (GTK4 DrawingArea).
public static class WaveformCairo
{
    public const double CapsuleFillR = 0x0B / 255.0;
    public const double CapsuleFillG = 0x10 / 255.0;
    public const double CapsuleFillB = 0x14 / 255.0;
    public const double CapsuleFillAlpha = 0.92;

    public static void DrawCapsule(
        nint cr,
        double width,
        double height,
        string style,
        IReadOnlyList<double> levels,
        bool processing,
        double sweepSeconds,
        bool animate,
        IReadOnlyList<RgbColor> paletteStops)
    {
        if (cr == 0 || width <= 2 || height <= 2) return;

        double radius = height / 2.0;

        // 1. Dark carbon-slate capsule fill (identical in dark and light desktop themes).
        RoundedRectPath(cr, 0.5, 0.5, width - 1.0, height - 1.0, Math.Max(1.0, radius - 0.5));
        cairo_set_source_rgba(cr, CapsuleFillR, CapsuleFillG, CapsuleFillB, CapsuleFillAlpha);
        cairo_fill_preserve(cr);

        // 2. 1 px gradient rim at 65% opacity in the user's palette (lifted for dark background).
        nint rimPattern = CreateHorizontalGradient(0, width, paletteStops, Waveform.OutlineOpacity);
        cairo_set_source(cr, rimPattern);
        cairo_set_line_width(cr, 1.0);
        cairo_stroke(cr);
        cairo_pattern_destroy(rimPattern);

        // 3. Waveform box centered inside the capsule (46x14 inside 70x22).
        double boxW = Math.Min(Waveform.BoxWidth, Math.Max(4, width - 4));
        double boxH = Math.Min(Waveform.BoxHeight, Math.Max(4, height - 4));
        double boxX = (width - boxW) / 2.0;
        double boxY = (height - boxH) / 2.0;

        cairo_save(cr);
        cairo_translate(cr, boxX, boxY);

        if (processing) {
            DrawProcessingSweep(cr, boxW, boxH, Waveform.SweepAngle(sweepSeconds, animate), paletteStops);
        } else {
            double[] fitted = Waveform.Fit(levels, boxW);
            double[] emphasized = Waveform.Emphasized(fitted);
            DrawWaveform(cr, style, emphasized, boxW, boxH, paletteStops, drawShadow: true);
        }

        cairo_restore(cr);
    }

    public static void DrawPreview(
        nint cr,
        double width,
        double height,
        string style,
        IReadOnlyList<RgbColor> paletteStops)
    {
        if (cr == 0 || width <= 2 || height <= 2) return;
        double[] emphasized = Waveform.Emphasized(Waveform.PreviewLevels);
        DrawWaveform(cr, style, emphasized, width, height, paletteStops, drawShadow: false);
    }

    public static void DrawHeaderMark(nint cr, double width, double height, IReadOnlyList<RgbColor> paletteStops)
    {
        if (cr == 0 || width <= 2 || height <= 2) return;
        double[] sample = [0.22, 0.58, 0.34, 0.90, 0.52, 0.78, 0.30];
        DrawLines(cr, sample, width, height, paletteStops, drawShadow: false);
    }

    public static void DrawWaveform(
        nint cr,
        string style,
        IReadOnlyList<double> levels,
        double width,
        double height,
        IReadOnlyList<RgbColor> paletteStops,
        bool drawShadow)
    {
        if (string.Equals(style, "lines", StringComparison.OrdinalIgnoreCase)) {
            DrawLines(cr, levels, width, height, paletteStops, drawShadow);
        } else {
            DrawWave(cr, levels, width, height, paletteStops, drawShadow);
        }
    }

    static void DrawProcessingSweep(nint cr, double width, double height, double angle, IReadOnlyList<RgbColor> stops)
    {
        double segLen = width * Waveform.SweepLength;
        double startX = Waveform.SweepStart(width, angle);
        double midY = height / 2.0;
        double r = Waveform.SweepThickness / 2.0;

        nint pat = CreateHorizontalGradient(0, width, stops, 1.0);
        RoundedRectPath(cr, startX, midY - r, segLen, Waveform.SweepThickness, r);
        cairo_set_source(cr, pat);
        cairo_fill(cr);
        cairo_pattern_destroy(pat);
    }

    static void DrawLines(nint cr, IReadOnlyList<double> levels, double width, double height, IReadOnlyList<RgbColor> stops, bool drawShadow)
    {
        var bars = Waveform.Bars(levels, width, height);
        if (drawShadow) {
            cairo_set_source_rgba(cr, 0, 0, 0, Waveform.ShadowOpacity);
            foreach (var bar in bars) {
                RoundedRectPath(cr, bar.X, bar.Y + Waveform.ShadowOffsetY, bar.Width, bar.Height, bar.Radius);
                cairo_fill(cr);
            }
        }

        nint pat = CreateHorizontalGradient(0, width, stops, 1.0);
        cairo_set_source(cr, pat);
        foreach (var bar in bars) {
            RoundedRectPath(cr, bar.X, bar.Y, bar.Width, bar.Height, bar.Radius);
            cairo_fill(cr);
        }
        cairo_pattern_destroy(pat);
    }

    static void DrawWave(nint cr, IReadOnlyList<double> levels, double width, double height, IReadOnlyList<RgbColor> stops, bool drawShadow)
    {
        var outline = Waveform.Outline(levels, width, height);

        if (drawShadow) {
            cairo_save(cr);
            cairo_translate(cr, 0, Waveform.ShadowOffsetY);
            TraceOutline(cr, outline);
            cairo_set_source_rgba(cr, 0, 0, 0, Waveform.ShadowOpacity);
            cairo_fill(cr);
            cairo_restore(cr);
        }

        TraceOutline(cr, outline);
        nint pat = CreateHorizontalGradient(0, width, stops, 1.0);
        cairo_set_source(cr, pat);
        cairo_fill_preserve(cr);
        cairo_pattern_destroy(pat);

        cairo_set_source_rgba(cr, 0, 0, 0, Waveform.WaveStrokeOpacity);
        cairo_set_line_width(cr, Waveform.WaveStrokeWidth);
        cairo_stroke(cr);
    }

    static void TraceOutline(nint cr, WaveOutline outline)
    {
        cairo_new_path(cr);
        double curX = outline.Start.X;
        double curY = outline.Start.Y;
        cairo_move_to(cr, curX, curY);

        foreach (var step in outline.Steps) {
            if (step.Control is WavePoint ctrl) {
                // Convert quadratic Bezier (P0, C, P1) to exact cubic Bezier for Cairo.
                double c1x = curX + (2.0 / 3.0) * (ctrl.X - curX);
                double c1y = curY + (2.0 / 3.0) * (ctrl.Y - curY);
                double c2x = step.End.X + (2.0 / 3.0) * (ctrl.X - step.End.X);
                double c2y = step.End.Y + (2.0 / 3.0) * (ctrl.Y - step.End.Y);
                cairo_curve_to(cr, c1x, c1y, c2x, c2y, step.End.X, step.End.Y);
            } else {
                cairo_line_to(cr, step.End.X, step.End.Y);
            }
            curX = step.End.X;
            curY = step.End.Y;
        }
        cairo_close_path(cr);
    }

    public static void RoundedRectPath(nint cr, double x, double y, double w, double h, double r)
    {
        double rr = Math.Min(r, Math.Min(w / 2.0, h / 2.0));
        cairo_new_sub_path(cr);
        cairo_arc(cr, x + w - rr, y + rr, rr, -Math.PI / 2.0, 0);
        cairo_arc(cr, x + w - rr, y + h - rr, rr, 0, Math.PI / 2.0);
        cairo_arc(cr, x + rr, y + h - rr, rr, Math.PI / 2.0, Math.PI);
        cairo_arc(cr, x + rr, y + rr, rr, Math.PI, 3.0 * Math.PI / 2.0);
        cairo_close_path(cr);
    }

    public static nint CreateHorizontalGradient(double x0, double x1, IReadOnlyList<RgbColor> stops, double alpha)
    {
        nint pat = cairo_pattern_create_linear(x0, 0, x1, 0);
        if (stops.Count == 0) {
            cairo_pattern_add_color_stop_rgba(pat, 0, 0x3D / 255.0, 1.0, 0x85 / 255.0, alpha);
            return pat;
        }
        if (stops.Count == 1) {
            cairo_pattern_add_color_stop_rgba(pat, 0, stops[0].Rf, stops[0].Gf, stops[0].Bf, alpha);
            cairo_pattern_add_color_stop_rgba(pat, 1, stops[0].Rf, stops[0].Gf, stops[0].Bf, alpha);
            return pat;
        }
        for (int i = 0; i < stops.Count; i++) {
            double offset = i / (double)(stops.Count - 1);
            cairo_pattern_add_color_stop_rgba(pat, offset, stops[i].Rf, stops[i].Gf, stops[i].Bf, alpha);
        }
        return pat;
    }

    const string CairoLib = "libcairo.so.2";
    [DllImport(CairoLib)] static extern void cairo_save(nint cr);
    [DllImport(CairoLib)] static extern void cairo_restore(nint cr);
    [DllImport(CairoLib)] static extern void cairo_translate(nint cr, double tx, double ty);
    [DllImport(CairoLib)] static extern void cairo_new_path(nint cr);
    [DllImport(CairoLib)] static extern void cairo_new_sub_path(nint cr);
    [DllImport(CairoLib)] static extern void cairo_close_path(nint cr);
    [DllImport(CairoLib)] static extern void cairo_move_to(nint cr, double x, double y);
    [DllImport(CairoLib)] static extern void cairo_line_to(nint cr, double x, double y);
    [DllImport(CairoLib)] static extern void cairo_curve_to(nint cr, double x1, double y1, double x2, double y2, double x3, double y3);
    [DllImport(CairoLib)] static extern void cairo_arc(nint cr, double xc, double yc, double radius, double angle1, double angle2);
    [DllImport(CairoLib)] static extern void cairo_set_source_rgba(nint cr, double r, double g, double b, double a);
    [DllImport(CairoLib)] static extern void cairo_set_source(nint cr, nint pattern);
    [DllImport(CairoLib)] static extern void cairo_set_line_width(nint cr, double width);
    [DllImport(CairoLib)] static extern void cairo_fill(nint cr);
    [DllImport(CairoLib)] static extern void cairo_fill_preserve(nint cr);
    [DllImport(CairoLib)] static extern void cairo_stroke(nint cr);
    [DllImport(CairoLib)] static extern nint cairo_pattern_create_linear(double x0, double y0, double x1, double y1);
    [DllImport(CairoLib)] static extern void cairo_pattern_add_color_stop_rgba(nint pattern, double offset, double r, double g, double b, double a);
    [DllImport(CairoLib)] static extern void cairo_pattern_destroy(nint pattern);
}
