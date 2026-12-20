using System.Text.RegularExpressions;

namespace PFlow.Core;

public sealed record TemplateCommand(DictationTemplate Template, string Text)
{
    public string OriginalText { get; init; } = Text;
    public static TemplateCommand? Parse(string source, Preferences preferences)
    {
        var command = Parse(source, preferences.Templates);
        if (command != null || preferences.DictionaryReplacements.Count == 0 ||
            !Regex.IsMatch(source, @"^\s*(?:template|templar|templet)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return command;

        // Add dictionary spellings to the names, leaving the original body untouched.
        var aliases = preferences.Templates.Select(t => {
            var names = (t.VoiceTriggers ?? []).Append(t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var heard = preferences.DictionaryReplacements.Where(r => names.Contains(r.Replacement) && !string.IsNullOrWhiteSpace(r.Heard))
                .Select(r => r.Heard);
            return t.WithReport(t.Name, [.. t.VoiceTriggers ?? [], .. heard], t.Prompt, t.Examples);
        });
        return Parse(source, aliases);
    }

    // Port of the Mac's explicit prefix command. A report mentioned inside a narration never switches templates.
    public static TemplateCommand? Parse(string source, IEnumerable<DictationTemplate> templates)
    {
        var catalog = templates.ToList();
        if (Regex.IsMatch(source, @"^\s*(?:template|templar|templet)(?![\p{L}\p{N}_'\u2019\-\u2011])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) {
            var command = ParseTemplate(source, catalog);
            if (command != null) return command;
            // An article may belong to another name in the catalog. Retry without it.
            string withoutArticle = Regex.Replace(source, @"^(\s*(?:template|templar|templet)[\s.,:;!?…—–]+)(?:a|an|the|my|our)\s+", "$1", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return withoutArticle == source ? null : ParseTemplate(withoutArticle, catalog);
        }
        return null;
    }
    static string[] Words(string value) => Regex.Matches(value.ToLowerInvariant().Replace('’', '\''), @"[\p{L}\p{N}]+(?:[\x27\u2019][\p{L}\p{N}]+)*").Select(m => m.Value).ToArray();
    static string[] DistinctWords(string value) {
        var distinct = new List<string>();
        foreach (string word in Words(value)) if (!distinct.Any(w => Same(w, word))) distinct.Add(word);
        return distinct.ToArray();
    }
    static bool Same(string a, string b) {
        string Stem(string w) => w.Length > 3 && w.EndsWith("s", StringComparison.Ordinal) ? w[..^1] : w;
        return a == b || Stem(a) == Stem(b) || a == b + "es" || b == a + "es";
    }
    static bool Covers(List<string> said, string[] name) => said.Count > 0 && name.Length > 0 && name.All(n => said.Any(w => Same(w, n))) && said.All(w => name.Any(n => Same(w, n)));
    static bool Starts(List<string> said, string[] name) => said.Count <= name.Length && said.Select((w, i) => Same(w, name[i])).All(x => x);
    static bool Runs(List<string> said, string[] name) => said.Count > 0 && said.Count <= name.Length && Enumerable.Range(0, name.Length - said.Count + 1).Any(i => Starts(said, name[i..]));

    static TemplateCommand? ParseTemplate(string source, List<DictationTemplate> templates, int scanUntil = int.MaxValue)
    {
        int start = Regex.Match(source, @"^\s*(?:template|templar|templet)(?![\p{L}\p{N}_'\u2019\-\u2011])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Length;
        // Spoken names are computed, so saved settings need no migration.
        var names = templates.Select(t => new[] { t.Name }.Concat(t.Name.Equals("General notes", StringComparison.OrdinalIgnoreCase) ? new[] { "notes" } : Array.Empty<string>()).Concat(t.VoiceTriggers ?? []).Select(Words).ToArray()).ToArray();
        var vocab = names.Select(ns => {
            var words = new List<string>();
            foreach (string w in ns.SelectMany(n => n)) if (!words.Any(k => Same(w, k))) words.Add(w);
            return words;
        }).ToArray();
        var matched = vocab.Select(v => new bool[v.Count]).ToArray();
        var said = new List<string>(); var namedOnce = new HashSet<int>();
        int end = start, previous = start;
        foreach (Match m in Regex.Matches(source[start..], @"[\p{L}\p{N}]+(?:[\x27\u2019][\p{L}\p{N}]+)*")) {
            int at = start + m.Index;
            if (at >= scanUntil) break;
            string gap = source[previous..at];
            if (previous != start && !gap.All(c => char.IsWhiteSpace(c) && c != '\r' && c != '\n' || "-\u2011'\u2019".Contains(c))) break;
            if (char.IsDigit(m.Value[0]) && gap.Any(c => "-+\u2013\u2212.,".Contains(c))) break;
            previous = at + m.Length;
            string word = m.Value.ToLowerInvariant().Replace('’', '\'');
            foreach (int i in Enumerable.Range(0, templates.Count)) if (names[i].Any(n => Covers(said, n)) || said.Count > 0 && Runs(said, Words(templates[i].Name)) && Same(said[^1], Words(templates[i].Name)[^1])) namedOnce.Add(i);
            var next = new List<string>(said) { word };
            bool adds = false;
            for (int i = 0; i < templates.Count; i++) {
                bool candidate = namedOnce.Count == 0 ? next.All(w => vocab[i].Any(k => Same(w, k)))
                    : names[i].Any(n => Starts(next, n) || namedOnce.Contains(i) && Runs(next, n));
                if (!candidate) continue;
                for (int j = 0; j < vocab[i].Count; j++) if (!matched[i][j] && Same(word, vocab[i][j])) { matched[i][j] = true; adds = true; }
            }
            if (adds) { said.Add(word); end = previous; }
            else if (said.Count > 0 || !new[] { "a", "an", "the", "my", "our" }.Contains(word)) break;
        }
        if (said.Count == 0 || said.All(w => new[] { "a", "an", "the", "my", "our", "of" }.Contains(w))) return null;
        string tail = source[end..].TrimStart();
        bool pausedWithBody = Regex.IsMatch(tail, @"^(?:[.,:;!?…]+\s+[^\s.,:;!?…]|[—–]\s*(?![\d.,])[^\s.,:;!?…])");
        var ranked = templates.Select((t, i) => new {
            Index = i, Template = t, Score = vocab[i].Count(k => said.Any(w => Same(w, k))),
            Exact = names[i].Any(n => Covers(said, n)) ? 1 : 0,
            Unsaid = Words(t.Name).Count(k => !said.Any(w => Same(w, k)))
        }).Where(x => x.Score > 0 && (
            names[x.Index].Any(n => Covers(said, n)) ||
            Runs(said, Words(x.Template.Name)) && names[x.Index].Any(n => n.Length <= said.Count && Covers(said.Take(n.Length).ToList(), n)) ||
            said.All(w => Words(x.Template.Name).Any(k => Same(w, k))) && DistinctWords(x.Template.Name).Count(k => said.Any(w => Same(w, k))) * 2 > DistinctWords(x.Template.Name).Length ||
            pausedWithBody && said.All(w => Words(x.Template.Name).Any(k => Same(w, k))))).OrderByDescending(x => x.Score).ThenByDescending(x => x.Exact).ThenBy(x => x.Unsaid).ToList();
        if (ranked.Count == 0) {
            // A complete spoken name/phrase may precede a word from a longer alias.
            // Keep that word as dictation rather than losing the already-clear command.
            if (said.Count > 1) {
                var last = Regex.Matches(source[start..end], @"[\p{L}\p{N}]+(?:[\x27\u2019][\p{L}\p{N}]+)*").Last();
                return ParseTemplate(source, templates, start + last.Index);
            }
            return null;
        }
        var best = ranked[0];
        if (ranked.Where(x => x.Score == best.Score && x.Exact == best.Exact && x.Unsaid == best.Unsaid).Select(x => x.Template.Id).Distinct().Count() != 1) return null;
        string body = source[end..].Trim();
        bool separated = false;
        if (body.Length > 0 && ".,:;!?…\u2014\u2013-".Contains(body[0])) {
            string rest = body[1..]; string magnitude = rest.TrimStart();
            bool decimalNumber = ".,".Contains(body[0]) && rest.Length > 0 && char.IsDigit(rest[0]);
            bool signedNumber = "-\u2013\u2212".Contains(body[0]) && magnitude.Length > 0 && (char.IsDigit(magnitude[0]) || magnitude.Length > 1 && ".,".Contains(magnitude[0]) && char.IsDigit(magnitude[1]));
            if (!decimalNumber && !signedNumber) { body = rest.Trim(); separated = true; }
        }
        string original = body;
        string firstWord = body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (!separated && body.Length > 0 && char.IsLower(body[0]) && !firstWord.Any(char.IsUpper)) body = char.ToUpperInvariant(body[0]) + body[1..];
        return new(best.Template, body) { OriginalText = original };
    }

}
