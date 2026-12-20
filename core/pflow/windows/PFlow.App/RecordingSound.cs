using System.Text.Json;
using PFlow.Core;

namespace PFlow.Windows;

internal sealed record RecordingSound(string Id, string Name, string Start, string End)
{
    static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "sounds");
    public static readonly RecordingSound[] All = JsonSerializer.Deserialize<RecordingSound[]>(
        File.ReadAllBytes(Path.Combine(Folder, "sounds.json")), StateStore.Json)!;

    public static RecordingSound Resolve(string? id) => All.FirstOrDefault(x => x.Id == id) ?? All[0];

    public static byte[] Wave(string? id, bool start)
    {
        var choice = Resolve(id);
        var wave = File.ReadAllBytes(Path.Combine(Folder, start ? choice.Start : choice.End));
        // Shared cues are mono 16-bit PCM at about 4,915 RMS. Windows cues are about 500 RMS.
        var samples = MemoryMarshal.Cast<byte, short>(wave.AsSpan(44));
        for (int i = 0; i < samples.Length; i++) samples[i] /= 10;
        return wave;
    }
}

internal sealed class SoundPreview(Preferences preferences, Func<bool> busy, Action<bool> play)
{
    int generation;
    public void Cancel() => generation++;
    public async Task Play()
    {
        int request = ++generation;
        if (!preferences.Sounds || busy()) return;
        play(true);
        await Task.Delay(300);
        if (request == generation && preferences.Sounds && !busy()) play(false);
    }
}
