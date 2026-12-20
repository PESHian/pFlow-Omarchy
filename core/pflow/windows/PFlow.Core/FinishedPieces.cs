namespace PFlow.Core;

public sealed record FinishedPiece(long Start, float[] Samples)
{
    public long End => Start + Samples.Length;
}

/// Main-model work cut on sample boundaries. Pieces and the tail partition the recording;
/// there is no overlap to deduplicate. Measure 10 ms frames for short pauses, 100 ms for the original Whisper planner.
public sealed class FinishedPiecePlanner(bool parakeet = false)
{
    public const int Rate = 16000, Block = Rate / 10, Minimum = 8 * Rate, Maximum = 25 * Rate;
    readonly List<float> audio = [];
    readonly Queue<FinishedPiece> ready = new();
    long start;
    int analyzed, quiet;
    public long Total { get; private set; }
    public int Cuts { get; private set; }
    public bool Failed { get; private set; }
    public void Append(ReadOnlySpan<short> samples)
    {
        if (Failed) return;
        foreach (short sample in samples) { audio.Add(sample / 32768f); Total++; }
        int frame = parakeet ? Rate / 100 : Block;
        while (analyzed + frame <= audio.Count) {
            double energy = Energy(analyzed, frame); analyzed += frame;
            int pause = quiet;
            quiet = energy < 0.000004 ? quiet + frame : 0;
            int cut;
            if (parakeet) {
                // Split inside a 300 ms pause. Leave a little quiet on both sides.
                cut = analyzed >= 30 * Rate + 15 * frame && quiet >= 30 * frame ? analyzed - 15 * frame : 0;
            } else {
                cut = quiet == 0 && analyzed - Block >= Minimum && pause >= 3 * Rate / 2 ? analyzed - Block : 0;
            }
            if (analyzed >= (parakeet ? 60 * Rate : Maximum) && cut == 0) {
                double lowest = double.MaxValue;
                for (int at = analyzed - (parakeet ? 10 : 5) * Rate; at + Block <= analyzed; at += Block) {
                    double candidate = Energy(at);
                    if (candidate < lowest) { lowest = candidate; cut = at + (parakeet ? Block / 2 : Block); }
                }
            }
            if (cut == 0) continue;
            if (ready.Count >= 4) { Failed = true; ready.Clear(); audio.Clear(); return; }
            ready.Enqueue(new(start, audio.GetRange(0, cut).ToArray())); Cuts++;
            audio.RemoveRange(0, cut); start += cut; analyzed = quiet = 0;
        }
    }
    double Energy(int at, int length = Block)
    {
        double sum = 0; for (int i = at; i < at + length; i++) sum += audio[i] * audio[i]; return sum / length;
    }
    public FinishedPiece? Next() => ready.TryDequeue(out var piece) ? piece : null;
    public FinishedPiece? Tail(long keptSamples)
    {
        if (Failed || keptSamples < start || keptSamples > Total) return null;
        return new(start, audio.Take(checked((int)(keptSamples - start))).ToArray());
    }
}

/// Append runs on the single recorder writer. Finish runs only after that writer has stopped.
/// Each request waits for its predecessor, independently of the live display worker.
public sealed class ParakeetPieces(Func<float[], bool, CancellationToken, Task<string?>> recognize, CancellationToken take)
{
    readonly FinishedPiecePlanner planner = new(parakeet: true);
    readonly List<string> parts = [];
    Task pending = Task.CompletedTask;
    volatile bool failed;
    int waiting;
    public int Cuts => planner.Cuts;
    internal IReadOnlyList<string> Parts { get; private set; } = [];

    public void Append(ReadOnlySpan<short> samples)
    {
        if (failed || take.IsCancellationRequested) return;
        planner.Append(samples);
        while (planner.Next() is { } piece) {
            if (Interlocked.Increment(ref waiting) > 4) { failed = true; return; }
            var previous = pending;
            pending = Task.Run(async () => {
                try {
                    await previous;
                    await Recognize(piece, take);
                } finally { Interlocked.Decrement(ref waiting); }
            });
        }
    }

    Task FeedBlock(ReadOnlySpan<short> samples)
    {
        Append(samples);
        return pending;
    }

    /// Serial replay accepts headerless PCM16 in the same one-second blocks as a recording.
    public async Task FeedAsync(ReadOnlyMemory<short> samples, CancellationToken cancel)
    {
        while (!samples.IsEmpty && !failed) {
            cancel.ThrowIfCancellationRequested();
            int count = Math.Min(samples.Length, FinishedPiecePlanner.Rate);
            await FeedBlock(samples.Span[..count]);
            samples = samples[count..];
        }
    }

    // Feed the same planner from the existing PCM16 WAV. Unlike the microphone, a file can wait
    // for each queued piece so replay never outruns the worker or buffers the entire recording.
    public async Task ReadRecording(string path, CancellationToken cancel)
    {
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        await ReadRecording(input, cancel);
    }

    internal async Task ReadRecording(Stream input, CancellationToken cancel)
    {
        input.Position = 44;
        var block = new byte[FinishedPiecePlanner.Rate * 2];
        while (!failed && input.Position < input.Length) {
            int size = (int)Math.Min(block.Length, input.Length - input.Position);
            await input.ReadExactlyAsync(block.AsMemory(0, size), cancel);
            await FeedBlock(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(block.AsSpan(0, size)));
        }
    }

    async Task Recognize(FinishedPiece piece, CancellationToken cancel)
    {
        if (failed || cancel.IsCancellationRequested || piece.Samples.Length == 0) return;
        for (int attempt = 0; attempt < 2; attempt++) {
            if (cancel.IsCancellationRequested) return;
            try {
                string? text = await recognize(piece.Samples, attempt == 1, cancel);
                if (!string.IsNullOrWhiteSpace(text)) { parts.Add(text.Trim()); return; }
                if (text != null && !LiveAudioGate.HasSpeech(piece.Samples)) return;
            } catch (Exception) { /* Treat a lost request like a missing reply. */ }
        }
        failed = true;
    }

    // A null result goes directly to full-recording Whisper via SpeechListeners.Finish.
    public static async Task<string?> FinishRecording(ParakeetPieces? job, long keptSamples,
        Func<Task<string?>> whole, Action<string> log, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (job is { Cuts: > 0 }) {
            var joined = await job.Finish(keptSamples, cancel);
            log(joined == null ? "Parakeet: pieces failed, using Whisper" : "Parakeet: joined pieces");
            return joined;
        }
        if (keptSamples > 5 * 60 * FinishedPiecePlanner.Rate) {
            log("Parakeet: whole recording over five minutes, using Whisper");
            return null;
        }
        log("Parakeet: whole recording");
        return await whole();
    }

    /// Null asks the caller to use the original full recording. Never return a partial transcript.
    internal async Task<string?> Finish(long keptSamples, CancellationToken cancel)
    {
        await pending;
        take.ThrowIfCancellationRequested();
        cancel.ThrowIfCancellationRequested();
        if (Cuts == 0 || failed || planner.Tail(keptSamples) is not { } tail) return null;
        await Recognize(tail, cancel);
        take.ThrowIfCancellationRequested();
        cancel.ThrowIfCancellationRequested();
        if (failed) return null; // Empty is a completed answer. Only null means the pieces failed.
        Parts = parts;
        return string.Join(" ", parts);
    }
}
