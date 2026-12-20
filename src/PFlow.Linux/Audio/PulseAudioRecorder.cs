using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PFlow.Linux.Audio;

public sealed record AudioSourceInfo(string Name, string Description, bool IsMonitor);

internal interface IPulseReader : IDisposable
{
    int Read(float[] buffer, out int error);
}

internal interface ICancellablePulseReader : IPulseReader
{
    bool Gap => false;
    int ReadChunk(float[] buffer, out int samplesRead, out int error, CancellationToken cancel);
}

/// Captures mono 16 kHz float32 PCM into memory via libpulse (PipeWire-pulse) with pw-record fallback.
public sealed class PulseAudioRecorder
{
    public const int SampleRate = 16000;
    public const int Channels = 1;
    public const int MaxSamples = SampleRate * 7200; // Matches PFlow.Parakeet two-hour limit.
    const int ChunkSamples = 320; // 20 ms chunks for responsive live RMS.

    internal bool Complete { get; private set; }
    readonly Action<string>? log;
    readonly Func<string?, IPulseReader> openReader;

    public PulseAudioRecorder(Action<string>? log = null)
        : this(log, OpenLibPulseReader) { }

    internal PulseAudioRecorder(Action<string>? log, Func<string?, IPulseReader> openReader)
    {
        this.log = log;
        this.openReader = openReader;
    }

    public static IReadOnlyList<AudioSourceInfo> ListSources()
    {
        var results = new List<AudioSourceInfo>();
        try {
            var mainloop = LibPulse.pa_mainloop_new();
            if (mainloop == IntPtr.Zero) return results;
            try {
                var api = LibPulse.pa_mainloop_get_api(mainloop);
                var context = LibPulse.pa_context_new(api, "pFlow");
                if (context == IntPtr.Zero) return results;
                try {
                    if (LibPulse.pa_context_connect(context, null, 0, IntPtr.Zero) < 0) return results;
                    if (!WaitUntilReady(mainloop, context)) return results;

                    bool done = false;
                    LibPulse.SourceInfoCallback cb = (_, infoPtr, eol, _) => {
                        if (eol != 0 || infoPtr == IntPtr.Zero) { done = true; return; }
                        IntPtr namePtr = Marshal.ReadIntPtr(infoPtr, 0);
                        IntPtr descPtr = Marshal.ReadIntPtr(infoPtr, 16);
                        string name = Marshal.PtrToStringUTF8(namePtr) ?? "";
                        string desc = Marshal.PtrToStringUTF8(descPtr) ?? name;
                        if (!string.IsNullOrWhiteSpace(name)) {
                            results.Add(new AudioSourceInfo(name, desc, name.EndsWith(".monitor", StringComparison.Ordinal)));
                        }
                    };
                    var op = LibPulse.pa_context_get_source_info_list(context, cb, IntPtr.Zero);
                    if (op != IntPtr.Zero) {
                        var deadline = Stopwatch.StartNew();
                        while (!done && deadline.Elapsed < TimeSpan.FromSeconds(3)) {
                            if (LibPulse.pa_mainloop_iterate(mainloop, 0, out _) < 0) break;
                            Thread.Sleep(5);
                        }
                        LibPulse.pa_operation_unref(op);
                    }
                    GC.KeepAlive(cb);
                    LibPulse.pa_context_disconnect(context);
                } finally { LibPulse.pa_context_unref(context); }
            } finally { LibPulse.pa_mainloop_free(mainloop); }
        } catch (DllNotFoundException) {
        } catch (EntryPointNotFoundException) { }
        return results;
    }

    public static float ComputeRms(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return 0f;
        double sum = 0;
        for (int i = 0; i < samples.Length; i++) {
            double s = samples[i];
            if (double.IsFinite(s)) sum += s * s;
        }
        return (float)Math.Sqrt(sum / samples.Length);
    }

    public async Task<float[]> CaptureAsync(
        string? sourceDevice,
        Action<float>? onLevel,
        Action<float[]>? onChunk,
        CancellationToken cancel)
    {
        Complete = true;
        try {
            return await Task.Run(() => CaptureWithLibPulse(sourceDevice, onLevel, onChunk, cancel), CancellationToken.None);
        } catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException) {
            if (cancel.IsCancellationRequested) return [];
            return await CaptureWithPwRecordAsync(sourceDevice, onLevel, onChunk, cancel);
        }
    }

    float[] CaptureWithLibPulse(
        string? sourceDevice,
        Action<float>? onLevel,
        Action<float[]>? onChunk,
        CancellationToken cancel)
    {
        using var reader = openReader(sourceDevice);
        var recorded = new List<float>(SampleRate * 10);
        var chunk = new float[ChunkSamples];
        while (!cancel.IsCancellationRequested && recorded.Count < MaxSamples) {
            int count;
            int rc;
            int error;
            if (reader is ICancellablePulseReader cancellable) {
                rc = cancellable.ReadChunk(chunk, out count, out error, cancel);
                if (cancellable.Gap) Complete = false;
                if (rc == 0 && count == 0) continue;
            } else {
                rc = reader.Read(chunk, out error);
                count = chunk.Length;
            }
            if (rc < 0) {
                Complete = false;
                log?.Invoke($"audio capture stopped mid-take: pulse error={error}");
                break;
            }
            int take = Math.Min(count, MaxSamples - recorded.Count);
            if (take <= 0) continue;
            for (int i = 0; i < take; i++) recorded.Add(chunk[i]);
            onLevel?.Invoke(ComputeRms(chunk.AsSpan(0, take)));
            if (onChunk != null) {
                var copy = new float[take];
                Array.Copy(chunk, copy, take);
                onChunk(copy);
            }
        }
        if (recorded.Count == MaxSamples) Complete = false;
        return [.. recorded];
    }

    static IPulseReader OpenLibPulseReader(string? sourceDevice)
    {
        return LibPulseStreamReader.Open(sourceDevice);
    }

    /// Non-blocking libpulse pa_stream recorder so releasing the activation key stops capture
    /// immediately even if the PipeWire source suspends or pauses mid-take.
    sealed class LibPulseStreamReader : ICancellablePulseReader
    {
        readonly IntPtr mainloop;
        readonly IntPtr context;
        readonly IntPtr stream;
        readonly List<byte> pending = new(ChunkSamples * sizeof(float) * 2);
        bool disposed;

        LibPulseStreamReader(IntPtr mainloop, IntPtr context, IntPtr stream)
        {
            this.mainloop = mainloop;
            this.context = context;
            this.stream = stream;
        }

        public static LibPulseStreamReader Open(string? sourceDevice)
        {
            IntPtr ml = LibPulse.pa_mainloop_new();
            if (ml == IntPtr.Zero) throw new InvalidOperationException("Could not create PulseAudio mainloop.");
            IntPtr ctx = IntPtr.Zero;
            IntPtr st = IntPtr.Zero;
            try {
                IntPtr api = LibPulse.pa_mainloop_get_api(ml);
                ctx = LibPulse.pa_context_new(api, "pFlow");
                if (ctx == IntPtr.Zero || LibPulse.pa_context_connect(ctx, null, 0, IntPtr.Zero) < 0 || !WaitUntilReady(ml, ctx)) {
                    throw new InvalidOperationException("Could not connect to PulseAudio/PipeWire.");
                }

                var spec = new PaSampleSpec { Format = 5 /* PA_SAMPLE_FLOAT32LE */, Rate = SampleRate, Channels = Channels };
                st = LibPulse.pa_stream_new(ctx, "Dictation", ref spec, IntPtr.Zero);
                if (st == IntPtr.Zero) throw new InvalidOperationException("Could not create audio recording stream.");

                var attr = new PaBufferAttr {
                    MaxLength = uint.MaxValue,
                    TargetLength = uint.MaxValue,
                    PreBuf = uint.MaxValue,
                    MinReq = uint.MaxValue,
                    FragSize = ChunkSamples * sizeof(float),
                };
                string? dev = string.IsNullOrWhiteSpace(sourceDevice) ? null : sourceDevice;
                if (LibPulse.pa_stream_connect_record(st, dev, ref attr, 0x2000 /* PA_STREAM_ADJUST_LATENCY */) < 0) {
                    throw new InvalidOperationException("Could not connect audio recording stream.");
                }

                var deadline = Stopwatch.StartNew();
                while (deadline.Elapsed < TimeSpan.FromSeconds(3)) {
                    int state = LibPulse.pa_stream_get_state(st);
                    if (state == 2 /* PA_STREAM_READY */) return new LibPulseStreamReader(ml, ctx, st);
                    if (state is 3 or 4 /* FAILED / TERMINATED */) throw new InvalidOperationException("Audio recording stream failed to become ready.");
                    if (LibPulse.pa_mainloop_iterate(ml, 0, out _) < 0) break;
                    Thread.Sleep(5);
                }
                throw new InvalidOperationException("Audio recording stream timed out.");
            } catch {
                if (st != IntPtr.Zero) { LibPulse.pa_stream_disconnect(st); LibPulse.pa_stream_unref(st); }
                if (ctx != IntPtr.Zero) { LibPulse.pa_context_disconnect(ctx); LibPulse.pa_context_unref(ctx); }
                LibPulse.pa_mainloop_free(ml);
                throw;
            }
        }

        public int Read(float[] buffer, out int error) =>
            ReadChunk(buffer, out _, out error, CancellationToken.None);

        public bool Gap { get; private set; }

        public int ReadChunk(float[] buffer, out int samplesRead, out int error, CancellationToken cancel)
        {
            samplesRead = 0;
            error = 0;
            int needBytes = buffer.Length * sizeof(float);

            while (!cancel.IsCancellationRequested) {
                int ctxState = LibPulse.pa_context_get_state(context);
                int stState = LibPulse.pa_stream_get_state(stream);
                if (ctxState is 5 or 6 || stState is 3 or 4) {
                    error = LibPulse.pa_context_errno(context);
                    if (error == 0) error = 1;
                    return -1;
                }

                if (LibPulse.pa_mainloop_iterate(mainloop, 0, out _) < 0) {
                    error = LibPulse.pa_context_errno(context);
                    if (error == 0) error = 1;
                    return -1;
                }

                while (pending.Count < needBytes) {
                    if (LibPulse.pa_stream_peek(stream, out IntPtr dataPtr, out nuint nbytes) < 0) {
                        error = LibPulse.pa_context_errno(context);
                        if (error == 0) error = 1;
                        return -1;
                    }
                    if (nbytes == 0) break;

                    if (dataPtr == IntPtr.Zero || nbytes > 65536u) Gap = true;
                    int len = (int)Math.Min(nbytes, 65536u);
                    byte[] tmp = new byte[len];
                    if (dataPtr != IntPtr.Zero) {
                        Marshal.Copy(dataPtr, tmp, 0, len);
                    }
                    pending.AddRange(tmp);
                    LibPulse.pa_stream_drop(stream);
                }

                if (pending.Count >= sizeof(float)) {
                    int takeFloats = Math.Min(buffer.Length, pending.Count / sizeof(float));
                    int takeBytes = takeFloats * sizeof(float);
                    byte[] raw = new byte[takeBytes];
                    pending.CopyTo(0, raw, 0, takeBytes);
                    pending.RemoveRange(0, takeBytes);
                    Buffer.BlockCopy(raw, 0, buffer, 0, takeBytes);
                    samplesRead = takeFloats;
                    return 0;
                }

                Thread.Sleep(5);
            }

            return 0;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { LibPulse.pa_stream_disconnect(stream); } catch { }
            try { LibPulse.pa_stream_unref(stream); } catch { }
            try { LibPulse.pa_context_disconnect(context); } catch { }
            try { LibPulse.pa_context_unref(context); } catch { }
            try { LibPulse.pa_mainloop_free(mainloop); } catch { }
        }
    }

    async Task<float[]> CaptureWithPwRecordAsync(
        string? sourceDevice,
        Action<float>? onLevel,
        Action<float[]>? onChunk,
        CancellationToken cancel)
    {
        var info = new ProcessStartInfo("pw-record") {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("--format"); info.ArgumentList.Add("f32");
        info.ArgumentList.Add("--rate"); info.ArgumentList.Add("16000");
        info.ArgumentList.Add("--channels"); info.ArgumentList.Add("1");
        info.ArgumentList.Add("--raw");
        if (!string.IsNullOrWhiteSpace(sourceDevice)) {
            info.ArgumentList.Add("--target"); info.ArgumentList.Add(sourceDevice);
        }
        info.ArgumentList.Add("-");

        using var process = Process.Start(info) ?? throw new IOException("Could not start pw-record.");
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var recorded = new List<float>(SampleRate * 10);
        var bytes = new byte[ChunkSamples * sizeof(float)];
        var samples = new float[ChunkSamples];
        using var stop = cancel.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch { } });
        try {
            var stream = process.StandardOutput.BaseStream;
            while (!cancel.IsCancellationRequested && recorded.Count < MaxSamples) {
                int filled = 0;
                while (filled < bytes.Length) {
                    int n = await stream.ReadAsync(bytes.AsMemory(filled, bytes.Length - filled), cancel);
                    if (n == 0) { if (!cancel.IsCancellationRequested) Complete = false; break; }
                    filled += n;
                }
                int count = Math.Min(filled / sizeof(float), MaxSamples - recorded.Count);
                if (count == 0) break;
                Buffer.BlockCopy(bytes, 0, samples, 0, count * sizeof(float));
                for (int i = 0; i < count; i++) recorded.Add(samples[i]);
                onLevel?.Invoke(ComputeRms(samples.AsSpan(0, count)));
                if (onChunk != null) {
                    var copy = new float[count];
                    Array.Copy(samples, copy, count);
                    onChunk(copy);
                }
            }
        } catch (OperationCanceledException) {
        } catch (IOException error) {
            Complete = false;
            log?.Invoke($"audio capture stopped mid-take: pw-record error={error.GetType().Name}");
        } finally {
            try { if (!process.HasExited) process.Kill(true); } catch { }
        }
        if (recorded.Count == MaxSamples) Complete = false;
        return [.. recorded];
    }

    static bool WaitUntilReady(IntPtr mainloop, IntPtr context)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(3)) {
            int state = LibPulse.pa_context_get_state(context);
            if (state == 4) return true; // PA_CONTEXT_READY
            if (state is 5 or 6) return false; // FAILED / TERMINATED
            if (LibPulse.pa_mainloop_iterate(mainloop, 0, out _) < 0) return false;
            Thread.Sleep(5);
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PaSampleSpec { public int Format; public uint Rate; public byte Channels; }

    [StructLayout(LayoutKind.Sequential)]
    struct PaBufferAttr { public uint MaxLength, TargetLength, PreBuf, MinReq, FragSize; }

    static class LibPulse
    {
        const string Library = "libpulse.so.0";

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void SourceInfoCallback(IntPtr context, IntPtr info, int eol, IntPtr userdata);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr pa_mainloop_new();

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern void pa_mainloop_free(IntPtr m);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr pa_mainloop_get_api(IntPtr m);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_mainloop_iterate(IntPtr m, int block, out int retval);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr pa_context_new(IntPtr api, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern void pa_context_unref(IntPtr c);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_context_connect(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string? server, int flags, IntPtr api);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern void pa_context_disconnect(IntPtr c);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_context_get_state(IntPtr c);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_context_errno(IntPtr c);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr pa_context_get_source_info_list(IntPtr c, SourceInfoCallback cb, IntPtr userdata);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern void pa_operation_unref(IntPtr o);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr pa_stream_new(IntPtr c, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, ref PaSampleSpec ss, IntPtr map);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern void pa_stream_unref(IntPtr s);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_stream_connect_record(IntPtr s, [MarshalAs(UnmanagedType.LPUTF8Str)] string? dev, ref PaBufferAttr attr, int flags);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_stream_disconnect(IntPtr s);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_stream_get_state(IntPtr s);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_stream_peek(IntPtr s, out IntPtr data, out nuint nbytes);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        public static extern int pa_stream_drop(IntPtr s);
    }
}

public static class WaveAudio
{
    public static float[] Read16kMono(string path)
    {
        using var file = new BinaryReader(File.OpenRead(path));
        if (new string(file.ReadChars(4)) != "RIFF") throw new InvalidDataException("Invalid WAV header.");
        file.ReadUInt32();
        if (new string(file.ReadChars(4)) != "WAVE") throw new InvalidDataException("Invalid WAV format.");
        ushort audioFormat = 0, channels = 0, bits = 0;
        uint rate = 0;
        while (file.BaseStream.Position + 8 <= file.BaseStream.Length) {
            string kind = new(file.ReadChars(4));
            uint size = file.ReadUInt32();
            long next = file.BaseStream.Position + size + (size & 1);
            if (next > file.BaseStream.Length) throw new InvalidDataException("Incomplete WAV chunk.");
            if (kind == "fmt " && size >= 16) {
                audioFormat = file.ReadUInt16();
                channels = file.ReadUInt16();
                rate = file.ReadUInt32();
                file.ReadUInt32();
                file.ReadUInt16();
                bits = file.ReadUInt16();
            } else if (kind == "data") {
                if (channels != 1 || rate != 16000) throw new InvalidDataException("Expected 16 kHz mono WAV.");
                if (audioFormat == 1 && bits == 16 && size % 2 == 0) {
                    var samples = new float[size / 2];
                    for (int i = 0; i < samples.Length; i++) samples[i] = file.ReadInt16() / 32768f;
                    return samples;
                }
                if (audioFormat == 3 && bits == 32 && size % 4 == 0) {
                    var samples = new float[size / 4];
                    for (int i = 0; i < samples.Length; i++) samples[i] = file.ReadSingle();
                    return samples;
                }
                throw new InvalidDataException("Unsupported WAV sample format.");
            }
            file.BaseStream.Position = next;
        }
        throw new InvalidDataException("WAV file has no audio data.");
    }
}
