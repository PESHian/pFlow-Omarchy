using PFlow.Core;

namespace PFlow.Linux.Speech;

// A download belongs to one profile. Imports from a former package are read-only.
internal sealed class ListenerFiles(string models, string data, string shared = "/var/lib/pflow")
{
    internal readonly ListenerStore Account = new(data, models);
    readonly ListenerStore inherited = new(shared, models);

    internal bool MigrationFailed(ListenerPack pack) => Directory.Exists(inherited.Folder(pack) + ".failed");

    internal async Task<string?> Find(ListenerPack pack, CancellationToken token, bool verify = true, bool reportFailure = false)
    {
        Exception? failure = null;
        foreach (var store in new[] { Account, inherited }) {
            try {
                if (store.Present(pack) && (!verify || await Verified(store.Folder(pack))))
                    return store.Folder(pack);
                WrongSize(store.Folder(pack));
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failure = e; }
            if (pack == ListenerPack.Base) break;
        }
        // Unpackaged development builds may have the old layout.
        string folder = pack == ListenerPack.Parakeet ? Path.Combine(models, ParakeetModel.Folder) : models;
        if (pack != ListenerPack.Base && !WrongSize(folder) &&
            pack.Files.All(f => File.Exists(Path.Combine(folder, f.FileName))) &&
            (!verify || await Verified(folder))) return folder;
        if (reportFailure && failure != null) throw failure;
        return null;

        bool WrongSize(string path)
        {
            foreach (var f in pack.Files) {
                try {
                    if (new FileInfo(Path.Combine(path, f.FileName)).Length != f.Bytes) {
                        failure ??= new InvalidDataException();
                        return true;
                    }
                } catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
            }
            return false;
        }

        async Task<bool> Verified(string path)
        {
            foreach (var f in pack.Files) {
                try {
                    using var lease = await LinuxParakeetRuntime.VerifyAndLeaseAsync(
                        Path.Combine(path, f.FileName), f.Bytes, f.Sha, f.Title, token);
                } catch (InvalidDataException e) { failure ??= e; return false; }
            }
            return true;
        }
    }

    internal async Task<string> WorkerRoot(ListenerPack pack, CancellationToken token)
    {
        string folder = await Find(pack, token, reportFailure: true) ?? throw new FileNotFoundException();
        return pack == ListenerPack.Parakeet ? Path.GetDirectoryName(folder)! : folder;
    }
}
