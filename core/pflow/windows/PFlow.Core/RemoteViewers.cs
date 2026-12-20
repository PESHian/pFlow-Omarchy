using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace PFlow.Core;

internal sealed class RemoteViewers
{
    internal const int MinPrefixLength = 6;
    readonly HashSet<string> processes = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> classes = new(StringComparer.OrdinalIgnoreCase);
    readonly List<string> prefixes = [];

    internal bool Matches(string window, string control, string program) =>
        classes.Contains(window) || classes.Contains(control) || processes.Contains(program)
        || prefixes.Any(prefix => program.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    // Only accept the bytes that passed the shared shape check at build time.
    internal static RemoteViewers? Load()
    {
        try {
            var assembly = typeof(RemoteViewers).Assembly;
            using var stream = assembly.GetManifestResourceStream("PFlow.RemoteViewers");
            var hash = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(a => a.Key == "RemoteViewersSHA256").Value;
            return Read(stream, hash);
        } catch (Exception) {
            return null;
        }
    }

    internal static RemoteViewers? Read(Stream? stream, string? hash)
    {
        if (stream == null || hash == null) return null;
        try {
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            if (Convert.ToHexString(SHA256.HashData(bytes)) != hash) return null;
            using var doc = JsonDocument.Parse(bytes);
            var result = new RemoteViewers();
            foreach (var product in doc.RootElement.EnumerateObject()) {
                var spec = product.Value.GetProperty("windows");
                foreach (var id in spec.GetProperty("processes").EnumerateArray()) {
                    var value = id.GetString();
                    if (string.IsNullOrWhiteSpace(value)) return null;
                    result.processes.Add(value);
                }
                foreach (var id in spec.GetProperty("classes").EnumerateArray()) {
                    var value = id.GetString();
                    if (string.IsNullOrWhiteSpace(value)) return null;
                    result.classes.Add(value);
                }
                foreach (var id in spec.GetProperty("processPrefixes").EnumerateArray()) {
                    var value = id.GetString();
                    if (string.IsNullOrWhiteSpace(value) || value.Length < MinPrefixLength) return null;
                    result.prefixes.Add(value);
                }
            }
            return result.processes.Count > 0 ? result : null;
        } catch (Exception) {
            return null;
        }
    }
}
