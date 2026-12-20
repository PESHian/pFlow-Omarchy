namespace PFlow.Core;

public readonly record struct TextModelAvailability(bool Supported, bool FilesPresent, bool Enabled)
{
    public bool Ready => Supported && FilesPresent && Enabled;
}

public enum TemplateTakeOutcome
{
    None,
    Succeeded,
    SpokenDidNotRun,
    SavedReadyFailed,
    SavedUnavailable
}

/// One shared rule (plan Settings item 7) for whether a template can be chosen,
/// clearing an unusable saved choice, deciding a take's outcome, and gating notices.
public static class TemplateAvailability
{
    public const string DidNotRunNotice = "Report unavailable. Kept your words.";
    public const string MissingModelReason = "Report templates need the local text model.";
    public const string DamagedModelReason = "The local text model is damaged. Download it again.";
    public const string UseLocalAISwitchTitle = "Use local AI for report templates";
    public const string UseLocalAISwitchLine = "On: writes reports from your words. Off: AI templates stay off.";

    public static string ModelStatusReason(bool damaged) => damaged ? DamagedModelReason : MissingModelReason;

    public static bool CanChoose(DictationTemplate? template, TextModelAvailability model) =>
        template == null || !template.NeedsAI || model.Ready;

    public static string? UnavailableReason(DictationTemplate? template, TextModelAvailability model)
    {
        if (CanChoose(template, model)) return null;
        return MissingModelReason;
    }

    /// Maps a take's template inputs to the outcome the notice gate evaluates (item 7c).
    public static TemplateTakeOutcome Outcome(DictationTemplate? template, TextModelAvailability model, bool spoken, bool modelSucceeded)
    {
        if (template == null) return TemplateTakeOutcome.None;
        if (!template.NeedsAI) return TemplateTakeOutcome.Succeeded;
        if (!CanChoose(template, model)) return spoken ? TemplateTakeOutcome.SpokenDidNotRun : TemplateTakeOutcome.SavedUnavailable;
        if (modelSucceeded) return TemplateTakeOutcome.Succeeded;
        return spoken ? TemplateTakeOutcome.SpokenDidNotRun : TemplateTakeOutcome.SavedReadyFailed;
    }

    /// Clears a saved template that cannot run now to Plain dictation. Returns true when cleared.
    public static bool ClearUnavailableSaved(Preferences preferences, TextModelAvailability model)
    {
        if (!preferences.ActiveTemplateId.HasValue) return false;
        var saved = preferences.Templates.FirstOrDefault(t => t.Id == preferences.ActiveTemplateId.Value);
        if (saved != null && CanChoose(saved, model)) return false;
        preferences.ActiveTemplateId = null;
        return true;
    }
}

/// Process-lifetime gate for Settings item 7c: a ready-model failure on a saved template
/// shows once, then stays quiet until a template take succeeds or pFlow restarts.
public sealed class TemplateNoticeGate
{
    readonly object sync = new();
    bool savedFailureNotified;

    public string? TakeNotice(TemplateTakeOutcome outcome, bool delivered)
    {
        lock (sync) {
            if (outcome == TemplateTakeOutcome.Succeeded) {
                savedFailureNotified = false;
                return null;
            }
            if (!delivered) return null;
            return outcome switch {
                TemplateTakeOutcome.SpokenDidNotRun => TemplateAvailability.DidNotRunNotice,
                TemplateTakeOutcome.SavedReadyFailed => NotifySavedFailureOnce(),
                _ => null
            };
        }
    }

    string? NotifySavedFailureOnce()
    {
        if (savedFailureNotified) return null;
        savedFailureNotified = true;
        return TemplateAvailability.DidNotRunNotice;
    }
}

/// Identity of a local model file on disk without reading its bytes.
public readonly record struct ModelFileStamp(string Path, long Length, long WrittenUtcTicks);

/// Tracks whether the local text model file was already verified or failed verification.
/// Availability checks never hash the file; a rejected stamp stays unavailable until replaced or re-downloaded.
public sealed class TextModelFileState
{
    readonly object sync = new();
    ModelFileStamp? verified;
    ModelFileStamp? damaged;

    public bool HasDamaged { get { lock (sync) return damaged.HasValue; } }
    public bool IsVerified(ModelFileStamp stamp) { lock (sync) return verified == stamp; }
    public bool IsDamaged(ModelFileStamp stamp) { lock (sync) return damaged == stamp; }

    public void MarkVerified(ModelFileStamp stamp)
    {
        lock (sync) {
            verified = stamp;
            damaged = null;
        }
    }

    public bool MarkDamaged(ModelFileStamp stamp)
    {
        lock (sync) {
            verified = null;
            if (damaged == stamp) return false;
            damaged = stamp;
            return true;
        }
    }

    public void ClearDamaged()
    {
        lock (sync) damaged = null;
    }

    public static string Serialize(ModelFileStamp stamp) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{stamp.Length}\n{stamp.WrittenUtcTicks}\n{stamp.Path}");

    public static ModelFileStamp? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length < 3
            || !long.TryParse(lines[0], System.Globalization.CultureInfo.InvariantCulture, out long length)
            || !long.TryParse(lines[1], System.Globalization.CultureInfo.InvariantCulture, out long ticks)
            || string.IsNullOrWhiteSpace(lines[2])) return null;
        return new(lines[2], length, ticks);
    }
}
