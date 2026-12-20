namespace PFlow.Core;

public static class ParakeetRuntime
{
    public static IReadOnlyList<SpeechModel> Files(string architecture) => architecture switch {
        "X64" => [
            new("sherpa-onnx 2.0.3", "onnxruntime.dll", "7f66f939a881baf4f46a2216496798edf4a1429878b646d12674aa62f27d8a25", 17799168),
            new("sherpa-onnx 2.0.3", "sherpa-onnx-c-api.dll", "7e68a48e07aec932f19193e9a6e11edf3b7de6ee80b5275c61ae2e1a59df99f6", 4795392),
        ],
        "Arm64" => [
            new("sherpa-onnx 2.0.3", "onnxruntime.dll", "968d081836cad9af537105f59e34d4997bca2ce6d78ff39d3e47660620e8a642", 17635328),
            new("sherpa-onnx 2.0.3", "sherpa-onnx-c-api.dll", "c796501344d6586907cab3bbfa819eb2d2d1aebe3a55766fd6306826701982ab", 4767232),
        ],
        _ => throw new PlatformNotSupportedException("The faster speech engine is unavailable on this processor.")
    };
}
