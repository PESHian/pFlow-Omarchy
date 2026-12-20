using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using PFlow.Core;

namespace PFlow.Linux.Speech;

public interface IParakeetEngine : IDisposable
{
    bool Exited { get; }
    double LoadMs { get; }
    Task<(string Text, double RecognitionMs)> TranscribeAsync(float[] samples, CancellationToken cancel);
}

public sealed class LinuxParakeetWorker : IParakeetEngine
{
    readonly Process process;
    readonly List<FileStream> leases;
    readonly Stream input;
    readonly StreamReader output;
    public double LoadMs { get; private set; }
    public bool Exited => process.HasExited;

    LinuxParakeetWorker(Process process, List<FileStream> leases)
    {
        this.process = process;
        this.leases = leases;
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput;
        _ = Drain(process.StandardError.BaseStream);
    }

    static async Task Drain(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public static async Task<LinuxParakeetWorker> StartAsync(string enginesDirectory, string modelsDirectory, CancellationToken cancel)
    {
        var leases = new List<FileStream>();
        LinuxParakeetWorker? worker = null;
        try {
            string modelDir = Path.Combine(modelsDirectory, ParakeetModel.Folder);
            foreach (var file in ParakeetModel.Files) {
                leases.Add(await LinuxParakeetRuntime.VerifyAndLeaseAsync(
                    Path.Combine(modelDir, file.FileName), file.Bytes, file.Sha, file.Title, cancel));
            }
            string engineDir = Path.Combine(enginesDirectory, "parakeet-engine");
            foreach (var file in LinuxParakeetRuntime.Files(RuntimeInformation.ProcessArchitecture.ToString())) {
                leases.Add(await LinuxParakeetRuntime.VerifyAndLeaseAsync(
                    Path.Combine(engineDir, file.FileName), file.Bytes, file.Sha, file.Title, cancel));
            }

            string executable = Path.Combine(engineDir, "pflow-parakeet");
            var info = new ProcessStartInfo(executable) {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.Environment["LD_PRELOAD"] = DumpGuard.Library;
            info.ArgumentList.Add(modelDir);
            info.ArgumentList.Add(SpeechThreads.Final(Environment.ProcessorCount).ToString(CultureInfo.InvariantCulture));

            var proc = Process.Start(info) ?? throw new IOException("The faster speech engine could not start.");
            // The live Whisper worker keeps normal scheduling priority.
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (System.ComponentModel.Win32Exception) { }
            worker = new LinuxParakeetWorker(proc, leases);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            using var kill = timeout.Token.Register(worker.Abort);

            var response = await worker.ReadResponseAsync(timeout.Token);
            if (response.GetProperty("status").GetString() != "ready")
                throw new IOException("The faster speech engine could not load.");
            worker.LoadMs = response.GetProperty("loadMs").GetDouble();
            return worker;
        } catch {
            if (worker != null) worker.Dispose();
            else foreach (var lease in leases) lease.Dispose();
            throw;
        }
    }

    async Task<JsonElement> ReadResponseAsync(CancellationToken cancel)
    {
        while (true) {
            string? line = await output.ReadLineAsync(cancel);
            if (line == null) throw new IOException("The faster speech engine stopped.");
            using var json = JsonDocument.Parse(line);
            if (json.RootElement.GetProperty("status").GetString() == "progress") continue;
            return json.RootElement.Clone();
        }
    }

    public async Task<(string Text, double RecognitionMs)> TranscribeAsync(float[] samples, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var kill = timeout.Token.Register(Abort);

        byte[] bytes = new byte[checked(4 + samples.Length * 4)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, samples.Length);
        Buffer.BlockCopy(samples, 0, bytes, 4, bytes.Length - 4);

        await input.WriteAsync(bytes, timeout.Token);
        await input.FlushAsync(timeout.Token);

        var response = await ReadResponseAsync(timeout.Token);
        if (response.GetProperty("status").GetString() != "result")
            throw new IOException("The faster speech engine could not finish.");
        string text = response.GetProperty("text").GetString()?.Trim() ?? "";
        return (TextProcessing.JoinRecognitionLines(text), response.GetProperty("recognitionMs").GetDouble());
    }

    public void Abort()
    {
        try { if (!process.HasExited) process.Kill(true); }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        Abort();
        process.Dispose();
        foreach (var lease in leases) lease.Dispose();
    }
}
