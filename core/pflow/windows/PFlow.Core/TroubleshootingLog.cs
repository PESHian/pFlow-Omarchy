using System.Globalization;
using System.Text;

namespace PFlow.Core;

/// W5, the Mac's Settings > Troubleshooting log (Sources/Services/TroubleshootingLog.swift). Off until the person
/// turns it on, and off for an install whose settings never had the switch. While off nothing is kept anywhere: no
/// file, and the diagnostic recorder keeps no take. While on, pFlow's step lines (what it did and why; app names
/// only through PrivateLog.AppLabel; never dictated words, field text, the clipboard, window titles or paths) go to
/// <data folder>\Logs\pFlow.log, 1 MB per file plus one older file, and the recorder keeps the recent takes.
/// "Save log…" joins both into one file (Report). Turning it off deletes the files and the recorder's takes, and
/// deletes the files again a few seconds later to catch a late line. The always-on insertion.log and
/// last-error.txt of 0.1.28 and earlier are deleted when pFlow starts.
public sealed class TroubleshootingLog
{
    /// Per file; at this size it becomes the one older file and a new one starts.
    public const long MaxBytes = 1_000_000;
    public const string FolderName = "Logs", FileName = "pFlow.log", OlderFileName = "pFlow (older).log";
    /// Longest line kept, so a caller's mistake cannot put a paragraph in the log.
    public const int MaxLineLength = 1000;
    /// What the always-on log of 0.1.28 and earlier left in the data folder.
    public static readonly string[] RetiredFiles = ["insertion.log", Path.Combine("Updates", "last-error.txt")];
    /// After the switch goes off, the files are deleted once more this much later (the Mac does the same).
    public static readonly TimeSpan ClearAgainAfter = TimeSpan.FromSeconds(3);

    readonly object sync = new();
    readonly DiagnosticRecorder recorder;
    readonly Func<DateTimeOffset> now;
    readonly TimeSpan clearAgainAfter;
    volatile bool on;

    /// <data folder>\Logs: it follows the build's identity (pFlow, or pFlow Dev), like every other data file.
    public string Folder { get; }
    public bool On => on;

    TroubleshootingLog(string dataDirectory, bool on, DiagnosticRecorder recorder, Func<DateTimeOffset>? now, TimeSpan? clearAgainAfter)
    {
        Folder = Path.Combine(dataDirectory, FolderName); this.on = on; this.recorder = recorder;
        this.now = now ?? (() => DateTimeOffset.Now); this.clearAgainAfter = clearAgainAfter ?? ClearAgainAfter;
    }

    /// pFlow starting with the saved switch: the retired always-on files go; with the log off, any file an earlier
    /// run left goes too; the recorder keeps takes only while the log is on.
    public static TroubleshootingLog Start(string dataDirectory, bool on, DiagnosticRecorder recorder, Func<DateTimeOffset>? now = null, TimeSpan? clearAgainAfter = null)
    {
        var log = new TroubleshootingLog(dataDirectory, on, recorder, now, clearAgainAfter);
        foreach (string retired in RetiredFiles) Delete(Path.Combine(dataDirectory, retired));
        recorder.Keeping = on;
        if (!on) lock (log.sync) log.DeleteFiles();
        return log;
    }

    /// One line as the log keeps it: stamped, paths replaced (PrivateLog.Scrub), control characters as spaces (one
    /// line stays one line) and cut at MaxLineLength.
    public static string Entry(string line, DateTimeOffset at)
    {
        string scrubbed = PrivateLog.Scrub(line);
        var clean = new StringBuilder(Math.Min(scrubbed.Length, MaxLineLength + 1));
        foreach (char c in scrubbed) {
            if (clean.Length >= MaxLineLength) { clean.Append('…'); break; }
            clean.Append(char.IsControl(c) ? ' ' : c);
        }
        return at.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture) + " " + clean;
    }

    /// Adds one step line while the log is on (nothing at all while it is off). Returns the line as kept.
    public string Append(string line)
    {
        string entry = Entry(line, now());
        if (!on) return entry;
        lock (sync) {
            if (!on) return entry;
            try {
                Directory.CreateDirectory(Folder);
                string current = Path.Combine(Folder, FileName);
                if (new FileInfo(current) is { Exists: true, Length: >= MaxBytes }) File.Move(current, Path.Combine(Folder, OlderFileName), true);
                File.AppendAllText(current, entry + Environment.NewLine);
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* the log is never worth a failure */ }
        }
        return entry;
    }

    /// The switch. Off deletes every file and the recorder's takes now, and the files again `ClearAgainAfter`
    /// later unless it was turned on meanwhile; the returned task is that second delete (tests wait for it).
    public Task Switch(bool on)
    {
        lock (sync) { this.on = on; if (!on) DeleteFiles(); }
        recorder.Keeping = on;
        if (on) return Task.CompletedTask;
        return Task.Delay(clearAgainAfter).ContinueWith(_ => { lock (sync) if (!this.on) DeleteFiles(); }, TaskScheduler.Default);
    }

    /// Every kept line, oldest first.
    public IReadOnlyList<string> Lines()
    {
        var lines = new List<string>();
        lock (sync) {
            foreach (string name in new[] { OlderFileName, FileName }) {
                string path = Path.Combine(Folder, name);
                try { if (File.Exists(path)) lines.AddRange(File.ReadAllLines(path).Where(line => line.Length > 0)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        return lines;
    }

    /// The file "Save log…" writes: what it is and when it was saved, the short `header` (pFlow version, Windows
    /// version and build, architecture and the settings summary; no paths), the log lines, then the recent takes.
    public string Report(IEnumerable<DiagField> header)
    {
        var text = new StringBuilder();
        text.AppendLine("pFlow troubleshooting log");
        text.AppendLine("Saved " + now().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture) + ". Steps only: never your words, what is in your fields, the clipboard, window titles or file paths.");
        text.AppendLine();
        text.AppendLine("[pFlow and Windows]");
        foreach (var field in header) text.Append(DiagnosticRecorder.Key(field.Key)).Append(": ").AppendLine(DiagnosticRecorder.Value(field.Value, 160));
        text.AppendLine();
        text.AppendLine("[log]");
        var lines = Lines();
        if (lines.Count == 0) text.AppendLine("(no lines yet)");
        foreach (string line in lines) text.AppendLine(PrivateLog.Scrub(line));
        text.AppendLine();
        text.Append(recorder.Recent());
        return text.ToString();
    }

    /// The name the save dialog suggests (the Mac's: "pFlow log 2026-10-28 1930.txt").
    public static string SuggestedName(DateTime at) => "pFlow log " + at.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture) + ".txt";

    /// The log's own two files, then its folder when nothing else is in it. Only these names: never a folder
    /// deleted with whatever it holds. Under `sync`.
    void DeleteFiles()
    {
        foreach (string name in new[] { FileName, OlderFileName }) Delete(Path.Combine(Folder, name));
        try { if (Directory.Exists(Folder) && !Directory.EnumerateFileSystemEntries(Folder).Any()) Directory.Delete(Folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* tried again at the next start or switch */ }
    }
}
