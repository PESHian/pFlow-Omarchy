using System.Runtime.InteropServices;
using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Input;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;
using PFlow.Linux.UI;

namespace PFlow.Linux.Tests;

static partial class ConsistencyTests
{
    internal static async Task TestStartupFailureAsync(Action<string, bool, string?> check)
    {
        foreach (var kind in new[] { "damaged Base", "backup words", "backup empty", "neither starts", "kept live" }) {
            var dir = Directory.CreateTempSubdirectory();
            try {
                var store = new StateStore(dir.FullName);
                var keys = new MockKeySource();
                using var trigger = new LinuxKeyTrigger(keys);
                var clip = new MockClipboardBackend();
                using var paste = new GuardedPasteInserter(clip, autoTick: false);
                var cards = new List<CopyCardOffer>();
                var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots,
                    new MutableWindowProvider(new ActiveWindowInfo("app", "app", "app", 500, 1001)),
                    new MutableA11yProbe(TargetAccessibilitySnapshot.ConfirmedEditableText(appName: "app", senderPid: 500)),
                    null, paste, store, cards.Add);
                bool live = kind == "kept live", damaged = kind == "damaged Base";
                int primary = 0, backup = 0;
                bool rejected = false;
                if (damaged) {
                    using var file = File.Create(Path.Combine(dir.FullName, LiveSpeechModel.FileName));
                    file.SetLength(LiveSpeechModel.Bytes);
                }
                using var manager = new LinuxSpeechManager(
                    _ => { primary++; throw new IOException(); },
                    (_, _) => {
                        backup++;
                        if (kind == "neither starts") throw new IOException();
                        return Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) =>
                            kind == "backup words" ? "Example." : ""));
                    }, "X64", startBase: async ct => {
                        if (!damaged) throw new IOException();
                        try { return await LinuxWhisperWorker.StartAsync(dir.FullName, dir.FullName, false, ct, true); }
                        catch (InvalidDataException) { rejected = true; throw; }
                    });
                var prefs = new Preferences { SpeechListener = damaged || live ? "base" : "parakeet",
                    Sounds = false, LiveTextMode = live ? LiveTextModes.Show : LiveTextModes.Off };
                using var loop = new LinuxDictationLoop(trigger, new RecoveryAudio(Enumerable.Repeat(.2f,32000).ToArray()),
                    (_, _, _) => throw new InvalidOperationException(), coord, prefs, speech: manager,
                    liveRecognizerFunc: (req, _, _, _) => Task.FromResult(new LiveWorkerProtocol.Response(req.Session, req.Sequence,
                        [new WhisperWindowSegment(0, 1000, "Example.", 0)], null, 5)));
                using var card = new CopyCardWindow(_ => true, (_, _, _, _, _) => throw new Exception(),
                    () => {}, _ => Task.FromResult(true), _ => Task.FromResult(false));
                card.Bind(loop.Failures!);
                var mark = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                loop.LiveTextUpdated += _ => mark.TrySetResult();
                keys.Press(1000);
                await loop.LastWorkTask!;
                if (live) await mark.Task.WaitAsync(TimeSpan.FromSeconds(4));
                keys.Release(1900);
                await loop.LastWorkTask!.WaitAsync(TimeSpan.FromSeconds(6));
                bool retry = kind is "damaged Base" or "neither starts";
                bool words = kind == "backup words";
                check("Listener start " + kind, rejected == damaged && primary == (live || damaged ? 0 : 1)
                    && backup == primary && (retry ? card.DisplayedRetry?.CanTry == true : card.DisplayedRetry == null)
                    && cards.Count == (live ? 1 : 0) && (!live || cards[0].Reason == LiveTake.KeptStatus)
                    && store.History.Count == (live || words ? 1 : 0) && clip.PasteCalls == (words ? 1 : 0),
                    $"rejected={rejected} primary={primary} backup={backup} retry={card.DisplayedRetry?.CanTry == true} copy={cards.Count} saved={store.History.Count} paste={clip.PasteCalls}");
            } finally { dir.Delete(true); }
        }
    }

    [DllImport("libc")]
    static extern uint umask(uint value);

    internal static async Task TestStartupChoicesAsync(Action<string, bool, string?> check)
    {
        uint old = umask(0x12);
        try {
            await PFlow.Linux.Program.Main(["--version"]);
            check("App entry point sets private umask", umask(old) == 0x3f, null);
        } finally { umask(old); }

        var root = Directory.CreateTempSubdirectory();
        try {
            var files = new ListenerFiles(Path.Combine(root.FullName, "models"), root.FullName, Path.Combine(root.FullName, "shared"));
            // Size-only candidates. A fake worker can load these sparse files,
            // but an eager hash during discovery would reject every candidate.
            foreach (var pack in new[] { ListenerPack.Base, ListenerPack.Small, ListenerPack.Parakeet }) {
                string folder = files.Account.Folder(pack);
                Directory.CreateDirectory(folder);
                foreach (var file in pack.Files) {
                    using var f = File.Create(Path.Combine(folder, file.FileName));
                    f.SetLength(file.Bytes);
                }
            }
            foreach (var (id, expected) in new[] {
                ("whisper", "whisper"), ("parakeet", "parakeet"), ("old", "whisper"),
                ("fresh", "base"), ("gone", "base")
            }) {
                string path = Directory.CreateDirectory(Path.Combine(root.FullName, id)).FullName;
                if (id == "gone") Directory.Delete(files.Account.Folder(ListenerPack.Small), true);
                if (id != "fresh") File.WriteAllText(Path.Combine(path, "settings.json"),
                    id == "old" ? "{}" : JsonSerializer.Serialize(new { speechListener = id == "gone" ? "whisper" : id }));
                var store = LinuxSettingsStore.Open(path);
                using var manager = new LinuxSpeechManager(
                    _ => Task.FromResult<IParakeetEngine>(new Program.FakeParakeet(_ => "")),
                    (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "")), "X64",
                    startBase: _ => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "")));
                var session = new ListenerSession(store, files, manager, action => action(), () => throw new Exception(), default);
                await session.Scan();
                check("Startup choice " + id, manager.ActiveId == expected && session.Active?.Id == expected &&
                    session.Message == "",
                    manager.ActiveId);
            }

            string fbPath = Directory.CreateDirectory(Path.Combine(root.FullName, "parakeet-fails")).FullName;
            File.WriteAllText(Path.Combine(fbPath, "settings.json"), JsonSerializer.Serialize(new { speechListener = "parakeet" }));
            // Restore Small on disk so Parakeet failure falls back to Small and offers Retry on Parakeet.
            string smallDir = files.Account.Folder(ListenerPack.Small);
            Directory.CreateDirectory(smallDir);
            foreach (var file in ListenerPack.Small.Files) {
                using var f = File.Create(Path.Combine(smallDir, file.FileName));
                f.SetLength(file.Bytes);
            }
            var fbStore = LinuxSettingsStore.Open(fbPath);
            using var fbManager = new LinuxSpeechManager(
                _ => throw new IOException("parakeet failed to start"),
                (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "")), "X64",
                startBase: _ => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "")));
            var fbSession = new ListenerSession(fbStore, files, fbManager, action => action(), () => throw new Exception(), default);
            await fbSession.Scan();
            check("Startup fallback marks failed listener for Try again with message under failed pack",
                fbSession.Active == ListenerPack.Small &&
                fbSession.Retry == ListenerPack.Parakeet &&
                fbSession.MessagePack == ListenerPack.Parakeet &&
                fbSession.Message == "Couldn’t start. Still using Whisper Small." &&
                fbSession.ChoiceLabel(ListenerPack.Parakeet, false) == "Try again",
                $"active={fbSession.Active?.Id} retry={fbSession.Retry?.Id} pack={fbSession.MessagePack?.Id} msg={fbSession.Message}");
        } finally { root.Delete(true); }
    }
}
