using System.Text.Json;
using System.Text.RegularExpressions;

namespace PFlow.Core;

/// Shared Settings wording loaded from embedded `shared/settings.json`.
public sealed partial class SettingsCopy
{
    public sealed record SectionsCopy(
        string Appearance,
        string Shortcut,
        string LiveText,
        string Dictation,
        string Speech,
        string General,
        string Updates,
        string Troubleshooting,
        string Privacy);

    public sealed record TemplatesPageCopy(string Title, string InUse, string Plain)
    {
        public string Subtitle(string? active) => InUse.Replace("{name}", string.IsNullOrWhiteSpace(active) ? Plain : active, StringComparison.Ordinal);
    }

    public sealed record PageRowCopy(string Title, string Subtitle);

    public sealed record PagesCopy(
        TemplatesPageCopy Templates,
        PageRowCopy Statistics,
        PageRowCopy History,
        PageRowCopy Dictionary);

    public sealed record ShortcutCopy(
        string ActivationKey,
        string Help,
        string UseAnotherKey,
        string UseAnotherKeyDetail,
        string PressKey,
        string Cancel,
        string LearningTitle,
        string LearningEscape,
        string LearningMac,
        string Saved,
        string Canceled)
    {
        public string HelpLine(string keyName) => Help.Replace("{key}", keyName, StringComparison.Ordinal);
        public string SavedLine(string keyName) => Saved.Replace("{key}", keyName, StringComparison.Ordinal);
    }

    public sealed record SwitchCopy(string Title, string Line);

    public sealed record SwitchesCopy(
        SwitchCopy Live,
        SwitchCopy Clipboard,
        SwitchCopy Sounds,
        SwitchCopy Paragraphs,
        SwitchCopy Cleanup,
        SwitchCopy CleanupMac,
        SwitchCopy Login,
        SwitchCopy Log);

    public sealed record DictationCopy(string Sound);

    public sealed record SpeechCopy(string Language, string Listeners, string MicBlocked, string OpenSettings)
    {
        public string MicBlockedLine(string os) => MicBlocked.Replace("{os}", os, StringComparison.Ordinal);
    }

    public sealed record UpdatesCopy(string CheckButton, string Note);

    public sealed record TroubleshootingCopy(string SaveTitle, string SaveDetail, string SaveButton);

    public sealed record PrivacyCopy(string Offline, string OfflineMac);

    public sealed record WordLimitsCopy(
        int AppearanceHelp,
        int PagesSubtitles,
        int ShortcutHelp,
        int LiveTextHelp,
        int DictationHelp,
        int SpeechCard,
        int GeneralHelp,
        int UpdatesHelp,
        int TroubleshootingHelp,
        int PrivacyHelp);

    public required SectionsCopy Sections { get; init; }
    public required PagesCopy Pages { get; init; }
    public required ShortcutCopy Shortcut { get; init; }
    public required SwitchesCopy Switches { get; init; }
    public required DictationCopy Dictation { get; init; }
    public required SpeechCopy Speech { get; init; }
    public required UpdatesCopy Updates { get; init; }
    public required TroubleshootingCopy Troubleshooting { get; init; }
    public required PrivacyCopy Privacy { get; init; }
    public required WordLimitsCopy WordLimits { get; init; }

    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static SettingsCopy Parse(string json) =>
        JsonSerializer.Deserialize<SettingsCopy>(json, JsonOptions)
        ?? throw new InvalidDataException("settings.json decoded to null.");

    public static SettingsCopy Shared { get; } = LoadEmbedded();

    static SettingsCopy LoadEmbedded()
    {
        using var stream = typeof(SettingsCopy).Assembly.GetManifestResourceStream("PFlow.SettingsCopy")
            ?? throw new InvalidOperationException("Embedded resource PFlow.SettingsCopy is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    [GeneratedRegex(@"[A-Za-z0-9][A-Za-z0-9'’.\-–/]*")]
    private static partial Regex WordToken();

    public static int CountWords(string text) => WordToken().Matches(text).Count;
}
