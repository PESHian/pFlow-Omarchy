using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PFlow.Linux.Insertion;

/// Drives the native pflow-wl-helper (zwlr_data_control_manager_v1 + zwp_virtual_keyboard_v1) on Hyprland/wlroots.
public sealed class WaylandClipboardBackend : IClipboardPasteBackend
{
    readonly string helperPath;
    Process? process;
    Stream? stdin;
    Stream? stdout;
    readonly SemaphoreSlim gate = new(1);
    uint cachedSeq = 1;
    bool disposed;

    WaylandClipboardBackend(string helperPath)
    {
        this.helperPath = helperPath;
    }

    public static async Task<WaylandClipboardBackend> StartAsync(string helperPath, CancellationToken cancel)
    {
        var backend = new WaylandClipboardBackend(helperPath);
        try {
            await backend.StartProcessLockedAsync(cancel);
            return backend;
        } catch {
            backend.Dispose();
            throw;
        }
    }

    async Task StartProcessLockedAsync(CancellationToken cancel)
    {
        var startInfo = new ProcessStartInfo(helperPath) {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.Environment.Remove("LD_PRELOAD");
        var proc = new Process { StartInfo = startInfo };
        if (!proc.Start()) throw new IOException("Failed to start pflow-wl-helper.");

        _ = DrainStderrAsync(proc);
        try {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            string? ready = await ReadLineAsync(proc.StandardOutput.BaseStream, timeoutCts.Token);
            if (ready != "READY") {
                throw new IOException($"pflow-wl-helper did not become ready (got '{ready ?? "eof"}').");
            }
            process = proc;
            stdin = proc.StandardInput.BaseStream;
            stdout = proc.StandardOutput.BaseStream;
        } catch {
            KillAndDispose(proc);
            throw;
        }
    }

    async Task EnsureProcessLockedAsync(CancellationToken cancel)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (process != null && !process.HasExited) return;
        KillProcessLocked();
        await StartProcessLockedAsync(cancel);
    }

    void KillProcessLocked()
    {
        var p = process;
        process = null;
        stdin = null;
        stdout = null;
        if (p != null) KillAndDispose(p);
    }

    static void KillAndDispose(Process proc)
    {
        try {
            if (!proc.HasExited) proc.Kill();
        } catch { }
        try { proc.Dispose(); } catch { }
    }

    public uint CurrentSequence()
    {
        try {
            return QuerySequenceAsync(CancellationToken.None).GetAwaiter().GetResult();
        } catch {
            return cachedSeq;
        }
    }

    async Task<uint> QuerySequenceAsync(CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        bool startedIo = false;
        bool completed = false;
        try {
            await EnsureProcessLockedAsync(cancel);
            startedIo = true;
            await WriteAsciiAsync("SEQ\n", cancel);
            string? line = await ReadLineAsync(stdout!, cancel);
            if (line != null && line.StartsWith("SEQ ", StringComparison.Ordinal) &&
                uint.TryParse(line[4..], CultureInfo.InvariantCulture, out uint seq)) {
                cachedSeq = seq;
                completed = true;
            }
            return cachedSeq;
        } finally {
            if (startedIo && !completed) KillProcessLocked();
            gate.Release();
        }
    }

    public async Task<(ClipboardSnapshot Snapshot, uint Sequence)?> SnapshotAsync(CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        bool startedIo = false;
        bool completed = false;
        try {
            await EnsureProcessLockedAsync(cancel);
            startedIo = true;
            await WriteAsciiAsync("SNAPSHOT\n", cancel);
            string? header = await ReadLineAsync(stdout!, cancel);
            if (header == null || !header.StartsWith("SNAP ", StringComparison.Ordinal)) return null;

            string[] parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 ||
                !uint.TryParse(parts[1], CultureInfo.InvariantCulture, out uint seq) ||
                !int.TryParse(parts[2], CultureInfo.InvariantCulture, out int count) ||
                count < 0 || count > 64) {
                return null;
            }

            var items = new List<ClipboardMimeItem>(count);
            for (int i = 0; i < count; i++) {
                string? ehdr = await ReadLineAsync(stdout!, cancel);
                if (ehdr == null) return null;
                string[] ep = ehdr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (ep.Length != 2 ||
                    !int.TryParse(ep[0], CultureInfo.InvariantCulture, out int mlen) ||
                    !int.TryParse(ep[1], CultureInfo.InvariantCulture, out int dlen) ||
                    mlen <= 0 || mlen > 512 || dlen < 0 || dlen > 16 * 1024 * 1024) {
                    return null;
                }
                byte[] mimeBytes = new byte[mlen];
                byte[] dataBytes = new byte[dlen];
                if (!await ReadExactAsync(stdout!, mimeBytes, cancel)) return null;
                if (dlen > 0 && !await ReadExactAsync(stdout!, dataBytes, cancel)) return null;
                items.Add(new ClipboardMimeItem(Encoding.UTF8.GetString(mimeBytes), dataBytes));
            }
            cachedSeq = seq;
            completed = true;
            return (new ClipboardSnapshot(items), seq);
        } finally {
            if (startedIo && !completed) KillProcessLocked();
            gate.Release();
        }
    }

    public async Task<uint?> SetSecretTextAsync(string text, uint expectedSequence, CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        bool startedIo = false;
        bool completed = false;
        try {
            await EnsureProcessLockedAsync(cancel);
            startedIo = true;
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            await WriteAsciiAsync(string.Create(CultureInfo.InvariantCulture, $"SET_SECRET {expectedSequence} {utf8.Length}\n"), cancel);
            if (utf8.Length > 0) {
                await stdin!.WriteAsync(utf8, cancel);
                await stdin.FlushAsync(cancel);
            }
            string? reply = await ReadLineAsync(stdout!, cancel);
            if (reply != null && reply.StartsWith("OK ", StringComparison.Ordinal) &&
                uint.TryParse(reply[3..], CultureInfo.InvariantCulture, out uint newSeq)) {
                cachedSeq = newSeq;
                completed = true;
                return newSeq;
            }
            if (reply != null && reply.StartsWith("MOOT ", StringComparison.Ordinal) &&
                uint.TryParse(reply[5..], CultureInfo.InvariantCulture, out uint curSeq)) {
                cachedSeq = curSeq;
                completed = true;
            }
            return null;
        } finally {
            if (startedIo && !completed) KillProcessLocked();
            gate.Release();
        }
    }

    public async Task<(bool? Restored, uint CurrentSequence)> RestoreAsync(ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken cancel)
    {
        if (disposed) return (false, cachedSeq);
        await gate.WaitAsync(cancel);
        bool startedIo = false;
        bool completed = false;
        try {
            await EnsureProcessLockedAsync(cancel);
            startedIo = true;
            await WriteAsciiAsync(string.Create(CultureInfo.InvariantCulture, $"RESTORE {expectedSequence} {snapshot.Items.Count}\n"), cancel);
            foreach (var item in snapshot.Items) {
                byte[] mimeBytes = Encoding.UTF8.GetBytes(item.MimeType);
                await WriteAsciiAsync(string.Create(CultureInfo.InvariantCulture, $"{mimeBytes.Length} {item.Data.Length}\n"), cancel);
                await stdin!.WriteAsync(mimeBytes, cancel);
                if (item.Data.Length > 0) await stdin.WriteAsync(item.Data, cancel);
            }
            await stdin!.FlushAsync(cancel);

            string? reply = await ReadLineAsync(stdout!, cancel);
            if (reply != null && reply.StartsWith("OK ", StringComparison.Ordinal) &&
                uint.TryParse(reply[3..], CultureInfo.InvariantCulture, out uint newSeq)) {
                cachedSeq = newSeq;
                completed = true;
                return (true, newSeq);
            }
            if (reply != null && reply.StartsWith("MOOT ", StringComparison.Ordinal) &&
                uint.TryParse(reply[5..], CultureInfo.InvariantCulture, out uint curSeq)) {
                cachedSeq = curSeq;
                completed = true;
                return (null, curSeq);
            }
            return (false, cachedSeq);
        } catch (IOException) {
            return (false, cachedSeq);
        } finally {
            if (startedIo && !completed) KillProcessLocked();
            gate.Release();
        }
    }

    public async Task<PasteDispatch> SendPasteAsync(CancellationToken cancel, bool terminal = false)
    {
        await gate.WaitAsync(cancel);
        bool startedIo = false;
        bool completed = false;
        try {
            await EnsureProcessLockedAsync(cancel);
            startedIo = true;
            await WriteAsciiAsync(terminal ? "PASTE_TERMINAL\n" : "PASTE\n", cancel);
            string? reply = await ReadLineAsync(stdout!, cancel);
            if (reply != null) {
                completed = true;
                return reply switch {
                    "OK" => PasteDispatch.Sent,
                    "NO_KEYBOARD" => PasteDispatch.NoKeyboard,
                    "KEYBOARD_LOST" => PasteDispatch.KeyboardLost,
                    _ => PasteDispatch.Failed
                };
            }
            return PasteDispatch.Failed;
        } finally {
            if (startedIo && !completed) KillProcessLocked();
            gate.Release();
        }
    }

    async Task WriteAsciiAsync(string text, CancellationToken cancel)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        await stdin!.WriteAsync(bytes, cancel);
        await stdin.FlushAsync(cancel);
    }

    static async Task<string?> ReadLineAsync(Stream stream, CancellationToken cancel)
    {
        var sb = new StringBuilder(64);
        byte[] one = new byte[1];
        while (true) {
            int r = await stream.ReadAsync(one, cancel).AsTask().WaitAsync(cancel);
            if (r <= 0) return sb.Length > 0 ? sb.ToString() : null;
            if (one[0] == (byte)'\r') continue;
            if (one[0] == (byte)'\n') return sb.ToString();
            if (sb.Length < 4096) sb.Append((char)one[0]);
        }
    }

    static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancel)
    {
        int off = 0;
        while (off < buffer.Length) {
            int r = await stream.ReadAsync(buffer.AsMemory(off, buffer.Length - off), cancel).AsTask().WaitAsync(cancel);
            if (r <= 0) return false;
            off += r;
        }
        return true;
    }

    static async Task DrainStderrAsync(Process proc)
    {
        try {
            while (await proc.StandardError.ReadLineAsync() != null) { }
        } catch { }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        var p = process;
        var s = stdin;
        process = null;
        stdin = null;
        stdout = null;
        if (p != null) {
            try {
                if (!p.HasExited && s != null) {
                    byte[] quit = Encoding.ASCII.GetBytes("QUIT\n");
                    s.Write(quit, 0, quit.Length);
                    s.Flush();
                    if (!p.WaitForExit(500)) p.Kill();
                }
            } catch {
                try { p.Kill(); } catch { }
            }
            try { p.Dispose(); } catch { }
        }
        gate.Dispose();
    }
}
