using System.Text.RegularExpressions;
using PFlow.Core;

namespace PFlow.Linux.Speech;

/// Normalizes common UK English speech-model spellings to US English while respecting dictionary terms.
public static partial class UsEnglishNormalizer
{
    static readonly Dictionary<string, string> Exact = new(StringComparer.OrdinalIgnoreCase) {
        ["behaviour"] = "behavior", ["behaviours"] = "behaviors",
        ["colour"] = "color", ["colours"] = "colors", ["coloured"] = "colored", ["colouring"] = "coloring",
        ["favour"] = "favor", ["favours"] = "favors", ["favoured"] = "favored", ["favouring"] = "favoring", ["favourite"] = "favorite", ["favourites"] = "favorites",
        ["honour"] = "honor", ["honours"] = "honors", ["honoured"] = "honored", ["honouring"] = "honoring",
        ["labour"] = "labor", ["labours"] = "labors", ["laboured"] = "labored", ["labouring"] = "laboring",
        ["neighbour"] = "neighbor", ["neighbours"] = "neighbors", ["neighbourhood"] = "neighborhood", ["neighbourhoods"] = "neighborhoods",
        ["flavour"] = "flavor", ["flavours"] = "flavors", ["flavoured"] = "flavored",
        ["humour"] = "humor", ["humoured"] = "humored",
        ["centre"] = "center", ["centres"] = "centers", ["centred"] = "centered",
        ["metre"] = "meter", ["metres"] = "meters",
        ["litre"] = "liter", ["litres"] = "liters",
        ["theatre"] = "theater", ["theatres"] = "theaters",
        ["licence"] = "license", ["licences"] = "licenses",
        ["defence"] = "defense", ["defences"] = "defenses",
        ["offence"] = "offense", ["offences"] = "offenses",
        ["pretence"] = "pretense",
        ["catalogue"] = "catalog", ["catalogues"] = "catalogs",
        ["dialogue"] = "dialog", ["dialogues"] = "dialogs",
        ["analogue"] = "analog",
        ["programme"] = "program", ["programmes"] = "programs",
        ["sceptic"] = "skeptic", ["sceptics"] = "skeptics", ["sceptical"] = "skeptical",
        ["judgement"] = "judgment", ["judgements"] = "judgments",
        ["artefact"] = "artifact", ["artefacts"] = "artifacts",
        ["grey"] = "gray",
        ["travelled"] = "traveled", ["travelling"] = "traveling", ["traveller"] = "traveler", ["travellers"] = "travelers",
        ["cancelled"] = "canceled", ["cancelling"] = "canceling",
        ["labelled"] = "labeled", ["labelling"] = "labeling",
        ["modelled"] = "modeled", ["modelling"] = "modeling",
        ["signalled"] = "signaled", ["signalling"] = "signaling",
        ["totalled"] = "totaled", ["totalling"] = "totaling",
        ["fulfil"] = "fulfill", ["fulfils"] = "fulfills", ["enrol"] = "enroll", ["enrols"] = "enrolls",
        ["instalment"] = "installment", ["instalments"] = "installments",
        ["whilst"] = "while", ["amongst"] = "among", ["learnt"] = "learned", ["spelt"] = "spelled",
        ["enquiry"] = "inquiry", ["enquiries"] = "inquiries",
        ["cheque"] = "check", ["cheques"] = "checks",
        ["aluminium"] = "aluminum",
        ["paralyse"] = "paralyze", ["paralysed"] = "paralyzed",
        ["analyse"] = "analyze", ["analysed"] = "analyzed", ["analysing"] = "analyzing", ["analyser"] = "analyzer",
    }; // us-english: allow

    static readonly string[] IseStems = [
        "organis", "authoris", "initialis", "realis", "recognis", "minimis", "maximis", "optimis",
        "summaris", "customis", "prioritis", "normalis", "serialis", "synchronis", "finalis", "categoris",
        "capitalis", "visualis", "standardis", "utilis", "apologis", "emphasis", "generalis", "specialis",
        "centralis", "digitis", "modernis", "personalis", "randomis", "sanitis", "stabilis", "memoris", "criticis"
    ]; // us-english: allow

    static readonly Regex WordPattern = BuildPattern();

    static Regex BuildPattern()
    {
        string exact = string.Join("|", Exact.Keys.OrderByDescending(k => k.Length));
        string stems = string.Join("|", IseStems);
        return new Regex($@"\b(?:(?<exact>{exact})|(?<stem>{stems})(?<suffix>e|es|ed|ing|ation|ations|er|ers))\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    public static string Normalize(string text, string language = "en", IEnumerable<string>? protectedVocabulary = null)
    {
        if (string.IsNullOrEmpty(text) || !TextProcessing.SupportsEnglishCleanup(language)) return text;

        var protectedWords = protectedVocabulary == null
            ? null
            : protectedVocabulary
                .Where(w => !string.IsNullOrWhiteSpace(w))
                .SelectMany(w => TokenPattern().Matches(w).Select(m => m.Value))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return WordPattern.Replace(text, match => {
            string original = match.Value;
            if (protectedWords != null && protectedWords.Contains(original)) return original;

            string replacement;
            if (match.Groups["exact"].Success) {
                replacement = Exact[original];
            } else {
                string stem = match.Groups["stem"].Value;
                string suffix = match.Groups["suffix"].Value;
                replacement = stem[..^1] + "z" + suffix;
            }
            return MatchCase(original, replacement);
        });
    }

    static string MatchCase(string source, string target)
    {
        if (source.All(c => !char.IsLetter(c) || char.IsUpper(c))) return target.ToUpperInvariant();
        if (char.IsUpper(source[0])) return char.ToUpperInvariant(target[0]) + target[1..];
        return target.ToLowerInvariant();
    }

    [GeneratedRegex(@"[\p{L}\p{M}]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}
