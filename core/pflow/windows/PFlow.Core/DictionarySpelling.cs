using System.Text.RegularExpressions;

namespace PFlow.Core;

// Both exact substitutions and case aliases use the original text, once.
public static class DictionarySpelling
{
    public sealed record Candidate(int Id, int Start, string Heard, string Write, IReadOnlyList<string> Forms, string Context);
    sealed record Edit(int Start, int Length, string Heard, string Write);
    static readonly HashSet<string> EnglishWords = LoadWords();
    static HashSet<string> LoadWords()
    {
        using var stream = typeof(DictionarySpelling).Assembly.GetManifestResourceStream("PFlow.DictionaryEnglishWords");
        if (stream == null) return [];
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    public static bool IsOrdinary(string phrase)
    {
        var words = Regex.Matches(phrase, @"\p{L}+");
        return words.Count != 0 && words.All(w => EnglishWords.Contains(w.Value));
    }
    static List<Edit> Edits(string text, IEnumerable<DictionaryEntry> entries)
    {
        var valid = entries.Where(x => !string.IsNullOrWhiteSpace(x.Heard) && !string.IsNullOrWhiteSpace(x.Replacement)).ToList();
        var aliases = valid.Where(x => !IsOrdinary(x.Replacement)).Select(x => new DictionaryEntry { Heard = x.Replacement, Replacement = x.Replacement });
        var rules = valid.Concat(aliases).OrderByDescending(x => x.Heard.Length)
            .GroupBy(x => string.Join(" ", Regex.Split(x.Heard.Trim(), @"\s+")), StringComparer.OrdinalIgnoreCase).Select(x => x.First()).ToList();
        if (rules.Count == 0) return [];
        var patterns = rules.Select(x => string.Join(@"\s+", Regex.Split(x.Heard.Trim(), @"\s+").Select(Regex.Escape))).ToList();
        var expression = @"(?<![\p{L}\p{M}\p{N}_])(?:" + string.Join("|", patterns.Select((p, i) => $"(?<r{i}>{p})")) + @")(?![\p{L}\p{M}\p{N}_])";
        return Regex.Matches(text, expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2))
            .Select(match => new Edit(match.Index, match.Length, match.Value,
                rules[Enumerable.Range(0, rules.Count).First(i => match.Groups[$"r{i}"].Success)].Replacement)).ToList();
    }
    static IReadOnlyList<string> OrdinaryForms(string heard)
    {
        string lower = heard.ToLowerInvariant();
        if (lower.Contains(' ')) return [lower];
        string[] variants = [lower, lower + "s", lower + "es", lower.EndsWith('s') ? lower[..^1] : lower,
            lower.EndsWith("es") ? lower[..^2] : lower, lower.EndsWith('y') ? lower[..^1] + "ies" : lower,
            lower.EndsWith("ies") ? lower[..^3] + "y" : lower];
        return variants.Where(EnglishWords.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }
    static List<Candidate> Candidates(string text, List<Edit> edits, IReadOnlyList<DictionaryEntry> rules)
    {
        var candidates = new List<Candidate>();
        for (int i = 0; i < edits.Count; i++) {
            var e = edits[i];
            int begin = Math.Max(0, e.Start - 160), end = Math.Min(text.Length, e.Start + e.Length + 160);
            string context = text[begin..end];
            if (!e.Heard.Equals(e.Write, StringComparison.OrdinalIgnoreCase) && IsOrdinary(e.Heard))
                candidates.Add(new Candidate(i, e.Start, e.Heard, e.Write, [e.Heard], context));
            else if (e.Heard.Equals(e.Write, StringComparison.OrdinalIgnoreCase) && !IsOrdinary(e.Write)
                && rules.FirstOrDefault(r => r.Replacement.Equals(e.Heard, StringComparison.OrdinalIgnoreCase) && IsOrdinary(r.Heard)) is { } rule)
                candidates.Add(new Candidate(i, e.Start, rule.Heard, e.Write, OrdinaryForms(rule.Heard), context));
        }
        return candidates;
    }
    public static string Apply(string text, IEnumerable<DictionaryEntry> rules) => Apply(text, Edits(text, rules), new Dictionary<int, string>());
    static string Apply(string text, List<Edit> edits, IReadOnlyDictionary<int, string> choices)
    {
        for (int i = edits.Count - 1; i >= 0; i--) {
            var e = edits[i]; text = text[..e.Start] + (choices.TryGetValue(i, out var word) ? word : e.Write) + text[(e.Start + e.Length)..];
        }
        return text;
    }
    public static async Task<string> Resolve(string text, IEnumerable<DictionaryEntry> rules,
        Func<string, IReadOnlyList<Candidate>, CancellationToken, Task<IReadOnlyDictionary<int, string>>>? judge,
        CancellationToken cancel = default, TimeSpan? limit = null, bool parakeet = false, Action<string>? log = null)
    {
        cancel.ThrowIfCancellationRequested();
        var list = rules.ToList(); var edits = Edits(text, list); var candidates = Candidates(text, edits, list);
        string Finish(IReadOnlyDictionary<int, string> selected) {
            int cases = edits.Count(e => !e.Heard.Equals(e.Write, StringComparison.Ordinal) && e.Heard.Equals(e.Write, StringComparison.OrdinalIgnoreCase));
            int swaps = edits.Select((e, i) => (e, i)).Count(x => x.e.Heard != (selected.TryGetValue(x.i, out var word) ? word : x.e.Write));
            log?.Invoke($"dictionary counts: matched={edits.Count} case={cases} swaps={swaps}");
            return Apply(text, edits, selected);
        }
        if (parakeet) {
            var kept = edits.Select((e, i) => (e, i)).Where(x => IsOrdinary(x.e.Heard) && !x.e.Heard.Equals(x.e.Write, StringComparison.OrdinalIgnoreCase)).ToDictionary(x => x.i, x => x.e.Heard);
            log?.Invoke($"dictionary meaning skipped for Parakeet: {kept.Count}");
            return Finish(kept);
        }
        if (judge == null || candidates.Count == 0 || candidates.Count > 24) { log?.Invoke("dictionary meaning not asked: unavailable or no candidates"); return Finish(new Dictionary<int, string>()); }
        log?.Invoke($"dictionary meaning asked: {candidates.Count}");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(limit ?? TimeSpan.FromSeconds(1));
        IReadOnlyDictionary<int, string> choices = new Dictionary<int, string>();
        try {
            choices = await judge(text, candidates, timeout.Token).WaitAsync(timeout.Token);
            log?.Invoke($"dictionary meaning answered: {choices.Count}");
            if (choices.Any(item => !candidates.Any(c => c.Id == item.Key && c.Forms.Contains(item.Value)))) choices = new Dictionary<int, string>();
        } catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { log?.Invoke("dictionary meaning timed out"); }
        catch (Exception error) when (error is not OperationCanceledException) { }
        cancel.ThrowIfCancellationRequested();
        return Finish(choices);
    }
}
