namespace PFlow.Core;

/// A process-local record of successful hashes. Callers hold a read-only lease while
/// checking the stamp, hashing and using the model. Failed hashes are never remembered.
public sealed class VerifiedModelStamp
{
    readonly Dictionary<string, (long Length, DateTime Written, string Sha)> verified = new(StringComparer.OrdinalIgnoreCase);
    public bool Matches(string path, long length, DateTime written, string sha)
    {
        lock (verified) return verified.TryGetValue(path, out var stamp) && stamp == (length, written, sha);
    }
    public void Remember(string path, long length, DateTime written, string sha)
    {
        lock (verified) verified[path] = (length, written, sha);
    }
}
