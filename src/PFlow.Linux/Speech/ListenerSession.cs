using System.Runtime.InteropServices;
using PFlow.Core;

namespace PFlow.Linux.Speech;

// App-owned, on the GTK synchronization context. Settings is only an observer.
internal sealed class ListenerSession(StateStore store, ListenerFiles files, LinuxSpeechManager speech,
    Func<Func<bool>, bool> whileIdle, Action save, CancellationToken lifetime,
    Func<ListenerPack, IProgress<long>?, CancellationToken, Task>? transferFiles = null)
{
    readonly Func<ListenerPack, IProgress<long>?, CancellationToken, Task> fetch = transferFiles ?? files.Account.Download;
    readonly HashSet<ListenerPack> ready = [];
    CancellationTokenSource? download;
    int revision;
    bool restoreAfterTransfer;
    internal event Action? Changed;
    internal event Action<long>? Progress;
    internal HashSet<ListenerPack> Damaged { get; } = [];
    internal ListenerPack? Retry { get; private set; }
    internal bool Checking { get; private set; }
    internal bool Offer { get; set; }
    internal ListenerPack? Pending { get; private set; }
    internal ListenerPack? Active { get; private set; }
    internal ListenerPack? Downloading => download == null ? null : Pending;
    internal long Received { get; private set; }
    internal string Message { get; private set; } = "";
    internal ListenerPack? MessagePack { get; private set; }
    internal string Language => store.Preferences.Language;
    internal ListenerPack Recommended => ListenerPack.Recommend(Language, RuntimeInformation.ProcessArchitecture.ToString());
    internal ListenerPack[] DisplayOrder => [Recommended, ListenerPack.Base,
        Recommended == ListenerPack.Small ? ListenerPack.Parakeet : ListenerPack.Small];
    internal bool Ready(ListenerPack pack) => ready.Contains(pack);
    internal bool Lost(ListenerPack pack) => !Ready(pack) && files.MigrationFailed(pack);
    internal string? DamageNotice(ListenerPack pack) =>
        Damaged.Contains(pack) ? "Damaged. Download again." : null;
    internal string ChoiceLabel(ListenerPack pack, bool paused) =>
        Retry == pack ? "Try again" : Ready(pack) ? "Use" :
        paused ? "Resume" : Damaged.Contains(pack) ? "Download again" :
        "Download and use";

    internal long Partial(ListenerPack pack)
    {
        try { return files.Account.Partial(pack); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    // A worker can die after selection. Its replacement must recheck the pack.
    internal void Completed(DictationResult result)
    {
        if (result.UsedListener != SpeechListeners.Base || (Active != ListenerPack.Small && Active != null) ||
            speech.ActiveId != SpeechListeners.Base) return;
        Active = ListenerPack.Base;
        Message = "";
        MessagePack = null;
        Changed?.Invoke();
    }

    // A missing optional fallback was never installed. Only invalidate
    // candidates previously discovered on this machine.
    internal async Task VerificationFailed(ListenerPack pack)
    {
        if (!ready.Remove(pack)) return;
        Damaged.Add(pack);
        if (Retry == pack) Retry = null;
        Message = "";
        MessagePack = null;
        if (Active == pack) {
            Active = null;
            if (Pending != null) restoreAfterTransfer = true;
            else await Restore();
        }
        Changed?.Invoke();
    }

    internal void Open()
    {
        var marker = Path.Combine(store.DirectoryPath, "offer-listeners");
        if (!File.Exists(marker)) return;
        try { File.Delete(marker); Offer = true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal void Stop() { revision++; download?.Cancel(); }
    internal void Delete(ListenerPack pack)
    {
        if (Pending != null || Checking) return;
        try { files.Account.DeletePartial(pack); Message = ""; MessagePack = null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Message = SaveFailure; MessagePack = pack; }
        Changed?.Invoke();
    }
    const string SaveFailure = "pFlow couldn’t save the download. Check that you can save files here and try again.";

    internal async Task Scan()
    {
        if (Checking || Pending != null) return;
        Checking = true;
        Changed?.Invoke();
        try {
            foreach (var pack in new[] { ListenerPack.Base, ListenerPack.Small, ListenerPack.Parakeet }) {
                try {
                    if (await Task.Run(() => files.Find(pack, lifetime, verify: false, reportFailure: true), lifetime) != null)
                        ready.Add(pack);
                } catch (InvalidDataException) {
                    Damaged.Add(pack);
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            await Restore();
        } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { Checking = false; Changed?.Invoke(); }
    }

    internal async Task LanguageChanged()
    {
        revision++;
        restoreAfterTransfer = Pending != null;
        Changed?.Invoke();
        await Restore();
    }

    async Task Restore()
    {
        if (Pending != null || lifetime.IsCancellationRequested) return;
        var saved = SpeechListeners.Resolve(store.Preferences.SpeechListener);
        ListenerPack[] order = saved switch {
            SpeechListeners.Parakeet when Recommended == ListenerPack.Parakeet
                => [ListenerPack.Parakeet, ListenerPack.Small, ListenerPack.Base],
            SpeechListeners.Base => [ListenerPack.Base, ListenerPack.Small],
            _ => [ListenerPack.Small, ListenerPack.Base]
        };
        ListenerPack? failed = null;
        foreach (var pack in order) {
            if (!Ready(pack)) continue;
            if (pack == Active) return;
            await Use(pack, false);
            if (Active == pack) {
                if (failed != null) {
                    Retry = failed;
                    Message = $"Couldn’t start. Still using {Active.Name}.";
                    MessagePack = failed;
                }
                return;
            }
            if (failed == null && Retry == pack) failed = pack;
        }
        if (Active == null) { Offer = false; Message = "No listener is ready. Reinstall pFlow."; MessagePack = null; }
    }

    internal async Task Use(ListenerPack pack, bool requested = true)
    {
        if (Pending != null || (requested && Checking) || lifetime.IsCancellationRequested) return;
        if (pack == ListenerPack.Parakeet && Recommended != pack) return;
        int intent = revision;
        bool saving = false, waiting = false;
        Pending = pack; Message = ""; MessagePack = null; Retry = null;
        if (requested) Offer = false;
        try {
            if (!Ready(pack)) {
                if (!requested || pack == ListenerPack.Base) return;
                using var transfer = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                download = transfer;
                Received = Partial(pack); Changed?.Invoke();
                var progress = new Progress<long>(bytes => {
                    if (download == transfer) { Received = bytes; Progress?.Invoke(bytes); }
                });
                try {
                    await Task.Run(() => fetch(pack, progress, transfer.Token));
                    ready.Add(pack);
                    Damaged.Remove(pack);
                    if (transfer.IsCancellationRequested) return;
                } catch (OperationCanceledException) when (transfer.IsCancellationRequested) { Message = "Download paused."; MessagePack = pack; return; }
                catch (InvalidDataException) { Damaged.Add(pack); Message = "Damaged. Download again."; MessagePack = pack; return; }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or EndOfStreamException) {
                    Message = ListenerStore.Stopped; MessagePack = pack; return;
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    Message = e.HResult == 28 ? "Not enough space. Free up space and try again." : SaveFailure; MessagePack = pack; return;
                } finally { download = null; }
            }
            if (intent != revision) return;
            Message = "Checking…"; MessagePack = pack; Changed?.Invoke();
            using var next = await Task.Run(() => speech.Prepare(pack, lifetime), lifetime);
            while (intent == revision && !lifetime.IsCancellationRequested) {
                if (whileIdle(() => speech.Swap(next, () => {
                    if (!requested) return;
                    string previous = store.Preferences.SpeechListener;
                    store.Preferences.SpeechListener = pack.Id;
                    saving = true;
                    try { save(); }
                    catch { store.Preferences.SpeechListener = previous; throw; }
                }))) {
                    Active = pack;
                    Message = requested ? $"You’re now using {pack.Name}." : "";
                    MessagePack = requested ? pack : null;
                    return;
                }
                if (!waiting) {
                    waiting = true;
                    Message = $"Finishing dictation. Switching to {pack.Name} next.";
                    MessagePack = pack;
                    Changed?.Invoke();
                }
                await Task.Delay(100, lifetime);
            }
        } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) {
            if (!saving && error is InvalidDataException) {
                ready.Remove(pack);
                Damaged.Add(pack);
                Retry = null;
                Message = "";
                MessagePack = null;
                return;
            }
            Retry = pack;
            MessagePack = Active == null ? null : pack;
            Message = Active == null ? "No listener is ready. Reinstall pFlow." :
                !saving
                    ? $"Couldn’t start. Still using {Active.Name}."
                    : $"Couldn’t save choice. Still using {Active.Name}.";
        } finally {
            Pending = null;
            if (restoreAfterTransfer && !lifetime.IsCancellationRequested) {
                restoreAfterTransfer = false;
                Message = "";
                MessagePack = null;
                await Restore();
            }
            Changed?.Invoke();
        }
    }
}
