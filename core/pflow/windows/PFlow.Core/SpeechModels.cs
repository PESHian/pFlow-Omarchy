namespace PFlow.Core;

/// The speech model for the finished text: one pinned file from the whisper.cpp model repository.
public sealed record SpeechModel(string Title, string FileName, string Sha, long Bytes);

/// Small is an optional finishing listener on Windows.
public static class SpeechModels
{
    public static readonly SpeechModel Small = new("Whisper small", "ggml-small.bin", "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b", 487601967);
    /// The downloads 0.1.25 offered next to small (large-v3-turbo q8_0 and medium q5_0), removed in
    /// 0.1.26: 3-4 times small's time per take on the owner's PC. At start pFlow deletes these exact
    /// files from its own folder, with their unfinished downloads, and nothing else. A saved choice of
    /// either (settings key speechModel) is no longer read: every take runs on small.
    public static readonly IReadOnlyList<SpeechModel> Retired = [
        new("Whisper large-v3-turbo", "ggml-large-v3-turbo-q8_0.bin", "317eb69c11673c9de1e1f0d459b253999804ec71ac4c23c17ecf5fbe24e259a1", 874188075),
        new("Whisper medium", "ggml-medium-q5_0.bin", "19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f", 539212467)];
    /// Only a file with the very size and SHA-256 pFlow downloaded is deleted; anything else by that name is left alone.
    public static readonly IReadOnlyList<string> RetiredFiles = [.. Retired.Select(model => model.FileName)];
}
