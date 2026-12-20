using System.Text;
using System.Text.RegularExpressions;

namespace PFlow.Core;

public static class ListenerNotes
{
    const string Square = @"\[[^\[\]()\r\n]+\]";
    const string Round = @"\([^()\[\]\r\n]+\)";
    static readonly Regex OnlyNotes = new(@"\A(?:(?:" + Square + "|" + Round + @")\s*)+\z", RegexOptions.NonBacktracking);
    static readonly Regex Inline = new(Square, RegexOptions.NonBacktracking);

    public static string Filter(string raw, Preferences? preferences = null)
    {
        string text = raw.Trim();
        if (!text.Contains('[')) return OnlyNotes.IsMatch(text) ? "" : text;

        bool Protected(Match match)
        {
            int end = match.Index + match.Length;
            Rune.DecodeLastFromUtf16(text.AsSpan(0, match.Index), out var left, out _);
            if (Rune.IsLetterOrDigit(left) || match.Value[1..^1].All(char.IsDigit)
                || (end < text.Length && text[end] == '(')) return true;
            bool Has(string value) => value.Contains(match.Value, StringComparison.OrdinalIgnoreCase);
            return preferences != null && (preferences.DictionaryTerms.Any(Has) ||
                preferences.DictionaryReplacements.Any(entry => Has(entry.Heard) || Has(entry.Replacement)));
        }

        var result = new StringBuilder();
        int from = 0;
        foreach (Match note in Inline.Matches(text)) {
            if (Protected(note)) continue;
            int start = note.Index, end = start + note.Length;
            if (start > from && end < text.Length && text[start-1] == '"' && text[end] == '"') { start--; end++; }
            if (start == 1 && end == text.Length - 1 && text[0] == '-' && text[end] == '-') return "";
            while (start > from && text[start-1] is ' ' or '\t') start--;
            result.Append(text, from, start - from);
            if (result.Length == 0 && end < text.Length && text[end] == '.') end++;
            while (end < text.Length && text[end] is ' ' or '\t') end++;
            from = end;
            if (result.Length == 0 || end == text.Length) continue;
            if (result[^1] == ',' && text[end] == '.') result.Length--;
            if (result.Length > 0 && !char.IsWhiteSpace(result[^1]) && !char.IsWhiteSpace(text[end])
                && !",.;:!?".Contains(text[end])) result.Append(' ');
        }
        if (from == 0) return text;
        // A protected token makes a label-only answer meaningful, even beside round remarks.
        string cleaned = result.Append(text, from, text.Length - from).ToString().Trim();
        return OnlyNotes.IsMatch(text) && !cleaned.Contains('[') ? "" : cleaned;
    }
}
