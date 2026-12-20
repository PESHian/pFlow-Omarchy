using PFlow.Core;

namespace PFlow.Linux.Speech;

/// Streams partial live words during a take using PFlow.Core.LiveSession and the lightweight
/// Whisper live model (ggml-base-q5_1.bin) while keeping Parakeet as the default final listener.
public sealed class LinuxLiveRecognizer : IDisposable
{
    readonly LiveSession session;
    readonly Func<LiveWindowRequest, string, TimeSpan, CancellationToken, Task<LiveWorkerProtocol.Response>> recognizeWindow;
    readonly string language;
    readonly Action<TranscriptUpdate> onUpdate;
    readonly TimeSpan tick;
    readonly TimeSpan windowLimit;
    readonly CancellationTokenSource stopping = new();
    Task? loop;
    bool disposed;

    public LiveSession Session => session;
    public string SessionName => session.Session.ToString();

    public LinuxLiveRecognizer(
        uint takeId,
        Func<LiveWindowRequest, string, TimeSpan, CancellationToken, Task<LiveWorkerProtocol.Response>> recognizeWindow,
        string language,
        Action<TranscriptUpdate> onUpdate,
        TimeSpan? tick = null,
        TimeSpan? windowLimit = null,
        Preferences? preferences = null)
    {
        session = new LiveSession(takeId, clock: () => Environment.TickCount64, preferences: preferences);
        this.recognizeWindow = recognizeWindow;
        this.language = string.IsNullOrWhiteSpace(language) ? "en" : language;
        this.onUpdate = onUpdate;
        this.tick = tick ?? TimeSpan.FromMilliseconds(LiveSession.CheckMs);
        this.windowLimit = windowLimit ?? TimeSpan.FromMilliseconds(LiveSession.WindowLimitMs);
    }

    public void AppendFloatSamples(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty || stopping.IsCancellationRequested) return;
        short[] pcm16 = new short[samples.Length];
        for (int i = 0; i < samples.Length; i++) {
            float clamped = Math.Clamp(samples[i], -1f, 1f);
            pcm16[i] = (short)Math.Round(clamped * short.MaxValue);
        }
        session.Append(pcm16);
    }

    public void Start() => loop = Task.Run(RunAsync);

    async Task RunAsync()
    {
        try {
            while (!stopping.IsCancellationRequested) {
                await Task.Delay(tick, stopping.Token);
                if (session.Next() is not { } request) continue;

                using var winCts = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                session.Begin(request);
                LiveWorkerProtocol.Response response;
                try {
                    response = await recognizeWindow(request, language, windowLimit, winCts.Token);
                } catch (OperationCanceledException) when (stopping.IsCancellationRequested) {
                    break;
                } catch {
                    session.Abandon(request);
                    continue;
                }

                TranscriptUpdate? update = response.Error == null && response.Segments != null
                    ? session.Complete(request, response.Segments)
                    : null;
                if (response.Error != null || response.Segments == null) {
                    session.Abandon(request);
                }
                if (update != null) {
                    onUpdate(update);
                }
            }
        } catch (OperationCanceledException) { }
    }

    public async Task<string> StopAsync(TimeSpan? timeout = null)
    {
        string finalLive = session.Close();
        try { stopping.Cancel(); } catch { }
        if (loop != null) {
            await Task.WhenAny(loop, Task.Delay(timeout ?? TimeSpan.FromSeconds(2)));
        }
        return finalLive;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { stopping.Cancel(); } catch { }
        stopping.Dispose();
    }
}
