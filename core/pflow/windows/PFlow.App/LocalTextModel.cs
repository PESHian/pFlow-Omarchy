using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using PFlow.Core;

namespace PFlow.Windows;

/// One pinned model file: where it comes from and how it is checked.
internal sealed record TextModelFile(string Label, string FileName, string Url, string Sha, long Size);

internal sealed class LocalTextModel
{
    /// Pinned Qwen3-4B Q4_K_M model (fixed revision and SHA-256) for local report writing.
    public static readonly TextModelFile Current = new("Qwen3-4B", "Qwen3-4B-Q4_K_M.gguf", "https://huggingface.co/Qwen/Qwen3-4B-GGUF/resolve/bc640142c66e1fdd12af0bd68f40445458f3869b/Qwen3-4B-Q4_K_M.gguf", "7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5", 2497280256);
    public static string Url => Current.Url;
    public static long Size => Current.Size;
    readonly string root;
    readonly string assets;
    readonly SemaphoreSlim gate = new(1);
    readonly object stampSync = new();
    /// A file this process already hashed or rejected; the model is verified again only when it changes.
    readonly TextModelFileState fileState = new();
    string? loadedDamagedPath;
    /// Raised when the model transitions to damaged or finishes downloading.
    public event Action? AvailabilityChanged;
    /// Where the download comes from; the native checks point it at a local server.
    internal string Source { get; init; } = Current.Url;
    /// The file this instance runs and verifies: the pinned one; the native checks use a small fictional one.
    internal TextModelFile Model { get; init; } = Current;
    /// 64-bit only; the native checks build Settings for the 32-bit case with this off.
    public bool Supported { get; init; } = IsSupported;
    /// How many times this process hashed a model file (the checks prove it is once, never inside a take).
    internal int Hashes { get; private set; }
    string PathFor(TextModelFile file) => Path.Combine(root, file.FileName);
    string ShippedPathFor(TextModelFile file) => Path.Combine(assets, "models", file.FileName);
    string DamagedStampPath => Path.Combine(root, Model.FileName + ".damaged");
    static ModelFileStamp? StampOf(string path)
    {
        try {
            var info = new FileInfo(path);
            return info.Exists ? new(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks) : null;
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }
    void LoadDamagedStampLocked()
    {
        string path = DamagedStampPath;
        if (loadedDamagedPath == path) return;
        loadedDamagedPath = path;
        try {
            var info = new FileInfo(path);
            if (info.Exists && info.LinkTarget == null && TextModelFileState.Parse(File.ReadAllText(path)) is { } stamp)
                fileState.MarkDamaged(stamp);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    void SaveDamagedStampLocked(ModelFileStamp stamp)
    {
        string temp = Path.Combine(root, $".{Model.FileName}.damaged.{Guid.NewGuid():N}.tmp");
        try {
            Directory.CreateDirectory(root);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
                writer.Write(TextModelFileState.Serialize(stamp));
            File.Move(temp, DamagedStampPath, overwrite: true);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
        } finally {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
    void DeleteDamagedStampLocked()
    {
        try {
            string path = DamagedStampPath;
            if (File.Exists(path)) File.Delete(path);
        } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    bool IsDamagedStamp(ModelFileStamp stamp)
    {
        lock (stampSync) {
            LoadDamagedStampLocked();
            if (fileState.IsDamaged(stamp)) return true;
            if (fileState.HasDamaged) {
                fileState.ClearDamaged();
                DeleteDamagedStampLocked();
            }
            return false;
        }
    }
    bool RecordDamaged(ModelFileStamp stamp)
    {
        lock (stampSync) {
            loadedDamagedPath = DamagedStampPath;
            bool changed = fileState.MarkDamaged(stamp);
            SaveDamagedStampLocked(stamp);
            return changed;
        }
    }
    public bool Damaged => StampOf(ModelPath) is { } stamp && IsDamagedStamp(stamp);
    bool HasUsableModelFile => StampOf(ModelPath) is { } stamp && !IsDamagedStamp(stamp);
    /// The model runs from the download when there is one, else from the package's models folder.
    public TextModelFile? InUse => HasUsableModelFile ? Model : null;
    public bool CurrentInstalled => InUse == Model;
    public string ModelPath => File.Exists(PathFor(Model)) ? PathFor(Model) : ShippedPathFor(Model);
    /// The Settings line when the model is missing or damaged, shared across platforms.
    public string UnavailableStatus => TemplateAvailability.ModelStatusReason(Damaged);
    /// The Settings line that says which model is in use.
#if !LINUX && !CORE_TESTS
    public string Status => InUse == Model ? $"Text model in use: {Model.Label} ({FileSize.Describe(Model.Size)}). Processing stays on this PC."
        : UnavailableStatus;
#endif
    string Executable => Path.Combine(assets, "text-engine", OperatingSystem.IsLinux() ? "llama-completion" : "llama-completion.exe");
    public static bool IsSupported => Environment.Is64BitProcess;
#if LINUX || CORE_TESTS
    internal static int Threads { get; } = Math.Clamp(Environment.ProcessorCount, 2, 8);
#else
    /// Text-engine thread count from Native.EngineThreads (2-8, preferring performance cores
    /// on hybrid PCs, adding slower cores only until four).
    internal static int Threads { get; } = Native.EngineThreads(Native.CoreClasses());
#endif
    public const string UnsupportedReason = TemplateAvailability.MissingModelReason;
    public bool FilesPresent => Supported && HasUsableModelFile && File.Exists(Executable);
    public TextModelAvailability Availability(Preferences preferences) => new(Supported, FilesPresent, preferences.UseLocalAI);
    /// Transcript text goes into the prompt as a user turn; a spoken or dictionary "<|im_end|>"
    /// or "<think>" must stay text, never end the turn or open a thinking block.
    internal static string Sanitize(string text) => Regex.Replace(text.Replace("<|", "< |"), @"<(/?think)>", "< $1>", RegexOptions.IgnoreCase);
    public LocalTextModel(string root, string? assetsRoot = null) { this.root = root; assets = assetsRoot ?? AppContext.BaseDirectory; }
    async Task Verify(string path, TextModelFile file, CancellationToken cancel, bool markOnFailure = false, Action? onDamaged = null)
    {
        var info = new FileInfo(path);
        var stamp = new ModelFileStamp(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
        if (info.Length != file.Size) {
            if (markOnFailure && RecordDamaged(stamp)) onDamaged?.Invoke();
            throw new InvalidDataException("The text model has the wrong size. Dictation is still available.");
        }
        if (fileState.IsVerified(stamp)) return;
        Hashes++;
        await using var stream = File.OpenRead(path); var sha = await SHA256.HashDataAsync(stream, cancel);
        if (!Convert.ToHexString(sha).Equals(file.Sha, StringComparison.OrdinalIgnoreCase)) {
            if (markOnFailure && RecordDamaged(stamp)) onDamaged?.Invoke();
            throw new InvalidDataException("The text model checksum did not match. Dictation is still available.");
        }
        lock (stampSync) {
            fileState.MarkVerified(stamp);
            if (markOnFailure) {
                loadedDamagedPath = DamagedStampPath;
                DeleteDamagedStampLocked();
            }
        }
    }
    /// Hashes the model once, at app start, so no take pays for it. A take that starts during
    /// the hash waits for it (the gate), which is the one case the cut-off still includes it.
    public async Task Prewarm()
    {
        if (!FilesPresent) return;
        bool availabilityChanged = false;
        await gate.WaitAsync();
        try { await Verify(ModelPath, Model, CancellationToken.None, markOnFailure: true, () => availabilityChanged = true); }
        finally { gate.Release(); if (availabilityChanged) AvailabilityChanged?.Invoke(); }
    }
    /// Removes partial downloads of this model left in pFlow's folder by an earlier run.
    public int SweepPartials() => PartialDownloads.Sweep(root, Model.FileName);
    public async Task Download(IProgress<double> progress, CancellationToken cancel)
    {
        if (!Supported) throw new NotSupportedException(UnsupportedReason);
        bool installed = false;
        await gate.WaitAsync(cancel); string target = PathFor(Model), temp = PartialDownloads.TempPath(root, Model.FileName);
        try {
            using var client = new HttpClient { Timeout = TimeSpan.FromHours(2) };
            using var response = await client.GetAsync(Source, HttpCompletionOption.ResponseHeadersRead, cancel); response.EnsureSuccessStatusCode();
            await using (var source = await response.Content.ReadAsStreamAsync(cancel))
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                var bytes = new byte[1024 * 1024]; long total = 0; int count;
                while ((count = await source.ReadAsync(bytes, cancel)) > 0) {
                    total += count; if (total > Model.Size) throw new InvalidDataException("The text model download is larger than expected.");
                    await file.WriteAsync(bytes.AsMemory(0, count), cancel); progress.Report((double)total / Model.Size);
                }
            }
            // The moved file is the bytes just hashed: remember it as verified so the next take does not hash it again.
            await Verify(temp, Model, cancel); File.Move(temp, target, true); var moved = new FileInfo(target);
            lock (stampSync) {
                fileState.MarkVerified(new(moved.FullName, moved.Length, moved.LastWriteTimeUtc.Ticks));
                loadedDamagedPath = DamagedStampPath;
                DeleteDamagedStampLocked();
            }
            installed = true;
        } finally { if (File.Exists(temp)) File.Delete(temp); gate.Release(); if (installed) AvailabilityChanged?.Invoke(); }
    }
    async Task<JsonDocument> Generate(string system, string input, object schema, string directory, CancellationToken cancel)
    {
        if (!Supported) throw new NotSupportedException(UnsupportedReason);
        bool availabilityChanged = false;
        await gate.WaitAsync(cancel);
        string prefix = Path.Combine(directory, "text-" + Guid.NewGuid());
        try {
            await Verify(ModelPath, Model, cancel, markOnFailure: true, () => availabilityChanged = true);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel); timeout.CancelAfter(TimeSpan.FromMinutes(3));
            string prompt = "<|im_start|>system\n" + system + "<|im_end|>\n<|im_start|>user\n" + Sanitize(input) + "\n/no_think<|im_end|>\n<|im_start|>assistant\n<think>\n\n</think>\n\n";
            await File.WriteAllTextAsync(prefix + ".prompt", prompt, timeout.Token);
            await File.WriteAllTextAsync(prefix + ".schema", JsonSerializer.Serialize(schema), timeout.Token);
            var info = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(Executable)! };
            EngineEnvironment.Offline(info.Environment);
            foreach (var arg in new[] { "--offline", "-m", ModelPath, "-f", prefix + ".prompt", "-jf", prefix + ".schema", "-c", "8192", "-n", "2048", "-t", Threads.ToString(), "-ngl", "0", "--temp", "0", "--seed", "1", "-no-cnv", "--no-display-prompt", "--simple-io", "--log-verbosity", "0", "--reasoning-budget", "0" }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new IOException("The local text engine could not start.");
            using var kill = timeout.Token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } });
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token); var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            await process.WaitForExitAsync(timeout.Token); string result = await output; await errors; cancel.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || result.Length > 128000) throw new IOException($"The local text engine could not finish (exit {process.ExitCode}). Your dictation was kept.");
            int begin = result.IndexOf('{'), end = result.LastIndexOf('}');
            if (begin < 0 || end < begin) throw new InvalidDataException("The local text model did not return usable text.");
            return JsonDocument.Parse(result[begin..(end + 1)]);
        } finally {
            foreach (var suffix in new[] { ".prompt", ".schema" }) if (File.Exists(prefix + suffix)) File.Delete(prefix + suffix);
            gate.Release();
            if (availabilityChanged) AvailabilityChanged?.Invoke();
        }
    }
#if !LINUX && !CORE_TESTS
    public Task<IReadOnlyDictionary<int, string>> DictionaryChoices(string source, IReadOnlyList<DictionarySpelling.Candidate> candidates,
        string directory, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        // Cleanup is rule-based; no already-loaded text worker exists to borrow.
        // A cold 2.5 GB CPU load cannot meet the one-second meaning-check limit.
        Diagnostics.Recorder.Event("dictionary.fallback", new DiagField("reason", "no warm text worker"));
        return Task.FromResult<IReadOnlyDictionary<int, string>>(new Dictionary<int, string>());
    }
#endif
    public async Task<(string Text, string? Rtf)?> Report(string source, DictationTemplate template, string directory,
        CancellationToken cancel, IEnumerable<string>? dictionary = null, Action<string>? log = null)
    {
        template.EnsurePrompt();
        string input = ReportPrompt.Input(source, template);
        if (!template.IsValid || !ReportPrompt.Fits(input)) {
            log?.Invoke("report refused: input");
            return null;
        }
        try {
            using var result = await Generate(ReportPrompt.System, input, ReportPrompt.Schema, directory, cancel);
            var root = result.RootElement;
            if (root.EnumerateObject().Count() != 1 || !root.TryGetProperty("report", out var field) || field.ValueKind != JsonValueKind.String) {
                log?.Invoke("report refused: response");
                return null;
            }
            string? text = ReportPrompt.Accept(source, template, field.GetString()!, dictionary ?? [], log ?? (_ => { }));
            return text == null ? null : RichText.RenderReport(text, template);
        } catch (Exception error) when (error is not OperationCanceledException || !cancel.IsCancellationRequested) {
            log?.Invoke("report refused: generation");
            return null;
        }
    }
}
