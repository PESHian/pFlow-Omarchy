using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using PFlow.Core;

namespace PFlow.Linux.Speech;

public sealed record DictationResult(
    string Text,
    string SelectedListener,
    string UsedListener,
    bool FellBack,
    string? FallbackReason,
    double RecognitionMs);

// Count requests at the worker, but answers only at the end of a whole pass.
internal sealed class FinalAttempts
{
    public bool Started { get; set; }
    public bool Answered { get; set; }
    public bool AllFailed => Started && !Answered;
}

/// Manages local Parakeet and Whisper workers, keeping only the active listener loaded.
public sealed class LinuxSpeechManager : IDisposable
{
    readonly Func<CancellationToken, Task<IParakeetEngine>> startParakeet;
    readonly Func<bool, CancellationToken, Task<IWhisperEngine>> startWhisper;
    readonly TroubleshootingLog? log;
    readonly string architecture;
    readonly SemaphoreSlim gate = new(1);
    bool cleanupFailed, whisperBase;
    readonly Func<CancellationToken, Task<IWhisperEngine>>? startBase;
    volatile string? activeId;
    internal event Action<ListenerPack>? VerificationFailed;
    internal string? ActiveId { get => activeId; private set => activeId = value; }

    internal LinuxSpeechManager(string engines, string models, ListenerFiles files, TroubleshootingLog? log)
        : this(async ct => await LinuxParakeetWorker.StartAsync(engines, await files.WorkerRoot(ListenerPack.Parakeet, ct), ct),
            async (_, ct) => await LinuxWhisperWorker.StartAsync(engines, await files.WorkerRoot(ListenerPack.Small, ct), false, ct),
            RuntimeInformation.ProcessArchitecture.ToString(), log,
            async ct => await LinuxWhisperWorker.StartAsync(engines, models, false, ct, baseOnly: true)) { }

    internal async Task<LinuxSpeechManager> Prepare(ListenerPack pack, CancellationToken token)
    {
        var next = new LinuxSpeechManager(startParakeet, startWhisper, architecture, log, startBase);
        try {
            if (pack == ListenerPack.Parakeet) await next.EnsureParakeetAsync(token);
            else await next.EnsureWhisperAsync(pack == ListenerPack.Base, token);
            next.ActiveId = pack.Id;
            return next;
        } catch { next.Dispose(); throw; }
    }

    // The caller holds the take and retry locks. Dispose the old workers outside them.
    internal bool Swap(LinuxSpeechManager next, Action save)
    {
        if (!gate.Wait(0)) return false;
        try {
            save();
            (parakeet, next.parakeet) = (next.parakeet, parakeet);
            (whisper, next.whisper) = (next.whisper, whisper);
            whisperBase = next.whisperBase;
            ActiveId = next.ActiveId;
            return true;
        } finally { gate.Release(); }
    }

    IParakeetEngine? parakeet;
    IWhisperEngine? whisper;

    public LinuxSpeechManager(
        string enginesDirectory,
        string modelsDirectory,
        TroubleshootingLog? log = null)
        : this(enginesDirectory, modelsDirectory, new ListenerFiles(modelsDirectory,
            new Platform.LinuxPaths().UserDataDirectory), log)
    { }

    internal LinuxSpeechManager(
        Func<CancellationToken, Task<IParakeetEngine>> startParakeet,
        Func<bool, CancellationToken, Task<IWhisperEngine>> startWhisper,
        string architecture,
        TroubleshootingLog? log = null,
        Func<CancellationToken, Task<IWhisperEngine>>? startBase = null)
    {
        this.startParakeet = startParakeet;
        this.startWhisper = startWhisper;
        this.startBase = startBase;
        this.architecture = architecture;
        this.log = log;
    }

    public async Task PrewarmAsync(Preferences preferences, CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        try {
            string selected = SpeechListeners.Resolve(preferences.SpeechListener);
            string language = string.IsNullOrWhiteSpace(preferences.Language) ? "en" : preferences.Language;
            if (selected == SpeechListeners.Parakeet && ParakeetModel.Supports(language, architecture)) {
                await EnsureParakeetAsync(cancel);
            } else {
                await EnsureWhisperAsync(selected == SpeechListeners.Base, cancel);
            }
        } catch {
            // The next take retries and handles fallback cleanly.
        } finally {
            gate.Release();
        }
    }

    public ParakeetPieces? BeginPieces(Preferences prefs, CancellationToken take)
        => BeginPieces(prefs, take, null);

    internal ParakeetPieces? BeginPieces(Preferences prefs, CancellationToken take, FinalAttempts? attempts)
    {
        if ((ActiveId ?? SpeechListeners.Resolve(prefs.SpeechListener)) != SpeechListeners.Parakeet ||
            !ParakeetModel.Supports(prefs.Language, architecture)) return null;
        return new ParakeetPieces(async (samples, restart, cancel) => {
            await gate.WaitAsync(cancel);
            try {
                if (restart) DisposeParakeet();
                if (attempts != null) attempts.Started = true;
                var engine = await EnsureParakeetAsync(cancel);
                var result = await engine.TranscribeAsync(samples, cancel);
                log?.Append($"parakeet piece: samples={samples.Length} words={TextProcessing.WordCount(result.Text)} retry={(restart ? 1 : 0)}");
                return result.Text;
            } finally { gate.Release(); }
        }, take);
    }

    public Task<DictationResult> TranscribeAsync(
        float[] samples,
        Preferences preferences,
        CancellationToken cancel, ParakeetPieces? pieces = null) =>
        FinishAsync(samples, preferences, cancel, pieces, new());

    internal async Task<DictationResult> FinishAsync(float[] samples, Preferences preferences,
        CancellationToken cancel, ParakeetPieces? pieces, FinalAttempts attempts, bool replay = false)
    {
        if (samples.Length == 0) {
            string selected = SpeechListeners.Resolve(preferences.SpeechListener);
            return new("", selected, selected, false, null, 0);
        }

        // The tail also uses the engine gate. Drain it before locking for final routing.
        bool split = pieces is { Cuts: > 0 } || samples.Length > 300 * FinishedPiecePlanner.Rate;
        string? joined = split ? await ParakeetPieces.FinishRecording(pieces, samples.Length,
            () => Task.FromResult<string?>(null), message => log?.Append(message), cancel) : null;
        await gate.WaitAsync(cancel);
        try {
            string selected = SpeechListeners.Resolve(preferences.SpeechListener);
            string choice = ActiveId ?? selected;
            bool useParakeet = choice == SpeechListeners.Parakeet;
            string language = string.IsNullOrWhiteSpace(preferences.Language) ? "en" : preferences.Language;
            bool supported = ParakeetModel.Supports(language, architecture);
            string prompt = TextProcessing.RecognitionPrompt(preferences.RecognitionTerms);

            string used = selected;
            bool fellBack = choice != selected;
            string? fallbackReason = fellBack ? "unavailable" : null;
            double recognitionMs = 0;

            var watch = Stopwatch.StartNew();
            string rawText = await SpeechListeners.Finish(
                selected: useParakeet,
                supported: supported,
                primary: async () => {
                    DisposeWhisper();
                    if (split) {
                        if (joined != null) attempts.Answered = true;
                        return joined;
                    }
                    attempts.Started = true;
                    var engine = await EnsureParakeetAsync(cancel);
                    var (text, ms) = await engine.TranscribeAsync(samples, cancel);
                    attempts.Answered = true;
                    recognitionMs = ms;
                    used = SpeechListeners.Parakeet;
                    return text;
                },
                backup: async () => {
                    if (useParakeet) DisposeParakeet();
                    async Task<string> Listen(bool useBase)
                    {
                        used = useBase ? SpeechListeners.Base : SpeechListeners.Whisper;
                        attempts.Started = true;
                        var engine = await EnsureWhisperAsync(useBase, cancel);
                        var (text, ms) = await RecognizeWhisperAsync(engine, samples, language, prompt, cancel);
                        attempts.Answered = true;
                        recognitionMs = ms;
                        return text;
                    }
                    try {
                        if (choice == SpeechListeners.Base) return await Listen(true);
                        try { return await Listen(false); }
                        catch (Exception e) when (startBase != null && !cancel.IsCancellationRequested) {
                            fellBack = true;
                            fallbackReason = e.GetType().Name;
                            string answer = await Listen(true);
                            if (ActiveId == SpeechListeners.Whisper) ActiveId = SpeechListeners.Base;
                            return answer;
                        }
                    } finally {
                        if (useParakeet) DisposeWhisper();
                    }
                },
                fallback: reason => {
                    fellBack = true;
                    fallbackReason = reason;
                    log?.Append($"speech fallback: selected={selected} used=whisper reason={reason}");
                },
                cancel: cancel);

            rawText = ListenerNotes.Filter(rawText, preferences);
            string processed;
            try { processed = await PostProcessAsync(rawText, preferences, used == SpeechListeners.Parakeet, cancel); }
            catch (Exception) when (replay && !cancel.IsCancellationRequested) {
                cleanupFailed = true;
                processed = rawText;
            }
            log?.Append(string.Create(CultureInfo.InvariantCulture,
                $"speech done: selected={selected} used={used} fallback={(fellBack ? 1 : 0)} samples={samples.Length} recognitionMs={recognitionMs:F1} totalMs={watch.Elapsed.TotalMilliseconds:F1}"));

            return new DictationResult(processed, selected, used, fellBack, fallbackReason, recognitionMs);
        } finally {
            gate.Release();
        }
    }

    // A retry has its own worker and gate. Cancelling it kills that worker without
    // serializing the next microphone take behind a slow teardown.
    internal async Task<(string Text, bool CleanupFailed)> RetryAsync(float[] samples, Preferences prefs, CancellationToken cancel)
    {
        using var worker = new LinuxSpeechManager(startParakeet, startWhisper, architecture, startBase: startBase);
        var attempts = new FinalAttempts();
        worker.VerificationFailed += pack => VerificationFailed?.Invoke(pack);
        var pieces = worker.BeginPieces(prefs, cancel, attempts);
        if (pieces != null) {
            var pcm = new short[FinishedPiecePlanner.Rate];
            for (int start = 0; start < samples.Length; start += pcm.Length) {
                int count = Math.Min(samples.Length - start, pcm.Length);
                for (int i = 0; i < count; i++)
                    pcm[i] = (short)Math.Clamp(Math.Round(samples[start + i] * 32768), short.MinValue, short.MaxValue);
                await pieces.FeedAsync(pcm.AsMemory(0, count), cancel);
            }
        }
        var reply = await worker.FinishAsync(samples, prefs, cancel, pieces, attempts, replay: true);
        return (reply.Text, worker.cleanupFailed);
    }

    // Use the shared Whisper pause planner only for boundaries. Send original, unrounded
    // samples once, in order. Drain as we go so a long recording cannot fill its ready queue.
    async Task<(string Text, double RecognitionMs)> RecognizeWhisperAsync(
        IWhisperEngine engine, float[] samples, string language, string prompt, CancellationToken cancel)
    {
        if (samples.Length <= LiveWorkerProtocol.MaximumSamples)
            return await engine.TranscribeSamplesAsync(samples, language, prompt, cancel);

        var planner = new FinishedPiecePlanner();
        var block = new short[FinishedPiecePlanner.Block];
        var words = new List<string>();
        double elapsed = 0;
        int sent = 0, emptyPieces = 0;
        long emptySamples = 0;
        async Task Send(int end)
        {
            cancel.ThrowIfCancellationRequested();
            var (text, ms) = await engine.TranscribeSamplesAsync(samples[sent..end], language, prompt, cancel);
            elapsed += ms;
            if (!string.IsNullOrWhiteSpace(text)) words.Add(text.Trim());
            else if (LiveAudioGate.HasSpeech(samples.AsSpan(sent, end - sent))) {
                emptyPieces++;
                emptySamples += end - sent;
            }
            sent = end;
        }
        for (int i = 0; i < samples.Length; i += block.Length) {
            cancel.ThrowIfCancellationRequested();
            int count = Math.Min(block.Length, samples.Length - i);
            for (int j = 0; j < count; j++)
                block[j] = (short)Math.Round(Math.Clamp(samples[i + j], -1f, 1f) * short.MaxValue);
            planner.Append(block.AsSpan(0, count));
            while (planner.Next() is { } piece) await Send(checked((int)piece.End));
        }
        if (sent < samples.Length) await Send(samples.Length);
        if (emptyPieces > 0)
            log?.Append($"whisper empty voiced pieces={emptyPieces} totalMs={emptySamples * 1000 / FinishedPiecePlanner.Rate}");
        return (string.Join(" ", words), elapsed);
    }

    async Task<string> PostProcessAsync(string rawText, Preferences preferences, bool usedParakeet, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return "";
        string language = string.IsNullOrWhiteSpace(preferences.Language) ? "en" : preferences.Language;
        string text = TextProcessing.JoinRecognitionLines(rawText.Trim());
        if (Insertion.LinuxReports.Requested(text, preferences)) return text;
        text = UsEnglishNormalizer.Normalize(text, language, preferences.RecognitionTerms);
        if (preferences.Cleanup) {
            text = TextProcessing.RemoveFillers(text, preferences.RecognitionTerms, language);
        }
        if (preferences.DictionaryReplacements.Count > 0) {
            text = await DictionarySpelling.Resolve(
                text,
                preferences.DictionaryReplacements,
                judge: null,
                cancel: cancel,
                parakeet: usedParakeet,
                log: line => log?.Append(line));
        }
        if (preferences.Paragraphs) {
            text = TextProcessing.Paragraphs(text);
        }
        return text;
    }

    async Task<IParakeetEngine> EnsureParakeetAsync(CancellationToken cancel)
    {
        if (parakeet != null && !parakeet.Exited) return parakeet;
        DisposeParakeet();
        try { parakeet = await startParakeet(cancel); }
        catch (InvalidDataException) {
            VerificationFailed?.Invoke(ListenerPack.Parakeet);
            throw;
        }
        log?.Append(string.Create(CultureInfo.InvariantCulture, $"parakeet ready: loadMs={parakeet.LoadMs:F1}"));
        return parakeet;
    }

    async Task<IWhisperEngine> EnsureWhisperAsync(bool useBase, CancellationToken cancel)
    {
        if (whisper != null && !whisper.Exited && useBase == whisperBase) return whisper;
        DisposeWhisper();
        try { whisper = useBase && startBase != null ? await startBase(cancel) : await startWhisper(false, cancel); }
        catch (InvalidDataException) {
            VerificationFailed?.Invoke(useBase ? ListenerPack.Base : ListenerPack.Small);
            throw;
        }
        whisperBase = useBase;
        log?.Append(string.Create(CultureInfo.InvariantCulture, $"whisper ready: loadMs={whisper.LoadMs:F1} live={(whisper.LiveModelLoaded ? 1 : 0)}"));
        return whisper;
    }

    void DisposeParakeet() { parakeet?.Dispose(); parakeet = null; }
    void DisposeWhisper() { whisper?.Dispose(); whisper = null; }

    public void Dispose()
    {
        DisposeParakeet();
        DisposeWhisper();
        gate.Dispose();
    }
}
