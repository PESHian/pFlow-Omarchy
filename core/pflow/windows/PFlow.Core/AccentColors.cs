namespace PFlow.Core;

/// W11: an accent-filled button (the Copy card's Copy) at rest, hovered and pressed. Its text is the accent's ink,
/// black or white, whichever reads better (Ink: at least 4.58:1 on any accent). Hovered and pressed, the button keeps
/// an accent fill that moves away from the ink, lighter under black ink and darker under white ink, so the text never
/// reads worse than at rest. A state is visibly different when its fill's luminance contrast with the resting fill
/// reaches its step (hover 1.2:1, pressed 1.4:1, about 5 and 9 points of CIE lightness); a fill that cannot get that far
/// (an accent at or near white under black ink, near black under white) goes all the way and adds an edge in the ink
/// colour (Edge), which reads on the fill as well as the text does. Colours are 0xRRGGBB.
public static class AccentColors
{
    /// Above this luminance the ink is black; at or below it, white (both read at least 4.58:1 there).
    public const double InkThreshold = .179;
    public const double HoverStep = 1.2, PressedStep = 1.4;
    public const int Black = 0x000000, White = 0xFFFFFF;

    public readonly record struct State(int Fill, bool Edge);

    /// "FF9DC4" (six hex digits, as Preferences keeps them) as 0xRRGGBB.
    public static int Parse(string hex) => Convert.ToInt32(hex, 16) & White;
    public static string Hex(int rgb) => (rgb & White).ToString("X6");

    /// Relative luminance (sRGB, as WCAG defines it).
    public static double Luminance(int rgb)
    {
        static double Channel(int value) { double c = value / 255.0; return c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4); }
        return .2126 * Channel((rgb >> 16) & 0xFF) + .7152 * Channel((rgb >> 8) & 0xFF) + .0722 * Channel(rgb & 0xFF);
    }
    /// WCAG contrast ratio, 1 to 21.
    public static double Contrast(int a, int b) { double x = Luminance(a), y = Luminance(b); return (Math.Max(x, y) + .05) / (Math.Min(x, y) + .05); }
    /// The text colour on an accent fill.
    public static int Ink(int accent) => Luminance(accent) > InkThreshold ? Black : White;

    public static State Hover(int accent) => Step(accent, HoverStep);
    public static State Pressed(int accent) => Step(accent, PressedStep);

    /// The least move away from the ink (toward white under black ink, toward black under white) whose contrast with the
    /// resting fill reaches `step`; all the way plus the edge when even that does not.
    static State Step(int accent, double step)
    {
        int away = Ink(accent) == Black ? White : Black;
        if (Contrast(accent, away) < step) return new(away, true);
        double low = 0, high = 1;
        for (int i = 0; i < 24; i++) { double t = (low + high) / 2; if (Contrast(accent, Blend(accent, away, t)) >= step) high = t; else low = t; }
        return new(Blend(accent, away, high), false);
    }

    /// `t` of the way from one colour to another, channel by channel.
    public static int Blend(int from, int to, double t)
    {
        int Channel(int shift) { int a = (from >> shift) & 0xFF, b = (to >> shift) & 0xFF; return (int)Math.Round(a + (b - a) * t) << shift; }
        return Channel(16) | Channel(8) | Channel(0);
    }
}
