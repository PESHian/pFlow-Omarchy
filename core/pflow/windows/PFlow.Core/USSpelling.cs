using System.Text.Json;
using System.Text.RegularExpressions;

namespace PFlow.Core;

public static class USSpelling
{
    static readonly (IReadOnlyDictionary<string, string> Pairs, string[] Abbreviations) rules = Load();
    static (IReadOnlyDictionary<string, string>, string[]) Load()
    {
        using var stream = typeof(USSpelling).Assembly.GetManifestResourceStream("PFlow.USSpelling")!;
        using var json = JsonDocument.Parse(stream);
        return (json.RootElement.GetProperty("pairs").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString()!), json.RootElement.GetProperty("abbreviations").EnumerateArray().Select(x => x.GetString()!).ToArray());
    }
    static bool SentenceStart(string before)
    {
        if (Regex.IsMatch(before, @"\b(?:" + string.Join("|", rules.Abbreviations.Select(Regex.Escape)) + @")\.\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        return string.IsNullOrWhiteSpace(before) || before.EndsWith('\n')
            || Regex.IsMatch(before, @"[.!?]\s+$", RegexOptions.CultureInvariant);
    }
    public static string Finish(string text, string language, IEnumerable<string> protectedPhrases)
    {
        if (!language.Equals("en", StringComparison.OrdinalIgnoreCase) && !language.StartsWith("en-", StringComparison.OrdinalIgnoreCase)) return text;
        if (Regex.IsMatch(text, @"\b(?:spelled|spelt|spelling|spell\s+\p{L}+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return text;
        var spans = new List<(int Start, int End)>();
        foreach (Match m in Regex.Matches(text, "\"[^\"]*\"|“[^”]*”|‘[^’]*’|(?<![\\p{L}])'[^'\\r\\n]+'|(?:https?://|www\\.)\\S+|[\\w.+-]+@[\\w.-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) spans.Add((m.Index, m.Index + m.Length));
        foreach (string phrase in protectedPhrases.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (Match m in Regex.Matches(text, @"(?<![\p{L}\p{M}\p{N}_])" + Regex.Escape(phrase) + @"(?![\p{L}\p{M}\p{N}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) spans.Add((m.Index, m.Index + m.Length));
        return Regex.Replace(text, @"[\p{L}\p{M}\p{N}_]+", m => {
            if (spans.Any(s => m.Index < s.End && m.Index + m.Length > s.Start) || !rules.Pairs.TryGetValue(m.Value.ToLowerInvariant(), out string? us)) return m.Value;
            if (m.Value == m.Value.ToUpperInvariant()) return m.Value;
            if (m.Value == m.Value.ToLowerInvariant()) return us;
            if (m.Value == char.ToUpperInvariant(m.Value[0]) + m.Value[1..].ToLowerInvariant() && SentenceStart(text[..m.Index])) return char.ToUpperInvariant(us[0]) + us[1..];
            return m.Value;
        });
    }
}
