using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;
using PFlow.Core;

namespace PFlow.Linux.Speech;

public interface IWhisperEngine : IDisposable
{
    bool Exited { get; }
    bool LiveModelLoaded { get; }
    double LoadMs { get; }
    Task<(string Text, double RecognitionMs)> TranscribeSamplesAsync(float[] samples, string language, string prompt, CancellationToken cancel);
    Task<LiveWorkerProtocol.Response> RecognizeLiveAsync(LiveWindowRequest request, string language, TimeSpan limit, CancellationToken cancel);
}

public sealed class LinuxWhisperWorker : IWhisperEngine
{
    readonly FileStream modelLease;
    readonly FileStream? liveModelLease;
    readonly Process process;
    readonly Stream input;
    readonly Stream output;
    readonly SemaphoreSlim writing = new(1);

    public bool Exited => process.HasExited;
    public bool LiveModelLoaded { get; private init; }
    public double LoadMs { get; private set; }
    public static TimeSpan StallLimit { get; set; } = TimeSpan.FromSeconds(60);

    LinuxWhisperWorker(FileStream modelLease, FileStream? liveModelLease, Process process)
    {
        this.modelLease = modelLease;
        this.liveModelLease = liveModelLease;
        this.process = process;
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        _ = Drain(process.StandardError.BaseStream);
    }

    static async Task Drain(Stream errors)
    {
        try { await errors.CopyToAsync(Stream.Null); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public static string ChooseExecutable(string enginesDirectory)
    {
        bool x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        bool avx2Ready = x64 && Avx2.IsSupported && Fma.IsSupported && Bmi2.IsSupported;
        string avx2 = Path.Combine(enginesDirectory, "pflow-whisper-avx2");
        if (avx2Ready && File.Exists(avx2)) return avx2;
        return Path.Combine(enginesDirectory, "pflow-whisper");
    }

    public static async Task<LinuxWhisperWorker> StartAsync(string enginesDirectory, string modelsDirectory, bool loadLiveModel, CancellationToken cancel, bool baseOnly = false)
    {
        var model = baseOnly ? ListenerPack.Base.Files[0] : SpeechModels.Small;
        string modelPath = Path.Combine(modelsDirectory, model.FileName);
        // worker.cpp uses the main context for live requests when there is no second model.
        string? livePath = loadLiveModel && !baseOnly ? Path.Combine(modelsDirectory, LiveSpeechModel.FileName) : null;
        if (livePath != null && !File.Exists(livePath)) livePath = null;

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(StallLimit);
        var token = stall.Token;

        FileStream? modelLease = null;
        FileStream? liveLease = null;
        LinuxWhisperWorker? worker = null;
        try {
            modelLease = await LinuxParakeetRuntime.VerifyAndLeaseAsync(
                modelPath, model.Bytes, model.Sha, model.Title,
                token, () => stall.CancelAfter(StallLimit));

            if (livePath != null) {
                try {
                    liveLease = await LinuxParakeetRuntime.VerifyAndLeaseAsync(
                        livePath, LiveSpeechModel.Bytes, LiveSpeechModel.Sha, "Whisper live model",
                        token, () => stall.CancelAfter(StallLimit));
                } catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) {
                    liveLease?.Dispose();
                    liveLease = null;
                    livePath = null;
                }
            }

            string executable = ChooseExecutable(enginesDirectory);
            var info = new ProcessStartInfo(executable) {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.Environment["LD_PRELOAD"] = DumpGuard.Library;
            var proc = Process.Start(info) ?? throw new IOException("The Whisper speech engine could not start.");
            worker = new LinuxWhisperWorker(modelLease, liveLease, proc) { LiveModelLoaded = liveLease != null || (baseOnly && loadLiveModel) };
            using var kill = token.Register(worker.Abort);

            int finalThreads = SpeechThreads.Final(Environment.ProcessorCount);
            int liveThreads = SpeechThreads.Live(Environment.ProcessorCount);
            await worker.WriteAsync(LiveWorkerProtocol.EncodeHello(finalThreads, liveThreads, modelPath, livePath), token);

            uint kind;
            while ((kind = await worker.ReadUInt32Async(token)) == LiveWorkerProtocol.Progress) {
                stall.CancelAfter(StallLimit);
            }
            if (kind == 3) throw new IOException(await worker.ReadTextAsync(token));
            if (kind != 1) throw new IOException("The Whisper speech engine sent an invalid response.");
            worker.LoadMs = await worker.ReadDoubleAsync(token);
            if (await worker.ReadUInt32Async(token) != LiveWorkerProtocol.Version)
                throw new IOException("The Whisper speech engine protocol version does not match.");
            token.ThrowIfCancellationRequested();
            return worker;
        } catch {
            if (worker != null) worker.Dispose();
            else { modelLease?.Dispose(); liveLease?.Dispose(); }
            throw;
        }
    }

    public async Task<(string Text, double RecognitionMs)> TranscribeSamplesAsync(float[] samples, string language, string prompt, CancellationToken cancel)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(StallLimit);
        var token = stall.Token;
        using var kill = token.Register(Abort);

        await WriteAsync(LiveWorkerProtocol.EncodePiece(language, prompt, samples), token);
        uint kind;
        while ((kind = await ReadUInt32Async(token)) == LiveWorkerProtocol.Progress) {
            stall.CancelAfter(StallLimit);
        }
        if (kind == 3) throw new IOException(await ReadTextAsync(token));
        if (kind != 2) throw new IOException("The Whisper speech engine sent an invalid response.");
        string text = await ReadTextAsync(token);
        double recognitionMs = await ReadDoubleAsync(token);
        _ = await ReadDoubleAsync(token); // encodeMs
        _ = await ReadDoubleAsync(token); // decodeMs
        _ = await ReadUInt32Async(token); // audioContext
        token.ThrowIfCancellationRequested();
        return (TextProcessing.JoinRecognitionLines(text.Trim()), recognitionMs);
    }

    public async Task<LiveWorkerProtocol.Response> RecognizeLiveAsync(LiveWindowRequest request, string language, TimeSpan limit, CancellationToken cancel)
    {
        byte[] frame = LiveWorkerProtocol.EncodeRequest(request.Session, request.Sequence, language, request.Samples);
        using var deadline = new CancellationTokenSource(limit);
        using var kill = deadline.Token.Register(Abort);
        await WriteAsync(frame, deadline.Token);
        byte[] stop = LiveWorkerProtocol.EncodeCancel(request.Session, request.Sequence);
        int cancelSent = 0;
        using var reg = cancel.Register(() => {
            if (Interlocked.Exchange(ref cancelSent, 1) == 0) {
                _ = Task.Run(async () => {
                    try { await WriteAsync(stop, CancellationToken.None); }
                    catch (Exception e) when (e is IOException or ObjectDisposedException) { }
                });
            }
        });
        var (response, _) = await LiveWorkerProtocol.ReadReply(output, request.Session, request.Sequence, deadline.Token);
        return response;
    }

    async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancel)
    {
        await writing.WaitAsync(cancel);
        try {
            await input.WriteAsync(data, cancel);
            await input.FlushAsync(cancel);
        } finally {
            writing.Release();
        }
    }

    async Task<byte[]> ReadExactAsync(int size, CancellationToken cancel)
    {
        var bytes = new byte[size];
        await output.ReadExactlyAsync(bytes, cancel);
        return bytes;
    }

    async Task<uint> ReadUInt32Async(CancellationToken cancel) => BitConverter.ToUInt32(await ReadExactAsync(4, cancel));
    async Task<double> ReadDoubleAsync(CancellationToken cancel) => BitConverter.ToDouble(await ReadExactAsync(8, cancel));

    async Task<string> ReadTextAsync(CancellationToken cancel)
    {
        uint size = await ReadUInt32Async(cancel);
        if (size > 2 * 1024 * 1024) throw new IOException("The Whisper speech engine sent an invalid result.");
        return new UTF8Encoding(false, true).GetString(await ReadExactAsync((int)size, cancel));
    }

    public void Abort()
    {
        try { if (!process.HasExited) process.Kill(true); }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        Abort();
        input.Dispose();
        output.Dispose();
        process.Dispose();
        modelLease.Dispose();
        liveModelLease?.Dispose();
    }
}
