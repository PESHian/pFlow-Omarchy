using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace PFlow.Core;

public sealed record ListenerPack
{
    public static readonly ListenerPack Base = new(SpeechListeners.Base, "Whisper Base", "", "",
        [new("Whisper Base", LiveSpeechModel.FileName, LiveSpeechModel.Sha, LiveSpeechModel.Bytes)]);
    public static readonly ListenerPack Small = new(SpeechListeners.Whisper, "Whisper Small", "whisper-small",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/", [SpeechModels.Small]);
    public static readonly ListenerPack Parakeet = new(SpeechListeners.Parakeet, "Parakeet", ParakeetModel.Folder,
        "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8/resolve/ed5d745623472f97cfc2e6c2916ee248798fc5a8/", ParakeetModel.Files);
    public static ListenerPack Recommend(string language, string arch) => ParakeetModel.Supports(language, arch) ? Parakeet : Small;
    public string Id { get; }
    public string Name { get; }
    internal string Folder { get; }
    internal string Url { get; }
    public IReadOnlyList<SpeechModel> Files { get; internal init; }
    public long Bytes => Files.Sum(f => f.Bytes);
    ListenerPack(string id, string name, string folder, string url, IReadOnlyList<SpeechModel> files)
        => (Id, Name, Folder, Url, Files) = (id, name, folder, url, files);
}

public sealed class ListenerStore(string data, string models)
{
    string Root => Path.Combine(data, "Listeners");
    public string Folder(ListenerPack pack) => pack.Id == SpeechListeners.Base ? models : Path.Combine(Root, pack.Folder);
    string Pending(ListenerPack pack) => pack.Id == SpeechListeners.Base ? throw new InvalidOperationException() : Folder(pack) + ".partial";
    string Safe(string path)
    {
        // Windows may redirect the profile. Only the store itself and its children belong to us.
        string root = Path.GetFullPath(Root);
        string full = Path.GetFullPath(path);
        if (full != root && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return path;
        for (string? item = full; item != null; item = Path.GetDirectoryName(item)) {
            try { if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked listener path."); }
            catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
            if (item == root) break;
        }
        return path;
    }
    FileStream Writer()
    {
        Directory.CreateDirectory(Safe(Root));
        return File.Open(Safe(Path.Combine(Root, ".writer")), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }
    async Task<bool> Matches(string path, SpeechModel file, CancellationToken token)
    {
        try {
            using var input = File.OpenRead(Safe(path));
            return input.Length == file.Bytes && Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false)).Equals(file.Sha, StringComparison.OrdinalIgnoreCase);
        } catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException) { return false; }
    }
    public async Task<bool> Valid(ListenerPack pack, string directory, CancellationToken token)
    {
        foreach (var file in pack.Files)
            if (!await Matches(Path.Combine(directory, file.FileName), file, token).ConfigureAwait(false)) return false;
        return true;
    }
    public bool Present(ListenerPack pack) => pack.Files.All(file => Length(Safe(Path.Combine(Folder(pack),file.FileName))) == file.Bytes);
    // Setup and the updater call this under the swap lock, while the source still has its original name.
    public async Task<int> PrepareInstall(string stagedModels, bool update)
    {
        try {
            if (!await Valid(ListenerPack.Base, stagedModels, default) &&
                !(update && !File.Exists(Path.Combine(stagedModels, LiveSpeechModel.FileName)) &&
                    await Valid(ListenerPack.Small, stagedModels, default))) return 1;
            foreach (var pack in new[] { ListenerPack.Small, ListenerPack.Parakeet })
                if (HasLegacy(pack)) await Import(pack, default, strict: true);
            return 0;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return InstallFailure(e); }
    }
    // HRESULT_FROM_WIN32(ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL). Other failures need a different remedy.
    internal static int InstallFailure(Exception error) => error is IOException &&
        (uint)error.HResult is 0x80070070 or 0x80070027 ? 3 : 2;

    public bool HasLegacy(ListenerPack pack)
    {
        foreach (var source in Sources(pack)) {
            try { File.GetAttributes(Path.Combine(source, pack.Files[0].FileName)); return true; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        }
        return false;
    }
    IEnumerable<string> Sources(ListenerPack pack) => new[] { data, models }.Select(parent =>
        pack.Id == SpeechListeners.Whisper ? parent : Path.Combine(parent, pack.Folder));

    // The caller may still use a verified legacy source if saving it failed.
    public async Task<string?> Legacy(ListenerPack pack, CancellationToken token, bool strict = false)
    {
        if (pack.Id == SpeechListeners.Base) return null;
        foreach (var source in Sources(pack)) {
            try { if (await Valid(pack, source, token)) return source; }
            catch (Exception e) when (!strict && e is (IOException or UnauthorizedAccessException)) { }
        }
        return null;
    }
    public async Task<string?> Import(ListenerPack pack, CancellationToken token, bool strict = false)
    {
        string dest = Folder(pack);
        if (await Valid(pack, dest, token)) return dest;
        if (pack.Id == SpeechListeners.Base) return null;
        if (await Legacy(pack, token, strict) is { } source) {
            using var writer = Writer();
            foreach (var file in pack.Files) {
                string target = Path.Combine(dest, file.FileName);
                if (await Matches(target, file, token)) continue;
                Directory.CreateDirectory(Safe(dest));
                string temp = Safe(target + ".import");
                File.Delete(temp);
                try {
                    using (var input = File.OpenRead(Safe(Path.Combine(source, file.FileName))))
                    using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await input.CopyToAsync(output, token);
                    if (!await Matches(temp, file, token)) throw new InvalidDataException();
                    File.Move(Safe(temp), Safe(target), true);
                } finally { File.Delete(Safe(temp)); }
            }
            return dest;
        }
        return null;
    }
    public long Partial(ListenerPack pack) => pack.Files.Sum(f => Length(Safe(Path.Combine(Pending(pack), f.FileName))));
    static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
    public static void RemoveForUninstall(string data)
    {
        var store = new ListenerStore(data, "");
        string root = store.Safe(store.Root);
        if (!Directory.Exists(root)) return;
        Exception? failure = null;
        void Attempt(Action remove)
        {
            try { remove(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { failure ??= e; }
        }
        using (store.Writer()) {
            foreach (var pack in new[] { ListenerPack.Small, ListenerPack.Parakeet }) {
                foreach (var dir in new[] { store.Folder(pack), store.Pending(pack) }) {
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in pack.Files) {
                        string path = Path.Combine(dir,file.FileName);
                        Attempt(() => File.Delete(store.Safe(path)));
                        Attempt(() => File.Delete(store.Safe(path + ".import")));
                    }
                    Attempt(() => Directory.Delete(store.Safe(dir)));
                }
            }
        }
        Attempt(() => File.Delete(store.Safe(Path.Combine(root,".writer"))));
        Attempt(() => Directory.Delete(store.Safe(root)));
        if (failure != null) throw failure;
    }
    public void DeletePartial(ListenerPack pack)
    {
        using var writer = Writer();
        string dir = Safe(Pending(pack));
        if (!Directory.Exists(dir)) return;
        foreach (var file in pack.Files) File.Delete(Safe(Path.Combine(dir,file.FileName)));
        Directory.Delete(dir);
    }
    public const string Stopped = "The download stopped. Check your connection and try again.";
    static async Task<HttpResponseMessage> Fetch(HttpClient http, Uri url, long offset, CancellationToken token)
    {
        for (int redirects = 0; redirects <= 5 && url.Scheme == Uri.UriSchemeHttps; redirects++) {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response) {
                if (response.Headers.Location is not { } location || !Uri.TryCreate(url,location,out var next)) break;
                url = next;
            }
        }
        throw new HttpRequestException(Stopped);
    }
    internal static SocketsHttpHandler Transport() => new() { UseCookies = false, AllowAutoRedirect = false };
    public Task Download(ListenerPack pack, IProgress<long>? progress, CancellationToken token) => Download(pack, progress, token, null);
    internal async Task Download(ListenerPack pack, IProgress<long>? progress, CancellationToken token, HttpMessageHandler? handler)
    {
        string pending = Safe(Pending(pack));
        using var writer = Writer();
        Directory.CreateDirectory(pending);
        using var http = new HttpClient(handler ?? Transport(), handler == null) { Timeout = TimeSpan.FromMinutes(2) };
        long done = 0;
        foreach (var file in pack.Files) {
            token.ThrowIfCancellationRequested();
            string path = Safe(Path.Combine(pending, file.FileName));
            if (!await Matches(path, file, token)) {
                long offset = Length(path);
                if (offset >= file.Bytes) { File.Delete(path); offset = 0; }
                using var reply = await Fetch(http, new Uri(pack.Url + file.FileName), offset, token);
                reply.EnsureSuccessStatusCode();
                if (reply.StatusCode == HttpStatusCode.OK) { offset = 0; File.Delete(Safe(path)); }
                else if (reply.StatusCode != HttpStatusCode.PartialContent || reply.Content.Headers.ContentRange is not { Unit: "bytes" } range ||
                    range.From != offset || range.To != file.Bytes - 1 || range.Length != file.Bytes) throw new InvalidDataException();
                using (var input = await reply.Content.ReadAsStreamAsync(token))
                using (var output = File.Open(Safe(path), offset == 0 ? FileMode.CreateNew : FileMode.Append, FileAccess.Write, FileShare.None)) {
                    if (output.Length != offset) throw new IOException();
                    var buffer = new byte[512 * 1024];
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    while (true) {
                        idle.CancelAfter(TimeSpan.FromMinutes(1));
                        int n;
                        try { n = await input.ReadAsync(buffer, idle.Token); }
                        catch (IOException e) { throw new HttpRequestException("Listener transfer interrupted.", e); }
                        if (n == 0) break;
                        if ((offset += n) > file.Bytes) break;
                        await output.WriteAsync(buffer.AsMemory(0,n), token);
                        progress?.Report(done + offset);
                    }
                }
                if (offset > file.Bytes) { File.Delete(Safe(path)); throw new InvalidDataException(); }
                if (offset < file.Bytes) throw new EndOfStreamException();
                if (!await Matches(path, file, token)) { File.Delete(Safe(path)); throw new InvalidDataException(); }
            }
            done += file.Bytes;
            progress?.Report(done);
        }
        token.ThrowIfCancellationRequested();
        string dest = Safe(Folder(pack));
        if (!Directory.Exists(dest)) {
            if (Directory.EnumerateFileSystemEntries(pending).Any(path => !pack.Files.Any(f => f.FileName == Path.GetFileName(path)))) throw new IOException();
            Directory.Move(Safe(pending), dest);
        }
        else {
            foreach (var file in pack.Files) File.Move(Safe(Path.Combine(pending,file.FileName)), Safe(Path.Combine(dest,file.FileName)), true);
            Directory.Delete(pending);
        }
    }
}
