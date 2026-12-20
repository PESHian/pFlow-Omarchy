using System.Diagnostics;
using PFlow.Core;

namespace PFlow.Linux.Insertion;

public sealed record GnomeInputSourceStatus(
    bool IsAdded,
    bool IsActive,
    string? ActiveSourceId,
    bool Available)
{
    public static readonly GnomeInputSourceStatus Unavailable = new(false, false, null, false);
    public bool NeedsSetupBanner => !Available || !IsAdded || !IsActive;
}

/// Small interface for the Setup banner and insertion guard to read GNOME input-source state.
public interface IGnomeInputSourceMonitor : IDisposable
{
    GnomeInputSourceStatus Current { get; }
    event Action<GnomeInputSourceStatus>? StatusChanged;
    void Start();
    GnomeInputSourceStatus Refresh();
}

/// Watches GNOME org.gnome.desktop.input-sources (sources + mru-sources) and IBus global engine
/// to report whether pFlow Dictation is added and currently active.
public sealed class GnomeInputSourceMonitor : IGnomeInputSourceMonitor
{
    public const string IBusEngineName = "pflow";
    const string Schema = "org.gnome.desktop.input-sources";

    readonly Func<GnomeInputSourceStatus> queryStatus;
    readonly bool watchGSettings;
    readonly TroubleshootingLog? log;
    readonly object sync = new();

    GnomeInputSourceStatus current = GnomeInputSourceStatus.Unavailable;
    CancellationTokenSource? cts;
    Process? monitorProc;
    Task? watchTask;
    bool started;
    bool disposed;

    public GnomeInputSourceStatus Current { get { lock (sync) return current; } }
    public event Action<GnomeInputSourceStatus>? StatusChanged;

    public GnomeInputSourceMonitor(TroubleshootingLog? log = null)
        : this(QueryLiveStatus, watchGSettings: true, log) { }

    internal GnomeInputSourceMonitor(
        Func<GnomeInputSourceStatus> queryStatus,
        bool watchGSettings = false,
        TroubleshootingLog? log = null)
    {
        this.queryStatus = queryStatus;
        this.watchGSettings = watchGSettings;
        this.log = log;
    }

    public void Start()
    {
        lock (sync) {
            if (started || disposed) return;
            started = true;
        }

        Refresh();

        if (watchGSettings && OperatingSystem.IsLinux()) {
            cts = new CancellationTokenSource();
            watchTask = Task.Run(() => WatchGSettingsLoopAsync(cts.Token));
        }
    }

    public GnomeInputSourceStatus Refresh()
    {
        GnomeInputSourceStatus next;
        try {
            next = queryStatus();
        } catch {
            next = GnomeInputSourceStatus.Unavailable;
        }

        bool changed;
        lock (sync) {
            changed = next != current;
            current = next;
        }
        if (changed) {
            log?.Append($"gnome input source changed: added={(next.IsAdded ? 1 : 0)} active={(next.IsActive ? 1 : 0)}");
            StatusChanged?.Invoke(next);
        }
        return next;
    }

    async Task WatchGSettingsLoopAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested && !disposed) {
            Process? proc = null;
            try {
                proc = Process.Start(new ProcessStartInfo("gsettings", $"monitor {Schema}") {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                });
                if (proc == null) return;
                lock (sync) {
                    if (disposed) {
                        try { proc.Kill(); } catch { }
                        proc.Dispose();
                        return;
                    }
                    monitorProc = proc;
                }

                while (!cancel.IsCancellationRequested) {
                    string? line = await proc.StandardOutput.ReadLineAsync(cancel);
                    if (line == null) break;
                    if (line.StartsWith("sources:", StringComparison.Ordinal) ||
                        line.StartsWith("mru-sources:", StringComparison.Ordinal)) {
                        Refresh();
                    }
                }
            } catch (OperationCanceledException) {
                break;
            } catch {
                try { await Task.Delay(1000, cancel); } catch { break; }
            } finally {
                lock (sync) {
                    if (ReferenceEquals(monitorProc, proc)) monitorProc = null;
                }
                if (proc != null) {
                    try { if (!proc.HasExited) proc.Kill(); } catch { }
                    proc.Dispose();
                }
            }
        }
    }

    static GnomeInputSourceStatus QueryLiveStatus()
    {
        string? sources = RunCommand("gsettings", $"get {Schema} sources");
        string? mru = RunCommand("gsettings", $"get {Schema} mru-sources");
        string? ibusEngine = RunCommand("ibus", "engine");
        if (sources == null && mru == null && ibusEngine == null) {
            return GnomeInputSourceStatus.Unavailable;
        }
        return Parse(sources, mru, ibusEngine);
    }

    public static GnomeInputSourceStatus Parse(string? sourcesRaw, string? mruSourcesRaw, string? ibusEngineRaw = null)
    {
        if (sourcesRaw == null && mruSourcesRaw == null && string.IsNullOrWhiteSpace(ibusEngineRaw)) {
            return GnomeInputSourceStatus.Unavailable;
        }

        var sources = ParseTupleList(sourcesRaw);
        var mru = ParseTupleList(mruSourcesRaw);
        string? ibusEngine = string.IsNullOrWhiteSpace(ibusEngineRaw) ? null : ibusEngineRaw.Trim();

        bool isAdded = sources.Any(IsPFlowTuple);
        (string Type, string Id)? activeTuple = mru.Count > 0
            ? mru[0]
            : (sources.Count > 0 ? sources[0] : null);

        bool gsettingsActive = activeTuple != null && IsPFlowTuple(activeTuple.Value);
        bool isActive;
        string? activeId;

        if (mru.Count > 0) {
            // GNOME Shell updates mru-sources[0] on real input-source switches, while temporarily
            // swapping the IBus engine to xkb:us::eng inside password fields without changing mru-sources.
            isActive = isAdded && gsettingsActive;
            activeId = $"{activeTuple!.Value.Type}:{activeTuple.Value.Id}";
        } else if (ibusEngine != null) {
            bool ibusIsPFlow = string.Equals(ibusEngine, IBusEngineName, StringComparison.Ordinal);
            isActive = ibusIsPFlow && (isAdded || sources.Count == 0);
            activeId = isActive
                ? $"ibus:{IBusEngineName}"
                : (activeTuple != null ? $"{activeTuple.Value.Type}:{activeTuple.Value.Id}" : ibusEngine);
        } else {
            isActive = isAdded && gsettingsActive;
            activeId = activeTuple != null ? $"{activeTuple.Value.Type}:{activeTuple.Value.Id}" : null;
        }

        return new GnomeInputSourceStatus(isAdded, isActive, activeId, Available: true);
    }

    static bool IsPFlowTuple((string Type, string Id) item) =>
        string.Equals(item.Type, "ibus", StringComparison.Ordinal) &&
        string.Equals(item.Id, IBusEngineName, StringComparison.Ordinal);

    internal static List<(string Type, string Id)> ParseTupleList(string? raw)
    {
        var result = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        int i = 0;
        while (i < raw.Length) {
            int open = raw.IndexOf('(', i);
            if (open < 0) break;
            int close = raw.IndexOf(')', open + 1);
            if (close < 0) break;

            int q1 = raw.IndexOf('\'', open + 1);
            if (q1 < 0 || q1 >= close) { i = close + 1; continue; }
            int q2 = raw.IndexOf('\'', q1 + 1);
            if (q2 < 0 || q2 >= close) { i = close + 1; continue; }

            int q3 = raw.IndexOf('\'', q2 + 1);
            if (q3 < 0 || q3 >= close) { i = close + 1; continue; }
            int q4 = raw.IndexOf('\'', q3 + 1);
            if (q4 < 0 || q4 >= close) { i = close + 1; continue; }

            string type = raw.Substring(q1 + 1, q2 - q1 - 1);
            string id = raw.Substring(q3 + 1, q4 - q3 - 1);
            result.Add((type, id));
            i = close + 1;
        }
        return result;
    }

    static string? RunCommand(string fileName, string arguments)
    {
        try {
            using var proc = Process.Start(new ProcessStartInfo(fileName, arguments) {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (proc == null) return null;
            string output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(500)) {
                try { proc.Kill(); } catch { }
                return null;
            }
            return proc.ExitCode == 0 ? output.Trim() : null;
        } catch {
            return null;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { cts?.Cancel(); } catch { }
        lock (sync) {
            try { if (monitorProc != null && !monitorProc.HasExited) monitorProc.Kill(); } catch { }
        }
        try { watchTask?.Wait(TimeSpan.FromMilliseconds(300)); } catch { }
        cts?.Dispose();
    }
}
