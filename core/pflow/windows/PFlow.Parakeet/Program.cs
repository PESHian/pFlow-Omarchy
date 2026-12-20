using System.Diagnostics;
using System.Text.Json;
using SherpaOnnx;

// Only private anonymous pipes carry audio and text. Never send native diagnostics to the app log.
var output = Console.Out; var sync = new object();
void Send(object value) { lock (sync) { output.WriteLine(JsonSerializer.Serialize(value)); output.Flush(); } }
try {
    if (args.Length != 2) return 2;
    string model = args[0]; int threads = int.Parse(args[1]);
    var watch = Stopwatch.StartNew();
    using var heartbeat = new Timer(_ => Send(new { status = "progress" }), null, 0, 500);
    var config = new OfflineRecognizerConfig();
    config.FeatConfig.SampleRate = 16000; config.FeatConfig.FeatureDim = 128;
    config.ModelConfig.Transducer.Encoder = Path.Combine(model, "encoder.int8.onnx");
    config.ModelConfig.Transducer.Decoder = Path.Combine(model, "decoder.int8.onnx");
    config.ModelConfig.Transducer.Joiner = Path.Combine(model, "joiner.int8.onnx");
    config.ModelConfig.Tokens = Path.Combine(model, "tokens.txt");
    config.ModelConfig.ModelType = "nemo_transducer";
    config.ModelConfig.NumThreads = Math.Clamp(threads, 1, 8); config.ModelConfig.Provider = "cpu";
    using var recognizer = new OfflineRecognizer(config);
    await heartbeat.DisposeAsync(); // Drain any in-flight progress write before handing over the pipe.
    Send(new { status = "ready", loadMs = watch.Elapsed.TotalMilliseconds });
    using var input = new BinaryReader(Console.OpenStandardInput());
    while (true) {
        int count;
        try { count = input.ReadInt32(); } catch (EndOfStreamException) { break; }
        // At most two hours of mono 16 kHz. The app serializes requests.
        if (count <= 0 || count > 16000 * 7200) return 3;
        var bytes = input.ReadBytes(checked(count * 4));
        if (bytes.Length != count * 4) return 3;
        var samples = new float[count]; Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
        using var stream = recognizer.CreateStream(); stream.AcceptWaveform(16000, samples);
        watch.Restart(); recognizer.Decode(stream); var result = stream.Result;
        Send(new { status = "result", text = result.Text, tokens = result.Tokens, timestamps = result.Timestamps, recognitionMs = watch.Elapsed.TotalMilliseconds });
    }
    return 0;
} catch {
    // No exception text: native/runtime errors may contain local paths or recognized words.
    Send(new { status = "error" }); return 1;
}
