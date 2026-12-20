using PFlow.Core;
using PFlow.Linux.Platform;
using PFlow.Windows;

namespace PFlow.Linux.Insertion;

internal sealed class LinuxReports(string root, string assets, Action<string>? log = null, LocalTextModel? engine = null)
{
    readonly LocalTextModel model = engine ?? new LocalTextModel(root, assets);

    internal LinuxReports(LinuxPaths paths, Action<string> log)
        : this(Path.Combine(paths.UserDataDirectory, "text-model"), paths.AppBaseDirectory, log) { }

    internal TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(3);
    internal TextModelAvailability Availability(Preferences preferences) => model.Availability(preferences);
    internal bool Damaged => model.Damaged;
    internal string UnavailableStatus => model.UnavailableStatus;
    internal event Action? AvailabilityChanged { add => model.AvailabilityChanged += value; remove => model.AvailabilityChanged -= value; }
    internal bool EngineInstalled => File.Exists(Path.Combine(assets, "text-engine", "llama-completion"));
    internal bool ClearUnavailable(Preferences prefs) => TemplateAvailability.ClearUnavailableSaved(prefs, Availability(prefs));

    internal bool ClearUnavailable(Preferences prefs, Func<bool> save)
    {
        var previous = prefs.ActiveTemplateId;
        if (!ClearUnavailable(prefs)) return false;
        if (save()) return true;
        prefs.ActiveTemplateId = previous;
        return false;
    }

    internal bool SetEnabled(Preferences prefs, bool enabled, Func<bool> save)
    {
        var previous = (prefs.UseLocalAI, prefs.ActiveTemplateId);
        prefs.UseLocalAI = enabled;
        ClearUnavailable(prefs);
        if (save()) return true;
        (prefs.UseLocalAI, prefs.ActiveTemplateId) = previous;
        return false;
    }

    internal static string DownloadStatus(double fraction)
    {
        static string Size(double bytes) => bytes >= 1e9
            ? (bytes / 1e9).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB"
            : Math.Round(bytes / 1e6).ToString(System.Globalization.CultureInfo.InvariantCulture) + " MB";
        return $"Downloading… {Size(fraction * LocalTextModel.Size)} of {Size(LocalTextModel.Size)}";
    }

    internal bool Downloading { get; private set; }

    internal async Task Download(IProgress<double> progress, CancellationToken cancel)
    {
        if (Downloading) return;
        Downloading = true;
        try {
            LinuxPaths.EnsurePrivateDirectory(root);
            model.SweepPartials();
            await model.Download(progress, cancel);
        } finally { Downloading = false; }
    }

    internal static bool Requested(string text, Preferences prefs) =>
        (TemplateCommand.Parse(text, prefs)?.Template ?? prefs.Templates.FirstOrDefault(t => t.Id == prefs.ActiveTemplateId))?.NeedsAI == true;

    internal static async Task<(string Text, TemplateTakeOutcome Outcome)> ApplyAsync(
        string text, Preferences prefs, LinuxReports? reports = null, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return (text, TemplateTakeOutcome.None);
        var spoken = TemplateCommand.Parse(text, prefs);
        var template = spoken?.Template ?? prefs.Templates.FirstOrDefault(t => t.Id == prefs.ActiveTemplateId);
        if (template == null) return (text, TemplateTakeOutcome.None);
        string source = template.NeedsAI ? (spoken?.OriginalText ?? text) : (spoken?.Text ?? text);
        if (!template.NeedsAI) return (RichText.Render(source, template).Text, TemplateTakeOutcome.Succeeded);
        var availability = reports?.Availability(prefs) ?? default;
        if (reports != null && availability.Ready) {
            try {
                var result = await reports.Generate(source, template, prefs, cancel);
                if (result is { } report && !string.IsNullOrWhiteSpace(report.Text))
                    return (report.Text, TemplateTakeOutcome.Succeeded);
            } catch (Exception) when (!cancel.IsCancellationRequested) {
                reports.RecordFailure();
            }
        }
        return (source, TemplateAvailability.Outcome(template, availability, spoken != null, modelSucceeded: false));
    }

    void RecordFailure() => log?.Invoke("report refused: local engine");

    async Task<(string Text, string? Rtf)?> Generate(string source, DictationTemplate template, Preferences prefs, CancellationToken cancel)
    {
        LinuxPaths.EnsurePrivateDirectory(root);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(Timeout);
        return await model.Report(source, template, root, timeout.Token, prefs.RecognitionTerms, log);
    }
}
