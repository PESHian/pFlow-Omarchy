using System.Globalization;
using System.Text;

namespace PFlow.Core;

public enum SpacingReadKind
{
    None,
    Empty,
    ResidueOnly,
    Usable
}

public enum SpacingFactMode
{
    Watched,
    Unwatched
}

public readonly record struct DeliverySpacing(
    string Text,
    string? Rtf,
    SpacingReadKind ReadKind,
    int ReadLength,
    BeforeCaret Fact,
    SpacingFactMode FactMode = SpacingFactMode.Watched)
{
    public string LogSummary()
    {
        string read = ReadKind switch {
            SpacingReadKind.None => "none",
            SpacingReadKind.Empty => "empty",
            SpacingReadKind.ResidueOnly => "residue-only",
            SpacingReadKind.Usable => "usable",
            _ => "none"
        };
        string decided = FactMode == SpacingFactMode.Unwatched
            ? (ReadKind == SpacingReadKind.Usable ? "read" : Fact != BeforeCaret.Unknown ? "fact:" + Fact : "none")
            : (Fact != BeforeCaret.Unknown ? "fact:" + Fact : ReadKind == SpacingReadKind.Usable ? "read" : "none");
        return $"spacing: read={read} len={ReadLength} fact={Fact} decided={decided}";
    }
}

// MIT Mac InsertionSpacing port. Destination padding never changes History or words.
public static class InsertionSpacing
{
    public readonly record struct Padding(string Before, string After)
    {
        public string Apply(string text) => Before + text + After;
    }

    public static Padding AtCaret(string text, string value, int start, int length)
    {
        var none = new Padding("", "");
        if (text.Length == 0 || length != 0 || start < 0 || start > value.Length) return none;
        int[] boundaries = StringInfo.ParseCombiningCharacters(value);
        int index = start == value.Length ? boundaries.Length : Array.BinarySearch(boundaries, start);
        if (index < 0) return none;
        string? left = index > 0 ? value[boundaries[index - 1]..start] : null;
        string? right = start < value.Length ? StringInfo.GetNextTextElement(value, start) : null;
        if (left != null && right != null && IsWord(left) && IsWord(right)) return none;
        int[] incoming = StringInfo.ParseCombiningCharacters(text);
        string first = StringInfo.GetNextTextElement(text), last = text[incoming[^1]..];
        return new(left != null && NeedsGap(left, first) ? " " : "", right != null && NeedsGap(last, right) ? " " : "");
    }

    /// The text to write (padded against the text around the caret), its rich form padded the same way, and what
    /// the field must read afterwards. W3: in a field that began as an empty editor's placeholder (`emptyEditor`),
    /// the text around the caret is what pFlow sees (EditorPlaceholder.Seen): no space goes next to a placeholder,
    /// and the words are then all of the field.
    public static (string Text, string? Rtf, string Expected) Prepare(FieldState destination, string text, string? rtf, EditorPlaceholder.Start? emptyEditor)
    {
        var seen = EditorPlaceholder.Seen(destination, emptyEditor);
        var padding = AtCaret(text, seen.Text, seen.Start, seen.Length);
        text = padding.Apply(text);
        return (text, rtf == null ? null : RichText.Pad(rtf, padding.Before, padding.After), seen.Inserted(text));
    }

    public static bool EndsSentence(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int i = text.Length - 1;
        if (text[i] is '\n' or '\r' || char.IsWhiteSpace(text[i])) return false;
        while (i >= 0 && "\"'\u201D\u2019\u00BB".Contains(text[i], StringComparison.Ordinal)) i--;
        return i >= 0 && text[i] is '.' or '!' or '?';
    }

    public static BeforeCaret ClassifyBefore(char c) => ClassifyBefore(c.ToString());

    public static BeforeCaret ClassifyBefore(string? element)
    {
        if (string.IsNullOrEmpty(element)) return BeforeCaret.Unknown;
        char last = element[^1];
        if (last is '\n' or '\r') return BeforeCaret.LineBreak;
        if (string.IsNullOrWhiteSpace(element)) return BeforeCaret.Space;
        return NeedsGap(element, "a") ? BeforeCaret.Gap : BeforeCaret.NoGapAfter;
    }

    public static BeforeCaret ClassifyLast(string text)
    {
        if (string.IsNullOrEmpty(text)) return BeforeCaret.Unknown;
        int[] boundaries = StringInfo.ParseCombiningCharacters(text);
        return ClassifyBefore(text[boundaries[^1]..]);
    }

    public static DeliverySpacing PrepareForDelivery(
        string text, string? rtf, FieldState? readable, EditorPlaceholder.Start? emptyEditor,
        BeforeCaret before, SpacingFactMode factMode = SpacingFactMode.Watched)
    {
        FieldState? seen = readable != null ? EditorPlaceholder.Seen(readable, emptyEditor) : null;
        int readLength = readable?.Text.Length ?? 0;
        SpacingReadKind readKind = ClassifyRead(readable, seen);
        if (text.Length == 0) return new(text, rtf, readKind, readLength, before, factMode);

        bool usable = readKind == SpacingReadKind.Usable;
        Padding fromRead = usable ? AtCaret(text, seen!.Text, seen.Start, seen.Length) : new("", "");
        bool useFact = factMode == SpacingFactMode.Unwatched
            ? !usable && before != BeforeCaret.Unknown
            : before != BeforeCaret.Unknown;
        string lead;
        if (useFact) {
            string first = StringInfo.GetNextTextElement(text);
            lead = before == BeforeCaret.Gap && NeedsGap("a", first) ? " " : "";
        } else {
            lead = usable ? fromRead.Before : "";
        }
        string trail = usable ? fromRead.After : (EndsSentence(text) ? " " : "");
        var padding = new Padding(lead, trail);
        return new(padding.Apply(text), rtf == null ? null : RichText.Pad(rtf, padding.Before, padding.After), readKind, readLength, before, factMode);
    }

    static SpacingReadKind ClassifyRead(FieldState? readable, FieldState? seen)
    {
        if (readable == null || seen == null) return SpacingReadKind.None;
        if (seen.Text.Length == 0)
            return readable.Text.Length > 0 && readable.Text.All(EditorPlaceholder.IsResidue)
                ? SpacingReadKind.ResidueOnly
                : SpacingReadKind.Empty;
        return seen.Text.All(EditorPlaceholder.IsResidue)
            ? SpacingReadKind.ResidueOnly
            : SpacingReadKind.Usable;
    }

    static bool IsWord(string value) => value.EnumerateRunes().Any(Rune.IsLetterOrDigit);
    /// Chinese and Japanese are written without spaces between words.
    public static bool UsesUnspacedScript(string value) => value.EnumerateRunes().Any(r => r.Value is >= 0x2E80 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF);
    static bool NeedsGap(string left, string right) => !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
        && !"([{‘“_-/'\\@#".Contains(left, StringComparison.Ordinal) && !".,;:!?%)]}’”_-/'\\@#".Contains(right, StringComparison.Ordinal)
        && !UsesUnspacedScript(left) && !UsesUnspacedScript(right);
}
