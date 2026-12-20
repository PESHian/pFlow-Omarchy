namespace PFlow.Core;

public static class EngineEnvironment
{
    // Options inherited from a shell must never add downloads, servers, logs or credentials.
    public static void Offline(IDictionary<string, string?> environment)
    {
        foreach (string key in environment.Keys.ToArray()) {
            string name = key.ToUpperInvariant();
            if (name.StartsWith("LLAMA_ARG_") || name.StartsWith("HF_") || name.StartsWith("HUGGING_FACE_")
                || name.StartsWith("HUGGINGFACE_") || name.EndsWith("_TOKEN") || name.EndsWith("_API_KEY")) environment.Remove(key);
        }
        environment["HF_HUB_OFFLINE"] = "1";
        environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
    }
}
