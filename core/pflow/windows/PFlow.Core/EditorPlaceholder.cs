namespace PFlow.Core;

public readonly record struct TextSpan(int Start, int Length)
{
    public int End => Start + Length;
}

public static class EditorPlaceholder
{
    public static bool IsResidue(char c) => c is '\n' or '\r' or '\u2028' or '\u2029' or '\u200B' or '\uFEFF' or '\u2060';

    static bool AllResidue(string value) => value.All(IsResidue);

    public static readonly IReadOnlySet<string> EmptyEditorClasses = new HashSet<string>(StringComparer.Ordinal) { "is-editor-empty", "ql-blank" };

    public static bool MarksEmpty(string? classes) =>
        !string.IsNullOrEmpty(classes) && classes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(EmptyEditorClasses.Contains);

    public sealed record Start(string? Text);

    public static Start? AtStart(string? value, string? placeholderText, Func<bool> markedEmpty, bool webContent)
    {
        if (!webContent || string.IsNullOrEmpty(value)) return null;
        string? text = string.IsNullOrEmpty(placeholderText) ? null : placeholderText;
        if (text == null && !AllResidue(value) && markedEmpty()) text = value.Trim();
        return Only(value, text) ? new Start(text) : null;
    }

    public static bool Only(string? value, string? placeholderText)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (AllResidue(value)) return true;
        if (placeholderText == null) return false;
        string placeholder = placeholderText.Trim();
        return placeholder.Length > 0 && value.Trim() == placeholder;
    }

    public readonly record struct View(string Value, TextSpan? Selection, int Leading);

    public static View Seen(string value, TextSpan? selection, string? placeholderText)
    {
        if (Only(value, placeholderText)) return new("", selection.HasValue ? new TextSpan(0, 0) : null, 0);
        int start = 0, end = value.Length;
        while (start < end && IsResidue(value[start])) start++;
        while (end > start && IsResidue(value[end - 1])) end--;
        TextSpan? moved = selection is TextSpan s ? new TextSpan(Math.Max(s.Start - start, 0), s.Length) : null;
        return new(value[start..end], moved, start);
    }

    public static bool LabelOnly(string text, string? name, string? value) =>
        text.Length > 0 && value is { Length: 0 } && text == name;

    public static FieldState Seen(FieldState state, Start? start)
    {
        if (start == null) return state;
        var view = Seen(state.Text, new TextSpan(state.Start, state.Length), start.Text);
        var selection = view.Selection!.Value;
        int at = Math.Min(selection.Start, view.Value.Length);
        return state with { Text = view.Value, Start = at, Length = Math.Min(selection.Length, view.Value.Length - at) };
    }
}
