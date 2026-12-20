using PFlow.Core;
using PFlow.Linux.Speech;

namespace PFlow.Linux.Insertion;

internal sealed record RetryCard(long Version, string Title, string Detail, string Notice, bool CanTry, bool Busy,
    string? Words = null, bool UnsavedLive = false)
{
    internal bool NoticeOnly => Words == null && !CanTry && !Busy;
    internal bool CanClose => Words != null || NoticeOnly;
}

// One queue per app. Only the head may run. Actions belong to a particular rendering,
// so a stale click can never delete or retry the next recording.
internal sealed class FailedRecordings(LinuxSpeechManager speech, LinuxInsertionCoordinator insertion, Func<LinuxReports?>? reports = null) : IDisposable
{
    internal const int Limit = 20 * 60 * FinishedPiecePlanner.Rate;
    const string Reminder = "pFlow still has the recording. It is gone when you quit pFlow.";
    record Take(float[] Samples, Preferences Preferences, string? App);
    readonly Queue<Take> waiting = new();
    // Unsaved text must outlive the next take. Only the head is shown, with no recording attached.
    readonly Queue<string> unsaved = new();
    readonly object sync = new();
    CancellationTokenSource? running;
    RetryCard? result;
    bool failed, disposed, recording, full;
    int lost;
    long version;
    internal event Action? Changed;

    internal bool WhileIdle(Func<bool> action)
    {
        lock (sync) return running == null && action();
    }

    internal RetryCard? Current {
        get {
            lock (sync) {
                if (disposed || recording) return null;
                if (unsaved.TryPeek(out var words))
                    return new(version, InsertionPrompt.Title, "Couldn't save to History. Copy your words now.",
                        "", false, false, words, UnsavedLive: true);
                if (result != null) return result with { Version = version };
                if (waiting.Count == 0 && lost == 0) return null;
                string loss = lost == 1 ? "pFlow couldn't keep the last recording." : $"pFlow couldn't keep {lost} recordings.";
                string notice = lost == 0 ? "" : loss + " " + (full ?
                    "3 recordings are waiting. Try one again or delete it." : "There wasn't enough room for the whole recording.");
                if (waiting.Count == 0) return new(version, loss,
                    "There wasn't enough room for the whole recording.", "", false, false);
                string detail = (failed ? "Still no words. " : "") + Reminder;
                if (waiting.Count > 1) detail += $" {waiting.Count} recordings waiting. Oldest first.";
                return new(version, running != null ? "Trying again…" : "pFlow couldn't turn your recording into words",
                    detail, notice, running == null, running != null);
            }
        }
    }

    internal void BeginTake()
    {
        lock (sync) {
            if (waiting.Count == 0) lost = 0;
            recording = true;
            Interrupt();
            version++;
        }
    }

    internal void EndTake()
    {
        lock (sync) { recording = false; version++; }
        Changed?.Invoke();
    }

    internal void Add(float[] samples, Preferences prefs, string? app)
    {
        lock (sync) {
            if (disposed) return;
            if (waiting.Count == 3 || samples.Length > Limit) {
                full = waiting.Count == 3;
                lost++;
            } else waiting.Enqueue(new(samples, prefs, app));
            version++;
        }
    }

    internal void KeepUnsaved(string words)
    {
        lock (sync) {
            if (disposed) return;
            unsaved.Enqueue(words);
            version++;
        }
    }

    void Interrupt()
    {
        if (running == null) return;
        _ = running.CancelAsync();
        running = null;
        failed = false;
    }

    internal void Delete(long id)
    {
        lock (sync) {
            if (disposed || recording || id != version || unsaved.Count != 0 || result != null || waiting.Count == 0) return;
            Interrupt();
            waiting.Dequeue();
            failed = false;
            lost = 0;
            version++;
        }
        Changed?.Invoke();
    }

    internal void CloseResult(long id)
    {
        lock (sync) {
            if (disposed || recording || id != version) return;
            if (unsaved.Count != 0) unsaved.Dequeue();
            else if (result != null) result = null;
            else if (waiting.Count == 0) lost = 0;
            else return;
            version++;
        }
        Changed?.Invoke();
    }

    internal async Task TryAsync(long id)
    {
        Take take;
        using var attempt = new CancellationTokenSource();
        lock (sync) {
            if (disposed || recording || id != version || unsaved.Count != 0 || result != null || running != null || waiting.Count == 0) return;
            take = waiting.Peek();
            running = attempt;
            lost = 0;
            failed = false;
            version++;
        }
        Changed?.Invoke();
        try {
            var (text, cleanupFailed) = await Task.Run(() => speech.RetryAsync(take.Samples, take.Preferences, attempt.Token), attempt.Token);
            attempt.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text)) return;
            string words;
            try { (words, _) = await LinuxReports.ApplyAsync(text, take.Preferences, reports?.Invoke(), attempt.Token); }
            catch { words = text; cleanupFailed = true; }
            if (string.IsNullOrWhiteSpace(words)) return;
            await insertion.OnHistoryThreadAsync(() => {
                lock (sync) {
                    if (running != attempt) return false;
                    bool saved = insertion.SaveRecovered(words, take.Samples.Length / 16000d, take.App, "Saved in History");
                    waiting.Dequeue();
                    running = null;
                    string detail = !saved ? "Couldn't save to History. Copy your words now." :
                        cleanupFailed ? "pFlow couldn’t finish cleaning up your words. Copy them now." : "Saved in History";
                    result = new(++version, "Your words are ready", detail, "", false, false, words);
                    return true;
                }
            });
        } catch (Exception) { /* The original remains first unless interrupted or deleted. */ }
        finally {
            lock (sync) {
                if (running == attempt) { running = null; failed = true; version++; }
            }
            Changed?.Invoke();
        }
    }

    public void Dispose()
    {
        lock (sync) {
            disposed = true;
            Interrupt();
            waiting.Clear();
            unsaved.Clear();
            result = null;
            version++;
        }
    }
}
