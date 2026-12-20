using System.Diagnostics;
using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Insertion;

public enum GnomeSwitchOutcome { AlreadyActive, Switched, ForeignComposing, Unavailable }

public interface IGnomeInputSourceSwitcher : IDisposable
{
    void RecoverIfNeeded();
    GnomeSwitchOutcome SwitchInForTake(out uint ownerToken);
    void RestoreIfSwitched(uint ownerToken);
}

/// Switches GNOME input source to pFlow Dictation for a take, persists exact state (0600),
/// and delegates every restore path to the single pflow-gnome-restore rule.
public sealed class GnomeInputSourceSwitcher : IGnomeInputSourceSwitcher
{
    const string Schema = "org.gnome.desktop.input-sources";
    const string IBusEngineId = GnomeInputSourceMonitor.IBusEngineName;

    readonly string restoreFilePath;
    readonly Func<string, string?> readGSetting;
    readonly Func<string, string, bool> writePair;
    bool ownJournal;
    readonly Func<string, bool, bool> runRestore;
    readonly TroubleshootingLog? log;
    readonly object sync = new();
    uint activeOwnerToken, nextOwnerToken;
    bool disposed;

    public GnomeInputSourceSwitcher(string? restoreFilePath = null, TroubleshootingLog? log = null, string? restoreHelperPath = null)
        : this(restoreFilePath ?? Path.Combine(new LinuxPaths().ConfigDirectory, "gnome-input-restore.json"),
               k => Run("gsettings", ["get", Schema, k], out string o) ? o : null,
               (s, m) => RunHelper(restoreHelperPath, ["--switch", s, m]),
               (p, chk) => RunHelper(restoreHelperPath, chk ? ["--restore", p, "--check-pid"] : ["--restore", p]), log) { }

    internal GnomeInputSourceSwitcher(
        string restoreFilePath, Func<string, string?> readGSetting, Func<string, string, bool> writePair,
        Func<string, bool, bool> runRestore, TroubleshootingLog? log = null)
    {
        this.restoreFilePath = restoreFilePath;
        this.readGSetting = readGSetting;
        this.writePair = writePair;
        this.runRestore = runRestore;
        this.log = log;
    }

    public void RecoverIfNeeded()
    {
        if (File.Exists(restoreFilePath) && runRestore(restoreFilePath, true))
            log?.Append("gnome input source recovered from previous session");
    }

    public GnomeSwitchOutcome SwitchInForTake(out uint ownerToken)
    {
        ownerToken = 0;
        lock (sync) {
            if (disposed) return GnomeSwitchOutcome.Unavailable;
            if (activeOwnerToken != 0) {
                ownerToken = activeOwnerToken = ++nextOwnerToken;
                return GnomeSwitchOutcome.Switched;
            }
            // Never replace the only copy of the original layout after a failed restore.
            if (File.Exists(restoreFilePath) &&
                (!runRestore(restoreFilePath, !ownJournal) || File.Exists(restoreFilePath)))
                return GnomeSwitchOutcome.Unavailable;
            ownJournal = false;
            string? srcRaw = readGSetting("sources"), mruRaw = readGSetting("mru-sources");
            if (srcRaw == null || mruRaw == null) return GnomeSwitchOutcome.Unavailable;
            var sources = GnomeInputSourceMonitor.ParseTupleList(srcRaw);
            var mru = GnomeInputSourceMonitor.ParseTupleList(mruRaw);
            var active = mru.Count > 0 ? mru[0] : (sources.Count > 0 ? sources[0] : ((string, string)?)null);

            if (active != null && IsPFlow(active.Value)) return GnomeSwitchOutcome.AlreadyActive;
            if (active != null && string.Equals(active.Value.Item1, "ibus", StringComparison.Ordinal)) {
                log?.Append("gnome switch skipped: foreign input method active");
                return GnomeSwitchOutcome.ForeignComposing;
            }

            bool added = !sources.Any(IsPFlow);
            var nextS = new List<(string, string)> { ("ibus", IBusEngineId) };
            nextS.AddRange(sources.Where(x => !IsPFlow(x)));
            var nextM = new List<(string, string)> { ("ibus", IBusEngineId) };
            nextM.AddRange((mru.Count > 0 ? mru : sources).Where(x => !IsPFlow(x)));

            if (!WriteRestoreFile(string.IsNullOrWhiteSpace(srcRaw) ? "@a(ss) []" : srcRaw.Trim(),
                                  string.IsNullOrWhiteSpace(mruRaw) ? "@a(ss) []" : mruRaw.Trim(),
                                  active?.Item1 ?? "", active?.Item2 ?? "", added))
                return GnomeSwitchOutcome.Unavailable;

            ownJournal = true;
            if (!writePair(FormatTupleList(nextS), FormatTupleList(nextM))) {
                runRestore(restoreFilePath, false);
                return GnomeSwitchOutcome.Unavailable;
            }
            ownerToken = activeOwnerToken = ++nextOwnerToken;
            log?.Append("gnome input source switched in for take");
            return GnomeSwitchOutcome.Switched;
        }
    }

    public void RestoreIfSwitched(uint ownerToken)
    {
        lock (sync) {
            if (activeOwnerToken == 0 || (ownerToken != 0 && activeOwnerToken != ownerToken)) return;
            activeOwnerToken = 0;
            if (runRestore(restoreFilePath, false)) { ownJournal = false; log?.Append("gnome input source restored"); }
        }
    }

    public void Dispose() { lock (sync) { if (disposed) return; disposed = true; } RestoreIfSwitched(0); }

    bool WriteRestoreFile(string sources, string mruSources, string activeType, string activeId, bool addedToSources)
    {
        try {
            string? dir = Path.GetDirectoryName(restoreFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            ulong startTime = 0;
            string comm = "";
            try {
                comm = File.ReadAllText("/proc/self/comm").Trim();
                string st = File.ReadAllText("/proc/self/stat");
                int rp = st.LastIndexOf(')');
                var f = rp > 0 ? st[(rp + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
                if (f.Length >= 20) ulong.TryParse(f[19], out startTime);
            } catch { }
            string tmp = restoreFilePath + ".new";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new {
                pid = Environment.ProcessId, startTime, comm, sources, mruSources,
                savedActiveType = activeType, savedActiveId = activeId, addedToSources
            }));
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, restoreFilePath);
            return true;
        } catch { return false; }
    }

    static bool IsPFlow((string Type, string Id) x) => x.Type == "ibus" && x.Id == IBusEngineId;

    internal static string FormatTupleList(IReadOnlyList<(string Type, string Id)> items) =>
        items.Count == 0 ? "@a(ss) []" : "[" + string.Join(", ", items.Select(i =>
            $"('{i.Type.Replace("\\", "\\\\").Replace("'", "\\'")}', '{i.Id.Replace("\\", "\\\\").Replace("'", "\\'")}')")) + "]";

    static bool RunHelper(string? explicitPath, string[] args)
    {
        string? h = !string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath) ? explicitPath
            : File.Exists(Path.Combine(AppContext.BaseDirectory, "pflow-gnome-restore")) ? Path.Combine(AppContext.BaseDirectory, "pflow-gnome-restore")
            : File.Exists("/usr/lib/pflow/pflow-gnome-restore") ? "/usr/lib/pflow/pflow-gnome-restore" : null;
        return h != null && Run(h, args, out _);
    }

    static bool Run(string file, string[] args, out string output)
    {
        output = "";
        try {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            if (p == null) return false;
            var rd = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(15000)) { try { p.Kill(); p.WaitForExit(); } catch { } return false; }
            output = rd.Wait(200) ? rd.Result.Trim() : "";
            return p.ExitCode == 0;
        } catch { return false; }
    }
}
