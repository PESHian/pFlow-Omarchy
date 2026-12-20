namespace PFlow.Core;

/// sherpa-onnx 2.0.3, NVIDIA Parakeet TDT 0.6B v3 int8. Whisper remains the fallback.
public static class ParakeetModel
{
    public const string Folder = "parakeet-v3-int8";
    static readonly HashSet<string> Languages = new("bg hr cs da nl en et fi fr de el hu it lv lt mt pl pt ro sk sl es sv ru uk".Split(' '), StringComparer.OrdinalIgnoreCase);
    public static bool Supports(string language, string architecture) =>
        architecture is "X64" or "Arm64" && Languages.Contains(language);
    public static readonly IReadOnlyList<SpeechModel> Files = [
        new("Parakeet encoder", "encoder.int8.onnx", "1afbe69c1ffdabee94755f42e4daf1d93549131a3da11356bda84fcef0f2c479", 652282294),
        new("Parakeet decoder", "decoder.int8.onnx", "0222a86147299d4dee90edf95b6d13827edb42ad8b7c9cf0b2582f030937c0b5", 11845274),
        new("Parakeet joiner", "joiner.int8.onnx", "cbd02f3696e9944970111fb439d9c3fd365a80374565f13f2b9c7007d253fc98", 6355277),
        new("Parakeet tokens", "tokens.txt", "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d", 93939)];
}
