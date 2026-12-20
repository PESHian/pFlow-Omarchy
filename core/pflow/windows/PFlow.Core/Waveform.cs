namespace PFlow.Core;

/// The recording waveform as the Mac draws it (Sources/HUD/RecordingHUDView.swift: RecordingWaveform, WaveformLines,
/// WaveformOutline, CapsuleBackground, ProcessingSweep; Sources/Services/AudioLevel.swift waveformLevels), as plain
/// geometry in DIP. The capsule (live levels) and the Settings Appearance picker (its sample levels) both draw from it
/// through one routine (PFlow.App WaveformDrawing), so the two cannot disagree.
public static class Waveform
{
    /// The capsule: 70 x 22, fully round, a 1 px outline in the person's palette at 65%; the waveform box, 46 x 14, centred.
    public const double CapsuleWidth = 70, CapsuleHeight = 22, OutlineOpacity = .65, BoxWidth = 46, BoxHeight = 14;
    /// The picker's thumbnail: 25 samples across 100 x 20, the density every other size keeps.
    public const int ThumbnailSamples = 25;
    public const double ThumbnailWidth = 100, ThumbnailHeight = 20;
    /// The Appearance picker's sample levels (the Mac's AppearanceView.previewLevels).
    public static readonly IReadOnlyList<double> PreviewLevels =
        [.02, .05, .12, .24, .38, .24, .14, .07, .16, .29, .46, .33, .20, .10, .16, .28, .40, .29, .16, .08, .13, .23, .15, .07, .02];
    /// How much of its level each of the outermost samples keeps, from each end inward.
    public static readonly IReadOnlyList<double> EndEase = [.12, .45, .8];
    /// Under both styles a black shadow at 25%, blur radius 1.5, 1 down; Wave also has a black outline at 50%, .75 wide.
    public const double ShadowOpacity = .25, ShadowRadius = 1.5, ShadowOffsetY = 1, WaveStrokeOpacity = .5, WaveStrokeWidth = .75;
    /// The processing sweep: a line .32 of the box long, 2 thick with round ends, swinging at 2.6 radians a second.
    public const double SweepLength = .32, SweepThickness = 2, SweepSpeed = 2.6;

    /// How many of the newest levels a waveform `width` wide shows at the picker's density, rounded as Swift rounds
    /// (halves away from zero): 12 at the capsule's 46, 25 at the picker's 100.
    public static int Count(double width) => Math.Max(2, (int)Math.Round(ThumbnailSamples * width / ThumbnailWidth, MidpointRounding.AwayFromZero));

    /// The levels a waveform `width` wide shows (the capsule; the picker shows its samples as they are): the newest
    /// Count(width), zeros before them while there are fewer, the outermost three at each end eased (EndEase) so both
    /// ends fall quiet the way the picker's do.
    public static double[] Fit(IReadOnlyList<double> levels, double width)
    {
        int count = Count(width), take = Math.Min(count, levels.Count);
        var shown = new double[count];
        for (int i = 0; i < take; i++) shown[count - take + i] = levels[levels.Count - take + i];
        for (int i = 0; i < count; i++) { int edge = Math.Min(i, count - 1 - i); if (edge < EndEase.Count) shown[i] *= EndEase[edge]; }
        return shown;
    }

    /// AudioLevel.waveformLevels: each level against the loudest shown (at least .25), curved (^1.6) and capped at .9,
    /// so syllables stand out against the recent peak while room noise stays low.
    public static double[] Emphasized(IReadOnlyList<double> levels)
    {
        double peak = Math.Max(.25, levels.Count == 0 ? 0 : levels.Max());
        return levels.Select(level => Math.Pow(Math.Clamp(level / peak, 0, 1), 1.6) * .9).ToArray();
    }

    /// Lines: one bar per level, centred in its share of the width, .65 of that share wide but at most 2, .92 of the
    /// height at full level and never shorter than 1.2, with round ends (corner radius = half its width).
    public static WaveBar[] Bars(IReadOnlyList<double> levels, double width, double height)
    {
        IReadOnlyList<double> samples = levels.Count == 0 ? new double[ThumbnailSamples] : levels;
        double spacing = width / samples.Count, bar = Math.Min(2, spacing * .65);
        return samples.Select((level, i) => {
            double tall = Math.Max(1.2, level * height * .92);
            return new WaveBar((i + .5) * spacing - bar / 2, height / 2 - tall / 2, bar, tall);
        }).ToArray();
    }

    /// Wave: a filled envelope mirrored about the middle. The upper edge has one point per level, spread evenly from end
    /// to end and at least .6 above the middle (.46 of the height at full level); it runs as quadratic curves to the
    /// midpoints with the previous point as control, then a line to the last point; a line down to the mirrored edge,
    /// which runs back the same way; closed.
    public static WaveOutline Outline(IReadOnlyList<double> levels, double width, double height)
    {
        IReadOnlyList<double> samples = levels.Count > 1 ? levels : [0, 0];
        double mid = height / 2;
        var upper = samples.Select((level, i) => new WavePoint(i * width / (samples.Count - 1), mid - Math.Max(.6, level * height * .46))).ToArray();
        var lower = upper.Reverse().Select(point => new WavePoint(point.X, 2 * mid - point.Y)).ToArray();
        var steps = new List<WaveStep>();
        void Run(WavePoint[] points)
        {
            for (int i = 1; i < points.Length; i++)
                steps.Add(new WaveStep(new WavePoint((points[i - 1].X + points[i].X) / 2, (points[i - 1].Y + points[i].Y) / 2), points[i - 1]));
            steps.Add(new WaveStep(points[^1]));
        }
        Run(upper);
        steps.Add(new WaveStep(lower[0]));
        Run(lower);
        return new WaveOutline(upper[0], steps);
    }

    /// The sweep's angle after `seconds` of processing; still (Windows' "Animation effects" off, the Mac's Reduce
    /// Motion) it rests at a quarter turn, the middle.
    public static double SweepAngle(double seconds, bool animate) => animate ? seconds * SweepSpeed : Math.PI / 2;

    /// Where the sweep starts in a box `width` wide at `angle`: it swings between the two ends.
    public static double SweepStart(double width, double angle) => (width - width * SweepLength) * (1 - Math.Cos(angle)) / 2;

    /// The capsule's material on Windows, which has no Liquid Glass: Superwhisper's near-black at 86% (#121212, alpha
    /// 220), so what is behind shows through a little; with Windows' "Transparency effects" off, the Mac's solid fill
    /// for Reduce Transparency, #2B2B2A.
    public static (byte A, byte R, byte G, byte B) CapsuleFill(bool transparencyEffects) => transparencyEffects ? ((byte)220, (byte)0x12, (byte)0x12, (byte)0x12) : ((byte)255, (byte)0x2B, (byte)0x2B, (byte)0x2A);
}

public readonly record struct WavePoint(double X, double Y);

/// One bar of Lines, drawn with corner radius `Radius`.
public readonly record struct WaveBar(double X, double Y, double Width, double Height)
{
    public double Radius => Width / 2;
}

/// One step of the Wave outline: a quadratic curve to `End` with `Control`, or a straight line when `Control` is null.
public readonly record struct WaveStep(WavePoint End, WavePoint? Control = null);

public sealed record WaveOutline(WavePoint Start, IReadOnlyList<WaveStep> Steps);
