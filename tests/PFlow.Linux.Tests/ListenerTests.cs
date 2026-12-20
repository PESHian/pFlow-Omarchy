using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using PFlow.Core;
using PFlow.Linux.Input;
using PFlow.Linux.UI;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using PFlow.Linux.Speech;

namespace PFlow.Linux.Tests;

static partial class ConsistencyTests
{
    // Substitute a four-byte pin on a private copy. Exercise the actual pinned core
    // transfer with an in-process transport, including its writer lock and redirects.
    sealed class Reply(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(send(request));
    }

    sealed class Meter : IProgress<long>
    {
        internal long Peak;
        public void Report(long value) => Peak = Math.Max(Peak, value);
    }

    static async Task TestListenerGatesAsync(Action<string, bool, string?> check)
    {
        var keys = new MockKeySource();
        using var trigger = new LinuxKeyTrigger(keys);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coord = new LinuxInsertionCoordinator(LinuxSessionKind.HyprlandWlroots, new MutableWindowProvider(null),
            new MutableA11yProbe(TargetAccessibilitySnapshot.Unavailable("test")),
            runHistoryWrite: _ => { entered.SetResult(); return release.Task; });
        using var manager = new LinuxSpeechManager(_ => throw new IOException(),
            (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "Test.")), "X64");
        using var loop = new LinuxDictationLoop(trigger, new StreamingAudioSource(release.Task),
            (samples, prefs, ct) => manager.TranscribeAsync(samples, prefs, ct), coord,
            new Preferences { SpeechListener = "whisper" }, speech: manager);
        int swaps = 0;
        bool Swap() { swaps++; return true; }
        keys.Press(1000);
        await loop.LastWorkTask!;
        check("Real capture blocks a listener swap", !loop.WhileIdle(Swap) && swaps == 0, null);
        loop.CancelTake();
        await loop.LastWorkTask!;
        var retry = loop.Failures!;
        QueueSamples(retry);
        var work = retry.TryAsync(retry.Current!.Version);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        check("Real retry blocks a listener swap", !loop.WhileIdle(Swap) && swaps == 0, null);
        release.SetResult(false);
        await work;
        check("Listener swap opens again after retry", loop.WhileIdle(Swap) && swaps == 1, null);
    }

    static async Task TestDamagedChoiceAsync(Action<string, bool, string?> check)
    {
        var dir = Directory.CreateTempSubdirectory();
        try {
            var store = LinuxSettingsStore.Open(dir.FullName);
            var files = new ListenerFiles(Path.Combine(dir.FullName, "models"), dir.FullName, Path.Combine(dir.FullName, "shared"));
            foreach (var pack in new[] { ListenerPack.Small, ListenerPack.Base }) {
                Directory.CreateDirectory(files.Account.Folder(pack));
                foreach (var model in pack.Files) {
                    using var file = File.Create(Path.Combine(files.Account.Folder(pack), model.FileName));
                    file.SetLength(model.Bytes);
                }
            }
            bool damaged = true;
            var small = new Program.FakeWhisper((_, _) => "Example.");
            using var speech = new LinuxSpeechManager(_ => throw new IOException(), async (_, token) => {
                if (damaged) await files.WorkerRoot(ListenerPack.Small, token);
                return small;
            }, "X64", startBase: _ => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "Backup.")));
            var session = new ListenerSession(store, files, speech, action => action(), () => {}, default);
            await session.Scan();
            check("Discovery defers checking unselected Small", session.Ready(ListenerPack.Small), null);
            await session.Use(ListenerPack.Small);
            bool Invalid() => session.Damaged.Contains(ListenerPack.Small) && !session.Ready(ListenerPack.Small)
                && session.Retry == null && session.Message == "" && session.Active == ListenerPack.Base
                && session.DamageNotice(ListenerPack.Small) == "Damaged. Download again."
                && session.ChoiceLabel(ListenerPack.Small, false) == "Download again";
            check("Use exposes damaged Small with download, keeps Base", Invalid(), null);

            damaged = false;
            store.Preferences.SpeechListener = "whisper";
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session = new ListenerSession(store, files, speech, action => action(), () => {}, default, (_, _, ct) => {
                started.TrySetResult();
                return Task.Delay(Timeout.Infinite, ct);
            });
            PFlowLinuxApp.BindDamage(speech, session, action => action());
            await session.Scan();
            var pending = session.Use(ListenerPack.Parakeet);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check("Selected Small loaded before damage", session.Active == ListenerPack.Small, null);
            small.Dispose();
            damaged = true;
            ListenerPack? failed = null;
            speech.VerificationFailed += pack => failed = pack;
            var result = await speech.TranscribeAsync(new float[16000], store.Preferences, default);
            session.Completed(result);
            check("Base in use during transfer when Small fails", Invalid(), null);
            session.Stop();
            await pending;
            failed = null;
            var replay = await speech.RetryAsync(new float[16000], store.Preferences, default);
            check("Retry reports failed verification", failed == ListenerPack.Small && replay.Text == "Backup.", null);
            check("Replacement worker verification failure keeps the answer and offers download",
                Invalid() && failed == ListenerPack.Small && result.Text == "Backup." && result.UsedListener == "base", null);

            string path = Path.Combine(files.Account.Folder(ListenerPack.Small), ListenerPack.Small.Files.First().FileName);
            File.Delete(path);
            File.CreateSymbolicLink(path, path);
            bool transient = false;
            try { await files.WorkerRoot(ListenerPack.Small, default); }
            catch (IOException) { transient = true; }
            check("Inaccessible path does not prove damage", transient, null);
            File.Delete(path);
            File.WriteAllBytes(path, [1]);
            bool wrongSize = false;
            try { await files.WorkerRoot(ListenerPack.Small, default); }
            catch (InvalidDataException) { wrongSize = true; }
            check("Short file proves damage", wrongSize, null);

            store.Preferences.SpeechListener = SpeechListeners.Base;
            var startup = new ListenerSession(store, files, speech, action => action(), () => {}, default);
            await startup.Scan();
            check("Startup offers Download again for a wrong-size Small file",
                !startup.Ready(ListenerPack.Small) &&
                startup.DamageNotice(ListenerPack.Small) == "Damaged. Download again." &&
                startup.ChoiceLabel(ListenerPack.Small, false) == "Download again", null);
            File.Delete(path);
            startup = new ListenerSession(store, files, speech, action => action(), () => {}, default);
            await startup.Scan();
            check("Startup offers a first download without a damage warning for missing Small",
                !startup.Ready(ListenerPack.Small) && startup.DamageNotice(ListenerPack.Small) == null &&
                startup.ChoiceLabel(ListenerPack.Small, false) == "Download and use", null);

            foreach (Exception problem in new Exception[] { new FileNotFoundException(), new IOException(), new UnauthorizedAccessException() }) {
                using var unavailable = new LinuxSpeechManager(_ => throw problem, (_, _) => throw problem, "X64");
                int reports = 0;
                unavailable.VerificationFailed += _ => reports++;
                try { await unavailable.RetryAsync(new float[16000], store.Preferences, default); } catch { }
                check("No damage report for " + problem.GetType().Name, reports == 0, null);
            }
        } finally { dir.Delete(true); }
    }

    internal static async Task TestListenersAsync(Action<string, bool, string?> check)
    {
        await TestListenerGatesAsync(check);
        await TestStartupFailureAsync(check);
        await TestStartupChoicesAsync(check);
        await TestDamagedChoiceAsync(check);
        string root = Directory.CreateTempSubdirectory().FullName;
        try {
            using (var hooks = System.Diagnostics.Process.Start("bash", [Path.Combine(AppContext.BaseDirectory, "listener-package.sh")])) {
                await hooks!.WaitForExitAsync();
                check("Base-only stage and both verified upgrade hooks", hooks.ExitCode == 0, null);
            }
            var store = LinuxSettingsStore.Open(Path.Combine(root, "config"));
            var files = new ListenerFiles(Path.Combine(root, "models"), Path.Combine(root, "user"), Path.Combine(root, "shared"));
            int saves = 0, requests = 0, baseStarts = 0, smallStarts = 0;
            bool busy = false, refuse = false, failSmall = false;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var manager = new LinuxSpeechManager(
                _ => throw new IOException(),
                (_, _) => { smallStarts++; return Task.FromResult<IWhisperEngine>(
                    new Program.FakeWhisper((_, _) => failSmall ? throw new IOException() : "Test.")); }, "X64",
                startBase: _ => { baseStarts++; return Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "Test.")); });
            var session = new ListenerSession(store, files, manager, action => !busy && action(), () => {
                if (refuse) throw new UnauthorizedAccessException();
                saves++;
                LinuxSettingsStore.SavePreferences(store);
            }, default, async (_, _, ct) => {
                requests++; entered.TrySetResult();
                await finish.Task.WaitAsync(ct);
            });
            var prefs = store.Preferences;
            check("Fresh profiles use Base and offer only on first Settings open",
                prefs.SpeechListener == "base" && !session.Offer, null);
            session.Open();
            bool first = session.Offer;
            session.Offer = false; session.Open();
            check("Listener offer consumed once", first && !session.Offer, null);
            await session.Scan();
            check("No implicit listener transfer", requests == 0 && session.Active == null, null);
            var result = await manager.TranscribeAsync(new float[5000], prefs, default);
            check("Base final never loads Small", baseStarts == 1 && smallStarts == 0 && result.UsedListener == "base", null);
            prefs.SpeechListener = "parakeet";
            failSmall = true;
            var attempts = new FinalAttempts();
            try { result = await manager.FinishAsync(new float[5000], prefs, default, null, attempts); }
            catch (IOException) { check("Base fallback unavailable", false, null); return; }
            check("Parakeet and Small errors reach Base once", attempts.Answered && smallStarts == 1 &&
                baseStarts == 2 && result.UsedListener == "base" && result.FellBack && prefs.SpeechListener == "parakeet", null);
            failSmall = false;
            prefs.SpeechListener = "base";
            var choice = session.Use(ListenerPack.Small);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            session.Stop();
            if (await Task.WhenAny(choice, Task.Delay(3000)) != choice) {
                check("Stop interrupts transfer", false, null);
                finish.SetResult();
                await choice;
                return;
            }
            await choice;
            check("Stop cancels without switching", saves == 0 && session.Message == "Download paused.", null);
            busy = true;
            finish.SetResult();
            choice = session.Use(ListenerPack.Small);
            for (int i = 0; i < 100 && !session.Message.StartsWith("Finishing"); i++) await Task.Delay(10);
            bool deferred = !choice.IsCompleted && saves == 0 && manager.ActiveId == null;
            busy = false;
            await choice.WaitAsync(TimeSpan.FromSeconds(3));
            check("Switch deferred until idle then saved once", deferred && saves == 1 && manager.ActiveId == "whisper" &&
                LinuxSettingsStore.Open(store.DirectoryPath).Preferences.SpeechListener == "whisper", null);
            failSmall = true;
            result = await manager.TranscribeAsync(new float[5000], prefs, default);
            session.Completed(result);
            check("Failed Small moves to Base without changing saved choice", session.Active == ListenerPack.Base &&
                prefs.SpeechListener == "whisper" && manager.ActiveId == "base", null);
            failSmall = false;
            var replacement = ListenerPack.Small with { };
            var prepared = new Program.FakeParakeet(_ => "Test.");
            // Exercise a different ready candidate and a rejected save.
            using var other = new LinuxSpeechManager(
                _ => Task.FromResult<IParakeetEngine>(prepared),
                (_, _) => Task.FromResult<IWhisperEngine>(new Program.FakeWhisper((_, _) => "Test.")), "X64");
            var switching = new ListenerSession(store, files, other, action => action(), () => {
                if (refuse) throw new UnauthorizedAccessException();
            }, default, (_, _, _) => Task.CompletedTask);
            await switching.Use(ListenerPack.Small);
            refuse = true; await switching.Use(ListenerPack.Parakeet);
            check("Rejected save disposes the prepared worker", prepared.Exited, null);
            check("Rejected save retains preference and running worker", switching.Message.StartsWith("Couldn’t save choice.") &&
                prefs.SpeechListener == "whisper" && other.ActiveId == "whisper", null);

            var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stale = new ListenerSession(store, files, other, action => action(), () => saves++, default,
                (_, _, _) => delayed.Task);
            var intent = stale.Use(ListenerPack.Parakeet);
            prefs.Language = "ja"; await stale.LanguageChanged();
            prefs.Language = "en"; await stale.LanguageChanged();
            delayed.SetResult(); await intent;
            check("Language change and back invalidates pending choice", saves == 1 && other.ActiveId == "whisper", null);

            byte[] bytes = [10,20,30,40];
            string hash = Convert.ToHexString(SHA256.HashData(bytes));
            typeof(ListenerPack).GetProperty("Files")!.SetValue(replacement, new SpeechModel[] { new("test", "test.bin", hash, 4) });
            var account = files.Account;
            string dir = account.Folder(replacement);
            string pending = dir + ".partial";
            string target = Path.Combine(dir, "test.bin");
            string partial = Path.Combine(pending, "test.bin");
            var meter = new Meter();
            async Task Run(Func<HttpRequestMessage, HttpResponseMessage> reply)
            {
                using var handler = new Reply(reply);
                var method = typeof(ListenerStore).GetMethod("Download", BindingFlags.NonPublic | BindingFlags.Instance)!;
                await (Task)method.Invoke(account, [replacement, meter, CancellationToken.None, handler])!;
            }
            static HttpResponseMessage Range(long from)
            {
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([30,40]) };
                response.Content.Headers.ContentRange = new(from, 3, 4);
                return response;
            }
            try { await Run(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent([10,20]) }); }
            catch (EndOfStreamException) { }
            check("Interrupted listener remains private and resumable", account.Partial(replacement) == 2 && !File.Exists(target) &&
                File.GetUnixFileMode(partial) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), null);
            bool rejected = false;
            try { await Run(_ => Range(1)); } catch (InvalidDataException) { rejected = true; }
            check("Wrong listener range refused", rejected && !File.Exists(target), null);
            if (!rejected) return;
            int hops = 0;
            try { await Run(_ => { hops++; return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("http://example.invalid/") } }; }); }
            catch (HttpRequestException) { }
            check("HTTP downgrade never followed", hops == 1, null);
            hops = 0;
            try { await Run(_ => { hops++; return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.invalid/") } }; }); }
            catch (HttpRequestException) { }
            check("Five redirects maximum", hops == 6, null);
            int sent = 0;
            using (File.Open(Path.Combine(Path.GetDirectoryName(dir)!, ".writer"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None)) {
                try { await Run(_ => { sent++; return Range(2); }); } catch (IOException) { }
            }
            check("Second writer stops before network", sent == 0, null);
            if (sent != 0) return;
            bool resumed = false;
            await Run(request => { resumed = request.Headers.Range?.Ranges.Single().From == 2; return Range(2); });
            check("Listener resumes and publishes exactly", resumed && File.ReadAllBytes(target).SequenceEqual(bytes) &&
                !Directory.Exists(pending) && await files.Find(replacement, default) == dir, null);
            using (await LinuxParakeetRuntime.VerifyAndLeaseAsync(target, 4, hash, "test", default)) { }
            int reads = 0;
            using (await LinuxParakeetRuntime.VerifyAndLeaseAsync(target, 4, hash, "test", default, () => reads++)) { }
            check("Unchanged lease avoids second hash", reads == 0, null);
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddDays(-1));
            using (await LinuxParakeetRuntime.VerifyAndLeaseAsync(target, 4, hash, "test", default, () => reads++)) { }
            check("Changed timestamp rechecks hash", reads == 1, null);
            int missingStampReads = 0;
            for (int i = 0; i < 2; i++) {
                using var lease = await LinuxParakeetRuntime.VerifyAndLeaseAsync(target, 4, hash, "test", default,
                    () => missingStampReads++, _ => null);
            }
            check("Refused statx never reuses a missing stamp", missingStampReads == 2, null);
            bool changed = false;
            try {
                using var lease = await LinuxParakeetRuntime.VerifyAndLeaseAsync(target, 4, hash, "test", default,
                    () => File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddDays(-2)));
            } catch (IOException) { changed = true; }
            check("Reject a change during verification", changed, null);
            var stamp = File.GetLastWriteTimeUtc(target);
            File.WriteAllBytes(target, [1,2,3,4]); File.SetLastWriteTimeUtc(target, stamp);
            rejected = false;
            try { using var lease = await LinuxParakeetRuntime.VerifyAndLeaseAsync(target, 4, hash, "test", default); }
            catch (InvalidDataException) { rejected = true; }
            check("Same-size same-time damage cannot pass worker lease", rejected, null);
            string shared = new ListenerStore(Path.Combine(root, "shared"), "").Folder(replacement);
            Directory.CreateDirectory(shared); File.WriteAllBytes(Path.Combine(shared, "test.bin"), bytes);
            check("Damaged private file falls back to shared", await files.Find(replacement, default) == shared, null);
            File.Delete(target);
            Directory.Delete(dir);
            Directory.CreateSymbolicLink(dir, shared);
            check("Linked private folder never preferred", await files.Find(replacement, default) == shared, null);
            Directory.Delete(dir);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(target, bytes);
            check("Private verified listener preferred", await files.Find(replacement, default) == dir, null);
            File.Delete(target);
            rejected = false;
            try { await Run(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent([4,3,2,1]) }); }
            catch (InvalidDataException) { rejected = true; }
            check("Damaged transfer discarded", rejected && !File.Exists(target) && !File.Exists(partial), null);
            Directory.CreateDirectory(pending);
            File.WriteAllBytes(partial, [1,2,3,4]);
            int fetched = 0;
            await Run(_ => { fetched++; return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }; });
            check("Wrong full partial rehashed before publish", fetched == 1 && File.ReadAllBytes(target).SequenceEqual(bytes), null);
            File.Delete(target);
            Directory.CreateDirectory(pending); File.WriteAllBytes(partial, [1,2]);
            try { await Run(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }); }
            catch (IOException) { check("200 restart failed", false, null); return; }
            check("200 after Range starts from zero", File.ReadAllBytes(target).SequenceEqual(bytes), null);
            File.Delete(target);
            rejected = false;
            try { await Run(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent([10,20,30,40,50]) }); }
            catch (InvalidDataException) { rejected = true; }
            check("Oversized listener is never published", rejected && meter.Peak <= 4 && !File.Exists(target) && !File.Exists(partial), null);
        } finally { Directory.Delete(root, true); }
    }
}
