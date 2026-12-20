using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Audio;
using PFlow.Linux.Input;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;

namespace PFlow.Linux.Tests;

[SupportedOSPlatform("linux")]
static class Program
{
    static int passed, failed;

    static void Check(string name, bool condition, string? detail = null)
    {
        if (condition) { passed++; return; }
        failed++;
        Console.Error.WriteLine($"FAIL: {name}" + (detail != null ? $" ({detail})" : ""));
    }

    [System.Runtime.InteropServices.DllImport("libgtk-4.so.1")]
    static extern void gtk_init();

    static void TestLogChooser()
    {
        var parent = Gtk.Window.New();
        var status = Gtk.Label.New("");
        int writes = 0;
        foreach (var response in new[] { Gtk.ResponseType.Cancel, Gtk.ResponseType.Accept }) {
            UI.SettingsWindow.PromptSaveTroubleshootingLog(parent, status, new LinuxPaths(), _ => {
                writes++;
                throw new IOException();
            });
            var windows = Gtk.Window.GetToplevels();
            var chooser = Enumerable.Range(0, (int)windows.GetNItems())
                .Select(i => windows.GetObject((uint)i)).OfType<Gtk.FileChooserDialog>().SingleOrDefault();
            Check("Save log uses a local GTK save dialog", chooser?.GetAction() == Gtk.FileChooserAction.Save &&
                chooser.GetVisible() && chooser.GetModal());
            if (chooser == null) break;
            chooser.SetCurrentFolder(Gio.FileHelper.NewForPath(Path.GetTempPath()));
            chooser.SetCurrentName(Guid.NewGuid() + ".txt");
            var context = GLib.MainContext.Default();
            bool WaitUntil(Func<bool> ready) => SpinWait.SpinUntil(() => {
                while (context.Iteration(false)) { }
                return ready();
            }, 3000);
            Check("Log chooser has a destination", WaitUntil(() => chooser.GetFile()?.GetPath() != null));
            chooser.Response((int)response);
            Check("Log chooser closes after a response", WaitUntil(() => !chooser.GetVisible()));
            if (response == Gtk.ResponseType.Cancel)
                Check("Cancel does not export or report a failure", writes == 0 && status.GetText() == "");
            else
                Check("Save errors are not cancellations", writes == 1 && status.GetText() == "pFlow couldn’t save the log.");
        }
        parent.Destroy();
    }

    static void TestReadOnlySwitch()
    {
        Gtk.Module.Initialize();
        gtk_init();
        TestLogChooser();
        const UnixFileMode readOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        const UnixFileMode writable = readOnly | UnixFileMode.UserWrite;
        var dir = Directory.CreateTempSubdirectory();
        try {
            var store = new StateStore(dir.FullName);
            var box = Gtk.Box.New(Gtk.Orientation.Vertical, 0);
            int rejected = 0;
            UI.SettingsWindow.AddSwitch(box, SettingsCopy.Shared.Switches.Live.Title, "", true, next => {
                store.Preferences.LiveTextMode = next ? LiveTextModes.Show : LiveTextModes.Off;
                try { LinuxSettingsStore.SavePreferences(store); return true; }
                catch (UnauthorizedAccessException) { rejected++; return false; }
            });
            var row = box.GetFirstChild()!;
            var toggle = (Gtk.Switch)row.GetLastChild()!;
            var word = (Gtk.Label)toggle.GetPrevSibling()!;
            foreach (bool expected in new[] { false, true }) {
                File.SetUnixFileMode(dir.FullName, writable);
                toggle.SetActive(expected);
                File.SetUnixFileMode(dir.FullName, readOnly);
                toggle.SetActive(!expected);
                CheckSwitch(expected);
            }
            void CheckSwitch(bool expected) {
                Check("knob, track and word match saved preference after failed write",
                    toggle.GetActive() == expected && toggle.GetState() == expected &&
                    word.GetLabel() == (expected ? "On" : "Off") &&
                    LiveTextModes.ShowsPreview(new StateStore(dir.FullName).Preferences.LiveTextMode) == expected);
            }
            Check("one failed write per rejected toggle", rejected == 2);
        } finally {
            File.SetUnixFileMode(dir.FullName, writable);
            dir.Delete(true);
        }
    }

    static async Task<int> Main(string[] args)
    {
        LinuxPaths.ApplyPrivateUmask();

        if (args.FirstOrDefault() == "--test-reports") {
            if (args.Length == 1) ReportTests.Editor(Check);
            await ReportTests.Run(Check, args.ElementAtOrDefault(1), args.Skip(2).ToArray());
            Console.WriteLine($"Report checks: {passed} passed, {failed} failed");
            return failed == 0 ? 0 : 1;
        }
        if (args.Contains("--test-switch")) {
            ReportTests.Editor(Check);
            TestReadOnlySwitch();
            SettingsShots.RunGtkChecks(Check, width: 420, height: 740, warnings: false);
            SettingsShots.RunGtkChecks(Check, width: 420, height: 740, warnings: true);
            Console.WriteLine($"Switch checks: {passed} passed, {failed} failed");
            return failed == 0 ? 0 : 1;
        }
        if (args.Length >= 5 && args[0] == "--render-settings-shots") {
            Gtk.Module.Initialize();
            SettingsShots.RunGtkChecks(Check, shotDir: args[1], prefix: args[2], theme: args[3],
                width: int.Parse(args[4]), height: args.Length >= 6 ? int.Parse(args[5]) : 820,
                warnings: args.Contains("--warnings"));
            Console.WriteLine($"Shot checks ({args[2]}): {passed} passed, {failed} failed");
            return failed == 0 ? 0 : 1;
        }
        // Exercise real GTK widgets in the normal suite, including on headless builders.
        using (var gtk = Process.Start(new ProcessStartInfo("xvfb-run") {
            ArgumentList = { "-a", "env", "GDK_BACKEND=x11", "GSK_RENDERER=cairo", "DBUS_SESSION_BUS_ADDRESS=", "dotnet", typeof(Program).Assembly.Location, "--test-switch" }
        })!) {
            await gtk.WaitForExitAsync();
            Check("read-only switch rollback", gtk.ExitCode == 0);
        }
        TestPathsAndPermissions();
        TestActivationKeys();
        await TestLinuxSliceAsync();
        TestUsEnglishNormalizer();
        TestWaveAndRms();
        await TestMidTakeReadFailurePreservesSamplesAsync();
        await TestRuntimeVerificationAsync();
        await TestSpeechManagerFallbackAndPrivacyAsync();
        await Phase2Tests.RunAllAsync(Check);
        await DebianPhase2Tests.RunAllAsync(Check);
        await ReportTests.Run(Check);
        await Phase3Tests.RunAllAsync(Check);
        DesktopKeyTests.Run(Check);
        await ConsistencyTests.RunAllAsync(Check);
        await LiveCursorTests.RunAllAsync(Check);

        string? integrationDir = null;
        for (int i = 0; i < args.Length - 1; i++) {
            if (args[i] == "--integration") integrationDir = args[i + 1];
        }
        if (integrationDir != null) {
            await TestRealWorkersAndSameSoundAsync(integrationDir);
        }

        Console.WriteLine($"PFlow.Linux.Tests: {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    static void TestPathsAndPermissions()
    {
        string root = Path.Combine(Path.GetTempPath(), $"pflow-linux-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try {
            var env = new Dictionary<string, string?> {
                ["HOME"] = Path.Combine(root, "home"),
                ["XDG_CONFIG_HOME"] = Path.Combine(root, "cfg"),
                ["XDG_DATA_HOME"] = Path.Combine(root, "data"),
                ["XDG_STATE_HOME"] = Path.Combine(root, "state"),
            };
            Directory.CreateDirectory(env["HOME"]!);
            Directory.CreateDirectory(env["XDG_CONFIG_HOME"]!);

            var release = new LinuxPaths(LinuxAppIdentity.Release, k => env.GetValueOrDefault(k), Path.Combine(root, "app"));
            var dev = new LinuxPaths(LinuxAppIdentity.Dev, k => env.GetValueOrDefault(k), Path.Combine(root, "app"));

            Check("release and dev config directories are isolated",
                release.ConfigDirectory.EndsWith("/pflow", StringComparison.Ordinal) &&
                dev.ConfigDirectory.EndsWith("/pflow-dev", StringComparison.Ordinal) &&
                release.ConfigDirectory != dev.ConfigDirectory);

            // Tighten an existing world-readable folder to 0700.
            Directory.CreateDirectory(release.ConfigDirectory);
            File.SetUnixFileMode(release.ConfigDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            release.EnsurePrivateDirectories();
            var dirMode = File.GetUnixFileMode(release.ConfigDirectory);
            Check("config directory tightened to 0700",
                dirMode == (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute), dirMode.ToString());

            // Atomic StateStore writes must inherit umask(0077) -> mode 0600.
            var store = new StateStore(release.ConfigDirectory);
            store.Preferences.ActivationKey = LinuxActivationKeys.DefaultId;
            store.SavePreferences();
            store.Add(new Transcript(Guid.NewGuid(), "Fictional sample.", DateTimeOffset.UtcNow, 1.5, "Mic", 2, "App", "app", "inserted"));

            var settingsMode = File.GetUnixFileMode(Path.Combine(release.ConfigDirectory, "settings.json"));
            var historyMode = File.GetUnixFileMode(Path.Combine(release.ConfigDirectory, "history.json"));
            const UnixFileMode expected0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Check("settings.json created with mode 0600", settingsMode == expected0600, settingsMode.ToString());
            Check("history.json created with mode 0600", historyMode == expected0600, historyMode.ToString());
            Check("new install sets ListenerNoticeSeen and Parakeet default",
                store.Preferences.ListenerNoticeSeen && store.Preferences.SpeechListener == SpeechListeners.Parakeet);

            // XDG_DOWNLOAD_DIR parsing and fallback.
            Check("downloads fallback is HOME/Downloads",
                release.ResolveDownloadsDirectory(k => env.GetValueOrDefault(k)) == Path.Combine(env["HOME"]!, "Downloads"));
            File.WriteAllText(Path.Combine(env["XDG_CONFIG_HOME"]!, "user-dirs.dirs"), "XDG_DOWNLOAD_DIR=\"$HOME/MyDownloads\"\n");
            Check("XDG_DOWNLOAD_DIR expands $HOME",
                release.ResolveDownloadsDirectory(k => env.GetValueOrDefault(k)) == Path.Combine(env["HOME"]!, "MyDownloads"));
            File.WriteAllText(Path.Combine(env["XDG_CONFIG_HOME"]!, "user-dirs.dirs"), "XDG_DOWNLOAD_DIR=\"$HOME/../escape\"\n");
            Check("XDG_DOWNLOAD_DIR rejects parent traversal",
                release.ResolveDownloadsDirectory(k => env.GetValueOrDefault(k)) == Path.Combine(env["HOME"]!, "Downloads"));

            // Bundled models lookup prefers appBase/models first.
            string bundledModels = Path.Combine(root, "app", "models");
            Directory.CreateDirectory(bundledModels);
            Check("bundled app models directory wins over XDG data",
                release.ResolveModelsDirectory() == bundledModels);
        } finally {
            Directory.Delete(root, recursive: true);
        }
    }

    static void TestActivationKeys()
    {
        Check("default Linux activation key is Right Ctrl",
            LinuxActivationKeys.DefaultId == "rightControl" &&
            LinuxActivationKeys.Resolve(null).EvdevCode == LinuxActivationKeys.KeyRightCtrl);
        Check("fresh core Preferences.ActivationKey resolves to Right Ctrl",
            LinuxActivationKeys.Resolve(new Preferences().ActivationKey).Id == "rightControl");

        Check("Right Alt offered without AltGr and hidden with AltGr",
            LinuxActivationKeys.Offered(hasAltGr: false).Any(k => k.Id == "rightAlt") &&
            !LinuxActivationKeys.Offered(hasAltGr: true).Any(k => k.Id == "rightAlt"));

        // Allowlist: F1-F24 and right-side modifiers only.
        for (uint f = LinuxActivationKeys.KeyF1; f <= LinuxActivationKeys.KeyF10; f++) {
            Check($"F-key {f} allowed", LinuxActivationKeys.IsAllowedEvdev(f));
        }
        Check("F11 and F12 allowed",
            LinuxActivationKeys.IsAllowedEvdev(LinuxActivationKeys.KeyF11) &&
            LinuxActivationKeys.IsAllowedEvdev(LinuxActivationKeys.KeyF12));
        for (uint f = LinuxActivationKeys.KeyF13; f <= LinuxActivationKeys.KeyF24; f++) {
            Check($"F-key {f} allowed", LinuxActivationKeys.IsAllowedEvdev(f));
        }
        Check("Right Ctrl, Right Super, Right Alt (no AltGr) allowed",
            LinuxActivationKeys.IsAllowedEvdev(LinuxActivationKeys.KeyRightCtrl) &&
            LinuxActivationKeys.IsAllowedEvdev(LinuxActivationKeys.KeyRightMeta) &&
            LinuxActivationKeys.IsAllowedEvdev(LinuxActivationKeys.KeyRightAlt, hasAltGr: false) &&
            !LinuxActivationKeys.IsAllowedEvdev(LinuxActivationKeys.KeyRightAlt, hasAltGr: true));

        // Refusals: typing keys, Escape (without obsolete cancel wording), Left Super, Shift, CapsLock, PrintScreen, Left Ctrl, Left Alt.
        uint[] refused = [1 /* ESC */, 2 /* 1 */, 14 /* BS */, 15 /* TAB */, 16 /* Q */, 28 /* ENTER */, 29 /* LCTRL */,
            30 /* A */, 42 /* LSHIFT */, 54 /* RSHIFT */, 56 /* LALT */, 57 /* SPACE */, 58 /* CAPSLOCK */, 99 /* SYSRQ */, 125 /* LMETA */, 272 /* BTN_LEFT */];
        foreach (uint code in refused) {
            Check($"evdev {code} refused", LinuxActivationKeys.Refusal(code, false) != null);
        }
        string escMsg = LinuxActivationKeys.Refusal(LinuxActivationKeys.KeyEsc, false) ?? "";
        Check("Escape refusal does not claim Escape cancels dictation",
            escMsg.Length > 0 && !escMsg.Contains("cancel", StringComparison.OrdinalIgnoreCase), escMsg);

        // Learned F-key round-trip and safety against tampered saved IDs.
        var f1 = LinuxActivationKeys.FromEvdev(LinuxActivationKeys.KeyF1);
        Check("F1 formats as linux:evdev:3B and round-trips",
            f1.Id == "linux:evdev:3B" && LinuxActivationKeys.Resolve(f1.Id).EvdevCode == LinuxActivationKeys.KeyF1);
        Check("tampered saved typing key falls back to Right Ctrl",
            LinuxActivationKeys.Resolve("linux:evdev:1E").Id == LinuxActivationKeys.DefaultId);
        Check("MovedNote explains AltGr move to Right Ctrl",
            (LinuxActivationKeys.MovedNote("rightAlt", true) ?? "").Contains("Right Ctrl", StringComparison.Ordinal));
    }

    static void TestUsEnglishNormalizer()
    {
        Check("normalizes UK spellings to US English",
            UsEnglishNormalizer.Normalize("The grey colour of the programme centre was cancelled whilst the organisation analysed it.") ==
            "The gray color of the program center was canceled while the organization analyzed it.");

        Check("preserves title case and uppercase",
            UsEnglishNormalizer.Normalize("Colour COLOUR Organised REALISE") == "Color COLOR Organized REALIZE");

        Check("skips non-English languages",
            UsEnglishNormalizer.Normalize("Le centre colour", language: "fr") == "Le centre colour");

        Check("respects protected dictionary terms",
            UsEnglishNormalizer.Normalize("Keep Colour but fix behaviour.", "en", ["Colour"]) ==
            "Keep Colour but fix behavior.");
    }

    static void TestWaveAndRms()
    {
        float[] samples = new float[1600];
        for (int i = 0; i < samples.Length; i++) samples[i] = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);
        float rms = PulseAudioRecorder.ComputeRms(samples);
        Check("RMS matches expected sine amplitude", Math.Abs(rms - 0.5f / MathF.Sqrt(2f)) < 0.01f, rms.ToString(CultureInfo.InvariantCulture));
        Check("RMS ignores NaN/Infinity", PulseAudioRecorder.ComputeRms([float.NaN, float.PositiveInfinity, 0.5f, 0.5f]) > 0.3f);

        string wav = Path.Combine(Path.GetTempPath(), $"pflow-wav-{Guid.NewGuid():N}.wav");
        try {
            Write16kMono16BitWav(wav, samples);
            float[] readBack = WaveAudio.Read16kMono(wav);
            Check("WAV round-trip preserves length and samples",
                readBack.Length == samples.Length && Math.Abs(readBack[100] - samples[100]) < 0.001f);
        } finally {
            File.Delete(wav);
        }
    }

    sealed class FailingPulseReader(int okChunks, float sampleValue, int errorCode) : IPulseReader
    {
        int calls;
        public bool Disposed { get; private set; }

        public int Read(float[] buffer, out int error)
        {
            if (calls < okChunks) {
                calls++;
                Array.Fill(buffer, sampleValue);
                error = 0;
                return 0;
            }
            error = errorCode;
            return -1;
        }

        public void Dispose() => Disposed = true;
    }

    static async Task TestMidTakeReadFailurePreservesSamplesAsync()
    {
        const int okChunks = 3;
        const float sampleValue = 0.25f;
        var logs = new List<string>();
        var chunks = new List<float[]>();
        var levels = new List<float>();
        var fakeReader = new FailingPulseReader(okChunks, sampleValue, errorCode: 11);
        var recorder = new PulseAudioRecorder(logs.Add, _ => fakeReader);

        float[] captured = await recorder.CaptureAsync(null, levels.Add, chunks.Add, CancellationToken.None);

        Check("PF18 mid-take read failure excludes the prefix from retry", !recorder.Complete);
        Check("mid-take read failure returns all chunks already recorded",
            captured.Length == okChunks * 320 &&
            captured.All(s => s == sampleValue) &&
            chunks.Count == okChunks &&
            levels.Count == okChunks,
            $"len={captured.Length} chunks={chunks.Count}");
        Check("mid-take read failure disposes reader and logs reason only",
            fakeReader.Disposed &&
            logs.Count == 1 &&
            logs[0].Contains("pulse error=11", StringComparison.Ordinal) &&
            !logs[0].Contains("0.25", StringComparison.Ordinal),
            string.Join(" | ", logs));
    }

    static void Write16kMono16BitWav(string path, ReadOnlySpan<float> samples)
    {
        using var stream = File.Create(path);
        var header = new byte[44];
        int dataBytes = checked(samples.Length * 2);
        "RIFF"u8.CopyTo(header.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(header.AsSpan(8, 4));
        "fmt "u8.CopyTo(header.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24, 4), 16000);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28, 4), 32000);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(34, 2), 16);
        "data"u8.CopyTo(header.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40, 4), dataBytes);
        stream.Write(header);

        var pcm = new byte[dataBytes];
        for (int i = 0; i < samples.Length; i++) {
            float clamped = Math.Clamp(samples[i], -1f, 1f);
            short val = (short)Math.Round(clamped * 32767f);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), val);
        }
        stream.Write(pcm);
    }

    static async Task TestRuntimeVerificationAsync()
    {
        var x64 = LinuxParakeetRuntime.Files("X64");
        var arm64 = LinuxParakeetRuntime.Files("Arm64");
        Check("Linux runtime pins X64 and Arm64 .so files with 64-char sha256",
            x64.Count == 2 && arm64.Count == 2 &&
            x64.All(f => f.FileName.EndsWith(".so", StringComparison.Ordinal) && f.Sha.Length == 64 && f.Bytes > 0) &&
            arm64.All(f => f.FileName.EndsWith(".so", StringComparison.Ordinal) && f.Sha.Length == 64 && f.Bytes > 0));

        string tempFile = Path.Combine(Path.GetTempPath(), $"pflow-hash-{Guid.NewGuid():N}.bin");
        try {
            byte[] payload = "pflow-linux-checksum-test"u8.ToArray();
            await File.WriteAllBytesAsync(tempFile, payload);
            string sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

            using (var lease = await LinuxParakeetRuntime.VerifyAndLeaseAsync(tempFile, payload.Length, sha, "test", CancellationToken.None)) {
                Check("valid file passes size and checksum check", lease.Length == payload.Length);
            }

            bool rejectedTamper = false;
            try {
                using var _ = await LinuxParakeetRuntime.VerifyAndLeaseAsync(tempFile, payload.Length, new string('0', 64), "test", CancellationToken.None);
            } catch (InvalidDataException) { rejectedTamper = true; }
            Check("tampered checksum is rejected", rejectedTamper);

            bool rejectedSize = false;
            try {
                using var _ = await LinuxParakeetRuntime.VerifyAndLeaseAsync(tempFile, payload.Length + 1, sha, "test", CancellationToken.None);
            } catch (InvalidDataException) { rejectedSize = true; }
            Check("wrong file size is rejected", rejectedSize);
        } finally {
            File.Delete(tempFile);
        }
    }

    internal sealed class FakeParakeet(Func<float[], string> run) : IParakeetEngine
    {
        public bool Exited { get; private set; }
        public double LoadMs => 12.5;
        public Task<(string Text, double RecognitionMs)> TranscribeAsync(float[] samples, CancellationToken cancel) =>
            Task.FromResult((run(samples), 42.0));
        public void Dispose() => Exited = true;
    }

    internal sealed class FakeWhisper(Func<float[], string, string> run) : IWhisperEngine
    {
        public bool Exited { get; private set; }
        public bool LiveModelLoaded => true;
        public double LoadMs => 25.0;
        public int DisposeCount { get; private set; }
        public Task<(string Text, double RecognitionMs)> TranscribeSamplesAsync(float[] samples, string language, string prompt, CancellationToken cancel) =>
            Task.FromResult((run(samples, language), 88.0));
        public Task<LiveWorkerProtocol.Response> RecognizeLiveAsync(LiveWindowRequest request, string language, TimeSpan limit, CancellationToken cancel) =>
            Task.FromResult(new LiveWorkerProtocol.Response(request.Session, request.Sequence, [], null, 10));
        public void Dispose() { Exited = true; DisposeCount++; }
    }

    static async Task TestLinuxSliceAsync()
    {
        foreach (var initial in new string?[] { null, "{}", "{\"liveTextMode\":\"off\"}", "{\"liveTextMode\":\"type\"}" }) {
            string dir = Directory.CreateTempSubdirectory().FullName;
            try {
                if (initial != null) File.WriteAllText(Path.Combine(dir, "settings.json"), initial);
                var profile = LinuxSettingsStore.Open(dir);
                Check("startup enables live words once", profile.Preferences.LiveTextMode == LiveTextModes.Show &&
                    profile.Preferences.WindowsLiveWordsMigrated);
                profile.Preferences.LiveTextMode = LiveTextModes.Off;
                LinuxSettingsStore.SavePreferences(profile);
                Check("saved Off after migration survives", LinuxSettingsStore.Open(dir).Preferences.LiveTextMode == LiveTextModes.Off);
            } finally { Directory.Delete(dir, true); }
        }
        var sounds = PFlow.Windows.RecordingSound.All;
        Check("five cue pairs, unknown and missing both Classic", sounds.Length == 5 &&
            PFlow.Windows.RecordingSound.Resolve("bad").Id == "classic" && PFlow.Windows.RecordingSound.Resolve(null).Id == "classic");
        foreach (var sound in sounds) foreach (bool start in new[] { true, false }) {
            byte[] wave = PFlow.Windows.RecordingSound.Wave(sound.Id, start);
            Check("shared cue PCM is mono at 48 kHz", wave.Length > 44 && BitConverter.ToInt32(wave, 24) == 48000 &&
                BitConverter.ToInt16(wave, 22) == 1 && BitConverter.ToInt16(wave, 34) == 16);
        }
        var prefs = new Preferences { Sounds = true };
        var plays = new List<bool>();
        var preview = new PFlow.Windows.SoundPreview(prefs, () => false, plays.Add);
        await preview.Play();
        prefs.Sounds = false;
        await preview.Play();
        Check("one preview pair, silence when off", plays.SequenceEqual(new[] { true, false }));
        foreach (int seconds in new[] { 30, 31, 152, 360 }) {
            int sent = 0, calls = 0, primary = 0;
            var original = new float[seconds * 16000 + (seconds == 30 ? 0 : 7)];
            for (int i = 0; i < original.Length; i++) original[i] = (i % 7919 + 1) / 8000f;
            using var manager = new LinuxSpeechManager(_ => throw new IOException(),
                (_, _) => Task.FromResult<IWhisperEngine>(new FakeWhisper((samples, lang) => {
                    LiveWorkerProtocol.EncodePiece(lang, "", samples);
                    Check("Whisper receives consecutive original samples", sent + samples.Length <= original.Length && samples.AsSpan().SequenceEqual(original.AsSpan(sent, samples.Length)));
                    sent += samples.Length;
                    return ++calls % 2 == 1 ? "First." : "Next.";
                })), "X64");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hold = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            ParakeetPieces? job = null;
            if (seconds == 152) {
                job = new ParakeetPieces((_, _, _) => { primary++; started.SetResult(); return hold.Task; }, default);
                for (int i = 0; i < seconds; i++) {
                    job.Append(new short[16000]);
                    if (i == 30) await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                }
                hold.SetResult("Discard.");
            }
            var result = await manager.TranscribeAsync(original, prefs, default, job);
            Check($"Whisper fallback {seconds}s uses real frames and returns one ordered result",
                result.FellBack && sent == original.Length && (seconds == 30 ? calls == 1 : calls > 1) &&
                (seconds != 152 || (primary == 1 && job!.Cuts == 5)) &&
                result.RecognitionMs == 88 * calls &&
                result.Text == string.Join(" ", Enumerable.Range(0, calls).Select(i => i % 2 == 0 ? "First." : "Next.")));
        }
        foreach (int failures in new[] { 0, 1, 2 }) {
            int starts = 0, requests = 0, fallbackSamples = 0;
            var counts = new List<int>();
            using var manager = new LinuxSpeechManager(_ => {
                starts++;
                return Task.FromResult<IParakeetEngine>(new FakeParakeet(samples => {
                    if (++requests <= failures) throw new IOException();
                    counts.Add(samples.Length);
                    return "Sample.";
                }));
            }, (_, _) => Task.FromResult<IWhisperEngine>(new FakeWhisper((audio, _) => {
                fallbackSamples += audio.Length;
                LiveWorkerProtocol.EncodePiece("en", "", audio);
                return "Fallback.";
            })), "X64");
            var job = manager.BeginPieces(prefs, default)!;
            var audio = new float[65 * 16000];
            for (int i = 0; i < 65; i++) job.Append(new short[16000]);
            var result = await manager.TranscribeAsync(audio, prefs, default, job);
            Check("pieces retry with a fresh worker then route once to whole Whisper",
                failures == 2 ? result.FellBack && requests == 2 && fallbackSamples == audio.Length :
                !result.FellBack && starts == failures + 1 && counts.Count == 3 && counts.Sum() == audio.Length);
        }
    }

    static async Task TestSpeechManagerFallbackAndPrivacyAsync()
    {
        string tempState = Path.Combine(Path.GetTempPath(), $"pflow-speech-test-{Guid.NewGuid():N}");
        LinuxPaths.EnsurePrivateDirectory(tempState);
        try {
            var diag = new DiagnosticRecorder();
            var log = TroubleshootingLog.Start(tempState, on: true, diag, clearAgainAfter: TimeSpan.FromMilliseconds(20));
            var prefs = new Preferences {
                SpeechListener = SpeechListeners.Parakeet,
                Language = "en",
                Cleanup = true,
                Paragraphs = true,
                DictionaryReplacements = [
                    new DictionaryEntry { Heard = "wicks", Replacement = "Wix" },
                    new DictionaryEntry { Heard = "pflow", Replacement = "pFlow" }
                ]
            };

            // 1. Parakeet default path: US English normalization, filler cleanup, dictionary (ordinary word trusted on Parakeet, non-ordinary swapped).
            int whisperStarts = 0;
            using (var mgr = new LinuxSpeechManager(
                _ => Task.FromResult<IParakeetEngine>(new FakeParakeet(_ => "Um, the colour of wicks in pflow.")),
                (_, _) => { whisperStarts++; return Task.FromResult<IWhisperEngine>(new FakeWhisper((_, _) => "unused")); },
                "X64", log)) {
                var res = await mgr.TranscribeAsync([0.1f, 0.2f], prefs, CancellationToken.None);
                Check("Parakeet runs without starting Whisper", whisperStarts == 0 && res.UsedListener == SpeechListeners.Parakeet && !res.FellBack);
                Check("Parakeet output normalizes US English, removes fillers, and trusts ordinary dictionary word",
                    res.Text == "The color of wicks in pFlow.", res.Text);
            }

            // 2. Forced Parakeet failure -> Whisper fallback keeps Parakeet selected and unloads Whisper after fallback take.
            FakeWhisper? fallbackWhisper = null;
            using (var mgr = new LinuxSpeechManager(
                _ => Task.FromException<IParakeetEngine>(new IOException("simulated-parakeet-crash")),
                (_, _) => {
                    fallbackWhisper = new FakeWhisper((_, _) => "Confidential fictional fallback zebra phrase.");
                    return Task.FromResult<IWhisperEngine>(fallbackWhisper);
                },
                "X64", log)) {
                var res = await mgr.TranscribeAsync([0.1f, 0.2f], prefs, CancellationToken.None);
                Check("forced Parakeet error falls back to Whisper and keeps Parakeet selected",
                    res.FellBack && res.UsedListener == SpeechListeners.Whisper &&
                    res.SelectedListener == SpeechListeners.Parakeet &&
                    prefs.SpeechListener == SpeechListeners.Parakeet &&
                    res.Text == "Confidential fictional fallback zebra phrase.", res.Text);
                Check("Whisper fallback worker is disposed after take to cap RAM",
                    fallbackWhisper is { DisposeCount: 1 });
            }

            // 3. Unsupported language falls back to Whisper without starting Parakeet.
            int parakeetStarts = 0;
            var jaPrefs = new Preferences { SpeechListener = SpeechListeners.Parakeet, Language = "ja" };
            using (var mgr = new LinuxSpeechManager(
                _ => { parakeetStarts++; return Task.FromResult<IParakeetEngine>(new FakeParakeet(_ => "bad")); },
                (_, _) => Task.FromResult<IWhisperEngine>(new FakeWhisper((_, lang) => $"fallback-{lang}")),
                "X64", log)) {
                var res = await mgr.TranscribeAsync([0.1f, 0.2f], jaPrefs, CancellationToken.None);
                Check("unsupported language skips Parakeet and falls back to Whisper",
                    parakeetStarts == 0 && res.FellBack && res.UsedListener == SpeechListeners.Whisper && res.Text == "fallback-ja");
            }

            // 4. Privacy: troubleshooting log must contain zero dictated words and delete files when disabled.
            string logged = string.Join('\n', log.Lines());
            Check("troubleshooting log records fallback reason with zero dictated words",
                logged.Contains("speech fallback:", StringComparison.Ordinal) &&
                !logged.Contains("zebra", StringComparison.OrdinalIgnoreCase) &&
                !logged.Contains("Confidential", StringComparison.OrdinalIgnoreCase) &&
                !logged.Contains("wicks", StringComparison.OrdinalIgnoreCase), logged);

            await log.Switch(false);
            Check("disabling troubleshooting log removes log files", !Directory.Exists(log.Folder));
        } finally {
            Directory.Delete(tempState, recursive: true);
        }
    }

    sealed record SameSoundCase(string Name, string Target, string Text);

    static async Task TestRealWorkersAndSameSoundAsync(string artifactsDir)
    {
        string modelsDir = Path.Combine(artifactsDir, "models");
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string fixturePath = Path.Combine(repoRoot, "core", "pflow", "fixtures", "same-sound.json");
        var cases = JsonSerializer.Deserialize<List<SameSoundCase>>(
            await File.ReadAllTextAsync(fixturePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        Check("loaded same-sound.json fixtures", cases.Count == 24, cases.Count.ToString());

        string wavDir = Path.Combine(Path.GetTempPath(), $"pflow-samesound-{Guid.NewGuid():N}");
        Directory.CreateDirectory(wavDir);
        try {
            // Synthesize a representative subset (6 pairs = 12 fictional clips) via espeak-ng -> 16 kHz mono WAV.
            var subset = cases.Take(12).ToList();
            var clips = new List<(SameSoundCase Case, float[] Samples)>();
            foreach (var item in subset) {
                string rawWav = Path.Combine(wavDir, item.Name + "-raw.wav");
                string wav16k = Path.Combine(wavDir, item.Name + ".wav");
                RunTool("espeak-ng", ["-v", "en-us", "-s", "145", "-w", rawWav, item.Text]);
                RunTool("ffmpeg", ["-y", "-loglevel", "error", "-i", rawWav, "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", wav16k]);
                clips.Add((item, WaveAudio.Read16kMono(wav16k)));
            }

            string logDir = Path.Combine(wavDir, "state");
            LinuxPaths.EnsurePrivateDirectory(logDir);
            var log = TroubleshootingLog.Start(logDir, on: true, new DiagnosticRecorder(), clearAgainAfter: TimeSpan.FromMilliseconds(20));

            using var parakeet = await LinuxParakeetWorker.StartAsync(artifactsDir, modelsDir, CancellationToken.None);
            Check("real pflow-parakeet starts and reports loadMs", parakeet.LoadMs > 0, parakeet.LoadMs.ToString(CultureInfo.InvariantCulture));

            int parakeetHits = 0;
            double totalParakeetMs = 0;
            foreach (var (item, samples) in clips) {
                var (text, ms) = await parakeet.TranscribeAsync(samples, CancellationToken.None);
                totalParakeetMs += ms;
                if (text.Contains(item.Target, StringComparison.OrdinalIgnoreCase)) parakeetHits++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Real Parakeet same-sound benchmark: {parakeetHits}/{clips.Count} target hits, avg {totalParakeetMs / clips.Count:F0} ms/clip (load {parakeet.LoadMs:F0} ms)"));
            Check("real Parakeet transcribes fictional same-sound clips", parakeetHits >= 8, $"{parakeetHits}/{clips.Count}");

            // Real Whisper small + live base-q5_1 worker test (also verifies ggml-wait.patch build runs cleanly).
            using var whisper = await LinuxWhisperWorker.StartAsync(artifactsDir, modelsDir, loadLiveModel: true, CancellationToken.None);
            Check("real pflow-whisper starts with live model loaded", whisper.LoadMs > 0 && whisper.LiveModelLoaded);

            var sampleClip = clips[2]; // "Turn right at the next corner."
            var (wText, wMs) = await whisper.TranscribeSamplesAsync(sampleClip.Samples, "en", "", CancellationToken.None);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Real Whisper small: {wMs:F0} ms (load {whisper.LoadMs:F0} ms) | \"{wText}\""));
            Check("real Whisper small transcribes fictional clip",
                wText.Contains("right", StringComparison.OrdinalIgnoreCase) && wText.Contains("corner", StringComparison.OrdinalIgnoreCase), wText);

            var liveReq = new LiveWindowRequest(1, 1, 0, sampleClip.Samples.Length, sampleClip.Samples);
            var liveResp = await whisper.RecognizeLiveAsync(liveReq, "en", TimeSpan.FromSeconds(30), CancellationToken.None);
            string liveText = liveResp.Segments == null ? "" : string.Join(" ", liveResp.Segments.Select(s => s.Text.Trim())).Trim();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"Real Whisper live (ggml-base-q5_1): {liveResp.Milliseconds:F0} ms | \"{liveText}\""));
            Check("real Whisper live window succeeds", liveResp.Error == null && !string.IsNullOrWhiteSpace(liveText), liveResp.Error ?? liveText);

            // End-to-end LinuxSpeechManager forced fallback with real Whisper small.
            var prefs = new Preferences { SpeechListener = SpeechListeners.Parakeet, Language = "en" };
            using var fallbackMgr = new LinuxSpeechManager(
                _ => Task.FromException<IParakeetEngine>(new IOException("forced-integration-fallback")),
                (loadLive, ct) => LinuxWhisperWorker.StartAsync(artifactsDir, modelsDir, loadLive, ct)
                    .ContinueWith<IWhisperEngine>(t => t.GetAwaiter().GetResult(), TaskContinuationOptions.ExecuteSynchronously),
                "X64", log);
            var fb = await fallbackMgr.TranscribeAsync(sampleClip.Samples, prefs, CancellationToken.None);
            Check("real forced Parakeet -> Whisper fallback produces complete take keeping Parakeet selected",
                fb.FellBack && fb.UsedListener == SpeechListeners.Whisper && prefs.SpeechListener == SpeechListeners.Parakeet &&
                fb.Text.Contains("corner", StringComparison.OrdinalIgnoreCase), fb.Text);
            string logJoined = string.Join('\n', log.Lines());
            Check("real integration troubleshooting log contains zero dictated words",
                !logJoined.Contains("corner", StringComparison.OrdinalIgnoreCase));
        } finally {
            Directory.Delete(wavDir, recursive: true);
        }
    }

    static void RunTool(string fileName, string[] arguments)
    {
        var info = new ProcessStartInfo(fileName) { UseShellExecute = false, RedirectStandardError = true };
        foreach (string arg in arguments) info.ArgumentList.Add(arg);
        using var proc = Process.Start(info) ?? throw new IOException($"Could not start {fileName}");
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new IOException($"{fileName} exited with {proc.ExitCode}: {proc.StandardError.ReadToEnd()}");
    }
}
