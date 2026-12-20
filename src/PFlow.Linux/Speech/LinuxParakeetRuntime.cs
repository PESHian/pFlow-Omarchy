using System.Security.Cryptography;
using System.Collections.Concurrent;
using PFlow.Core;

namespace PFlow.Linux.Speech;

public static class LinuxParakeetRuntime
{

    public static IReadOnlyList<SpeechModel> Files(string architecture) => architecture.ToUpperInvariant() switch {
        "X64" => [
            new("sherpa-onnx 2.0.3", "libonnxruntime.so", "4b3607aebd1784b26b6f9b20e4bd974c7ab8287043e4d095cb7d2cb40b5e566e", 27026609),
            new("sherpa-onnx 2.0.3", "libsherpa-onnx-c-api.so", "641cea8ebc697d550212f781852d400a58295b51f4f55ee7854e84a82020fb4e", 5801096),
        ],
        "ARM64" => [
            new("sherpa-onnx 2.0.3", "libonnxruntime.so", "cfc800d4438f15e8d9017521326776ca7117d8783cb847ccccc2fc61ac4d540f", 34606912),
            new("sherpa-onnx 2.0.3", "libsherpa-onnx-c-api.so", "3aa964fa128df4a6cf23a48d03802c7f216c3ecdb6c27fe92b5f6c183dd0c3cc", 5236496),
        ],
        _ => throw new PlatformNotSupportedException("Parakeet is unavailable on this processor.")
    };

    // Trust only this process's verified open files. ctime changes even when an
    // edited file has had its original mtime put back. No statx means rehash.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    internal struct Stamp
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] public long Change;
        [FieldOffset(104)] public uint ChangeNanos;
        [FieldOffset(112)] public long Write;
        [FieldOffset(120)] public uint WriteNanos;
        [FieldOffset(136)] public ulong Device;
    }

    [DllImport("libc")]
    static extern int statx(Microsoft.Win32.SafeHandles.SafeFileHandle fd, string path, int flags, uint mask, out Stamp stamp);

    static Stamp? ReadStamp(FileStream stream)
    {
        const uint required = 0x3c0; // mtime, ctime, inode, size
        return statx(stream.SafeFileHandle, "", 0x1000, required, out var value) == 0 &&
            (value.Mask & required) == required ? value : null;
    }

    sealed class Verification
    {
        public readonly SemaphoreSlim Gate = new(1);
        public Stamp? Last;
    }
    static readonly ConcurrentDictionary<(string Path, string Hash), Verification> verified = new();

    public static Task<FileStream> VerifyAndLeaseAsync(
        string path,
        long expectedBytes,
        string expectedSha,
        string label,
        CancellationToken cancel,
        Action? onChunk = null) =>
        VerifyAndLeaseAsync(path, expectedBytes, expectedSha, label, cancel, onChunk, ReadStamp);

    internal static async Task<FileStream> VerifyAndLeaseAsync(
        string path, long expectedBytes, string expectedSha, string label, CancellationToken cancel,
        Action? onChunk, Func<FileStream, Stamp?> readStamp)
    {
        var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try {
            if (lease.Length != expectedBytes)
                throw new InvalidDataException($"{label} failed its size check.");

            var entry = verified.GetOrAdd((path, expectedSha), _ => new());
            await entry.Gate.WaitAsync(cancel);
            try {
                var before = readStamp(lease);
                if (before.HasValue && before.Equals(entry.Last)) return lease;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var chunk = new byte[1024 * 1024];
                int count;
                while ((count = await lease.ReadAsync(chunk, cancel)) > 0) {
                    hash.AppendData(chunk, 0, count);
                    onChunk?.Invoke();
                }
                string actual = Convert.ToHexString(hash.GetHashAndReset());
                if (before.HasValue && !before.Equals(readStamp(lease)))
                    throw new IOException($"{label} changed during verification.");
                if (!actual.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"{label} failed its checksum.");
                entry.Last = before;
            } finally { entry.Gate.Release(); }
            return lease;
        } catch {
            lease.Dispose();
            throw;
        }
    }
}
