using System.Globalization;
using System.Text;

namespace PFlow.Core;

/// What pFlow does with words while the person is still speaking. The labels
/// and saved values match the Mac app (`LiveTextMode.swift`).
public static class LiveTextModes
{
    public const string Off = "off", Show = "type";
    const string RetiredPreview = "preview";
    public sealed record Choice(string Id, string Title) { public override string ToString() => Title; }
    public static readonly IReadOnlyList<Choice> All = [new(Off, "Off"), new(Show, "Show words while I talk")];

    public static string Resolve(string? value) => value is Show or "show" or RetiredPreview ? Show : Off;

    public static bool ShowsPreview(string? value) => Resolve(value) != Off;

    public static string Note(string? value) => Resolve(value) switch {
        Show => "Shows your words at the cursor while you talk, or in pFlow's preview when an app does not allow it, and pastes the finished text when you stop.",
        _ => "Words appear in your app after you stop talking."
    };
}

/// One step of a take's transcript. `Text` is the whole transcript so far,
/// never an appended chunk. Same shape as the Mac app and the shared fixtures
/// in `fixtures/live-text/transcript-updates`.
public sealed record TranscriptUpdate(string Session, long Sequence, string Text, bool IsFinal)
{ public string Committed { get; init; } = ""; }

/// Decides which transcript updates count: drops updates from another take,
/// out of order or repeated updates, and anything after finish or cancel.
public sealed class LiveTranscriptReconciler
{
    public enum Phases { Idle, Open, Final, Cancelled }
    public string? Session { get; private set; }
    public Phases Phase { get; private set; } = Phases.Idle;
    public string Text { get; private set; } = "";
    long? lastSequence;
    /// The newest accepted update. A repeat of the same words still moves it.
    public long? LastSequence => lastSequence;

    public void Begin(string session) { Session = session; Phase = Phases.Open; Text = ""; lastSequence = null; }

    /// Applies `update` if it belongs. Returns true when the visible text changed.
    public bool Apply(TranscriptUpdate update)
    {
        if (Phase != Phases.Open || update.Session != Session) return false;
        if (lastSequence is long last && update.Sequence <= last) return false;
        lastSequence = update.Sequence;
        if (update.IsFinal) Phase = Phases.Final;
        if (update.Text == Text) return false;
        Text = update.Text;
        return true;
    }

    public void Cancel() { if (Phase == Phases.Idle) return; Phase = Phases.Cancelled; Text = ""; }
}

public static class LivePreviewText
{
    /// The end of a long transcript, cut at a word so the preview never opens
    /// on half a word. History always keeps the full text; this is display only.
    public static string Tail(string text, int limit = 240)
    {
        string trimmed = text.Trim();
        var starts = StringInfo.ParseCombiningCharacters(trimmed);
        if (starts.Length <= limit) return trimmed;
        int start = starts[starts.Length - limit];
        string tail = trimmed[start..];
        if (!char.IsWhiteSpace(trimmed[start - 1])) {
            int space = tail.ToList().FindIndex(char.IsWhiteSpace);
            if (space >= 0) {
                string rest = tail[space..].Trim();
                if (rest.Length > 0) tail = rest;
            }
        }
        return "…" + tail.Trim();
    }
}

/// Where the live preview goes: centered above the recording control on the
/// display that holds most of the control (the nearest display when the control
/// is on none), below it when there is no room above, and always inside that
/// display's work area. Areas and the control are physical pixels; `width`,
/// `height` and `gap` are scaled by the chosen display's Scale (W10: a card sized
/// on one display grows on a display with a larger scale, so it is measured
/// there, or it could hang past the edge), so callers with Scale 1 pass pixels.
public static class LivePreviewPlacement
{
    public static (double X, double Y) Place(IReadOnlyList<WorkArea> areas, WorkArea control, double width, double height, double gap)
    {
        var area = Display(areas, control);
        double scale = Scale(area);
        width *= scale; height *= scale; gap *= scale;
        double x = Math.Clamp(control.X + (control.Width - width) / 2, area.X, Math.Max(area.X, area.X + area.Width - width));
        double y = control.Y - gap - height;
        if (y < area.Y) y = control.Y + control.Height + gap;
        y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Y + area.Height - height));
        return (x, y);
    }

    /// The display that holds most of the control; when it is on none (a display was unplugged, a saved
    /// position is off every screen), the display nearest to it, so the card always lands on a screen.
    public static WorkArea Display(IReadOnlyList<WorkArea> areas, WorkArea control)
    {
        if (areas.Count == 0) throw new ArgumentException("A display work area is required.");
        var area = areas[0]; double best = 0;
        foreach (var candidate in areas) {
            double overlap = Math.Max(0, Math.Min(control.X + control.Width, candidate.X + candidate.Width) - Math.Max(control.X, candidate.X))
                * Math.Max(0, Math.Min(control.Y + control.Height, candidate.Y + candidate.Height) - Math.Max(control.Y, candidate.Y));
            if (overlap > best) { best = overlap; area = candidate; }
        }
        if (best > 0) return area;
        double cx = control.X + control.Width / 2, cy = control.Y + control.Height / 2, nearest = double.MaxValue;
        foreach (var candidate in areas) {
            double dx = Math.Max(0, Math.Max(candidate.X - cx, cx - (candidate.X + candidate.Width))), dy = Math.Max(0, Math.Max(candidate.Y - cy, cy - (candidate.Y + candidate.Height)));
            if (dx * dx + dy * dy < nearest) { nearest = dx * dx + dy * dy; area = candidate; }
        }
        return area;
    }

    /// The widest the card may be on `area`, in its own units (the area's width over its scale, less a gap each side).
    public static double Room(WorkArea area, double gap) => area.Width / Scale(area) - 2 * gap;

    static double Scale(WorkArea area) => area.Scale > 0 ? area.Scale : 1;
}

/// One Whisper segment from a live window. Times are milliseconds from the
/// start of that window, as Whisper reports them.
public sealed record WhisperWindowSegment(int FromMs, int ToMs, string Text, double NoSpeechProbability);

/// One recognized window of a take, in milliseconds from the start of the
/// take counted in audio samples, never wall-clock time.
public sealed record WhisperWindow(int StartMs, int EndMs, IReadOnlyList<WhisperWindowSegment> Segments);

/// Turns overlapping Whisper windows into one live transcript. Pure logic, a
/// port of the Mac `WhisperLiveMerger`; `fixtures/live-text/whisper-windows/README.md`
/// is the specification both follow. Display only: the finished text of a take
/// always comes from the whole-recording pass.
public sealed class WhisperLiveMerger(Preferences? preferences = null)
{
    public const double NoSpeechLimit = 0.6;
    public const int SettleMs = 1_000;
    public const int OverlapUnits = 8;

    sealed record Piece(int FromMs, int ToMs, string Text);

    /// Words no later window revises.
    public string Committed { get; private set; } = "";
    /// Audio before this point is covered by `Committed`; the next window starts here.
    public int CommittedEndMs { get; private set; }
    List<Piece> tentative = [];
    int lastEndMs;

    public string Text => tentative.Aggregate(Committed, (text, piece) => LiveTextUnits.Join(text, piece.Text));

    /// Applies one window. Returns true when the visible text changed.
    public bool Apply(WhisperWindow window)
    {
        if (window.EndMs <= lastEndMs || window.EndMs <= CommittedEndMs || window.StartMs >= window.EndMs) return false;
        string before = Text;
        lastEndMs = window.EndMs;
        var pieces = new List<Piece>();
        foreach (var segment in window.Segments) {
            string text = Speech(segment, preferences);
            if (text.Length == 0) continue;
            int from = window.StartMs + Math.Max(0, segment.FromMs);
            int to = Math.Min(window.EndMs, window.StartMs + Math.Max(segment.FromMs, segment.ToMs));
            pieces.Add(new Piece(Math.Min(from, to), to, text));
        }
        // No later window will hear the audio before this one starts, so the
        // words already shown for it are kept as they are.
        if (window.StartMs > CommittedEndMs) {
            foreach (var piece in tentative) Committed = LiveTextUnits.Join(Committed, Prefix(piece, window.StartMs));
            CommittedEndMs = window.StartMs;
        }
        tentative = [];
        pieces.RemoveAll(piece => piece.ToMs <= CommittedEndMs);
        pieces = DropRepeat(Committed, pieces);
        int index = 0;
        while (index < pieces.Count - 1 && pieces[index].ToMs <= window.EndMs - SettleMs) {
            Committed = LiveTextUnits.Join(Committed, pieces[index].Text);
            CommittedEndMs = Math.Max(CommittedEndMs, pieces[index].ToMs);
            index++;
        }
        tentative = pieces.Skip(index).ToList();
        return Text != before;
    }

    /// Silence and sound labels are not words.
    public static bool IsSpeech(WhisperWindowSegment segment) => Speech(segment, null).Length > 0;

    static string Speech(WhisperWindowSegment segment, Preferences? preferences)
    {
        if (!(segment.NoSpeechProbability < NoSpeechLimit)) return "";
        string text = ListenerNotes.Filter(segment.Text, preferences);
        return text.EnumerateRunes().Any(LiveTextUnits.IsLetterOrNumber) ? text : "";
    }

    static string Prefix(Piece piece, int ms)
    {
        var scalars = piece.Text.EnumerateRunes().ToArray();
        long total = scalars.Length;
        if (total == 0) return "";
        long span = piece.ToMs - piece.FromMs;
        int end = 0;
        foreach (var unit in LiveTextUnits.Units(piece.Text)) {
            if (!(2L * piece.FromMs * total + span * (unit.Start + unit.End) < 2L * ms * total)) break;
            end = unit.End;
        }
        return LiveTextUnits.Slice(scalars, 0, end);
    }

    static List<Piece> DropRepeat(string kept, List<Piece> pieces)
    {
        var keptKeys = LiveTextUnits.Units(kept).Select(unit => unit.Key).Where(key => key.Length > 0).TakeLast(OverlapUnits).ToList();
        var leading = new List<(int Piece, LiveTextUnits.Unit Unit)>();
        for (int index = 0; index < pieces.Count && leading.Count < OverlapUnits; index++)
            foreach (var unit in LiveTextUnits.Units(pieces[index].Text))
                if (unit.Key.Length > 0 && leading.Count < OverlapUnits) leading.Add((index, unit));
        var newKeys = leading.Select(item => item.Unit.Key).ToList();
        int count = 0;
        for (int k = Math.Min(keptKeys.Count, newKeys.Count); k >= 1; k--)
            if (keptKeys.Skip(keptKeys.Count - k).SequenceEqual(newKeys.Take(k))) { count = k; break; }
        if (count == 0) return pieces;
        var cut = leading[count - 1];
        var piece = pieces[cut.Piece];
        var scalars = piece.Text.EnumerateRunes().ToArray();
        // Punctuation left at the cut belongs to the dropped word.
        var rest = LiveTextUnits.Units(piece.Text).FirstOrDefault(unit => unit.Start >= cut.Unit.End && unit.Key.Length > 0);
        string remaining = rest == null ? "" : LiveTextUnits.Slice(scalars, rest.Start, scalars.Length);
        var result = pieces.Skip(cut.Piece + 1).ToList();
        if (remaining.Length > 0) result.Insert(0, piece with { Text = remaining });
        return result;
    }
}

/// Word units used to compare live windows, in Unicode scalar positions so
/// Swift and C# agree. Each Chinese or Japanese character is its own unit.
public static class LiveTextUnits
{
    public sealed record Unit(int Start, int End, string Key);

    public static List<Unit> Units(string text)
    {
        var scalars = text.EnumerateRunes().ToArray();
        var result = new List<Unit>();
        int? start = null;
        void Close(int end) { if (start is int begin) result.Add(new Unit(begin, end, Key(scalars, begin, end))); start = null; }
        for (int index = 0; index < scalars.Length; index++) {
            var scalar = scalars[index];
            if (Rune.IsWhiteSpace(scalar)) Close(index);
            else if (IsIdeographic(scalar)) { Close(index); result.Add(new Unit(index, index + 1, Key(scalars, index, index + 1))); }
            else start ??= index;
        }
        Close(scalars.Length);
        return result;
    }

    /// Joins two pieces with one space, or none where the language or
    /// punctuation does not take one.
    public static string Join(string left, string right)
    {
        string a = left.Trim(), b = right.Trim();
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        var last = a.EnumerateRunes().Last();
        var first = Rune.GetRuneAt(b, 0);
        if (IsIdeographic(last) || IsIdeographic(first) || NoSpaceBefore.Contains(first.Value)) return a + b;
        return a + " " + b;
    }

    public static string Slice(Rune[] scalars, int from, int to)
    {
        var builder = new StringBuilder();
        for (int index = from; index < Math.Max(from, to); index++) builder.Append(scalars[index].ToString());
        return builder.ToString().Trim();
    }

    static readonly HashSet<int> NoSpaceBefore = ",.!?;:)]}%…、。，！？：；」』）".EnumerateRunes().Select(rune => rune.Value).ToHashSet();

    public static bool IsIdeographic(Rune scalar) => scalar.Value is (>= 0x3040 and <= 0x30FF) or (>= 0x3400 and <= 0x4DBF)
        or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF) or (>= 0x20000 and <= 0x2FA1F);

    static string Key(Rune[] scalars, int from, int to)
    {
        var builder = new StringBuilder();
        for (int index = from; index < to; index++) if (!IsPunctuation(scalars[index])) builder.Append(scalars[index].ToString());
        return builder.ToString().ToLowerInvariant();
    }

    public static bool IsLetterOrNumber(Rune scalar) => Rune.GetUnicodeCategory(scalar) is UnicodeCategory.UppercaseLetter
        or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
        or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;

    static bool IsPunctuation(Rune scalar) => Rune.GetUnicodeCategory(scalar) is UnicodeCategory.ConnectorPunctuation
        or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation or UnicodeCategory.ClosePunctuation
        or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or UnicodeCategory.OtherPunctuation;
}
