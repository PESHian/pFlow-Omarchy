using System.Diagnostics;
using System.Globalization;
using PFlow.Core;

namespace PFlow.Linux.UI;

/// Drives the native raw-Xlib + Cairo pflow-capsule-x11 helper process on X11 sessions
/// so the 70x22 pill floats bottom-center with override_redirect and never steals focus.
public sealed class X11CapsuleClient : IDisposable
{
    readonly Process process;
    readonly StreamWriter stdin;
    readonly object sync = new();
    readonly CancellationTokenSource stop = new();
    bool disposed;

    public bool HasExited => process.HasExited;
    public event Action<int, int>? Moved;

    X11CapsuleClient(Process process)
    {
        this.process = process;
        stdin = process.StandardInput;
    }

    public static async Task<X11CapsuleClient?> StartAsync(string helperPath, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(helperPath) || !File.Exists(helperPath)) return null;
        var info = new ProcessStartInfo(helperPath) {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.Environment.Remove("LD_PRELOAD");
        var proc = Process.Start(info);
        if (proc == null) return null;

        var client = new X11CapsuleClient(proc);
        using var readyTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        readyTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        string? line = await proc.StandardOutput.ReadLineAsync(readyTimeout.Token);
        if (line != "READY") {
            client.Dispose();
            return null;
        }
        _ = client.ReadLoopAsync();
        return client;
    }

    public void Move(int x, int y) => Send($"MOVE {x} {y}");
    public void Hide() => Send("HIDE");

    public void SetPhase(Phase phase)
    {
        string state = phase switch {
            Phase.Recording or Phase.Continuous => "recording",
            _ => "idle",
        };
        Send($"STATE {state}");
        if (state == "idle") Hide();
    }

    public void SetStyle(string waveform) =>
        Send(string.Equals(waveform, "lines", StringComparison.OrdinalIgnoreCase) ? "STYLE lines" : "STYLE wave");

    public void SetPalette(IReadOnlyList<RgbColor> stops)
    {
        if (stops.Count == 0) return;
        Send("PALETTE " + string.Join(' ', stops.Select(s => s.Hex)));
    }

    public void PushLevel(double level) =>
        Send(string.Create(CultureInfo.InvariantCulture, $"LEVEL {Math.Clamp(level, 0, 1):F3}"));

    void Send(string line)
    {
        lock (sync) {
            if (disposed || process.HasExited) return;
            try {
                stdin.WriteLine(line);
                stdin.Flush();
            } catch { }
        }
    }

    async Task ReadLoopAsync()
    {
        try {
            while (!stop.IsCancellationRequested) {
                string? line = await process.StandardOutput.ReadLineAsync(stop.Token);
                if (line == null) break;
                if (line.Split(' ') is ["MOVED", var x, var y] && int.TryParse(x, out int px) && int.TryParse(y, out int py))
                    Moved?.Invoke(px, py);
            }
        } catch { }
    }

    public void Dispose()
    {
        lock (sync) {
            if (disposed) return;
            disposed = true;
        }
        try { stdin.WriteLine("QUIT"); stdin.Flush(); } catch { }
        try { stop.Cancel(); } catch { }
        try { if (!process.WaitForExit(400)) process.Kill(true); } catch { }
        try { process.Dispose(); } catch { }
        stop.Dispose();
    }
}
