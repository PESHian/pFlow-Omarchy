using System.Text.Json;
using PFlow.Core;
using PFlow.Linux.Insertion;

namespace PFlow.Linux.Input;

/// Persists Linux Preferences and History through PFlow.Core.StateStore while preserving Linux activation keys
/// (rightControl, rightSuper, linux:evdev:...) until Seam #1 (IKeyCatalog) lands in PFlow.Core.
public static class LinuxSettingsStore
{
    public static StateStore Open(string configDirectory, bool hasAltGr = false) =>
        Open(configDirectory, hasAltGr, null);

    internal static StateStore Open(string configDirectory, bool hasAltGr, LinuxReports? reports)
    {
        string settingsPath = Path.Combine(configDirectory, "settings.json");
        string? rawKey = null;
        bool fresh = !File.Exists(settingsPath);
        bool settingsFileValid = fresh;
        if (File.Exists(settingsPath)) {
            try {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                settingsFileValid = true;
                if (doc.RootElement.TryGetProperty("activationKey", out var prop) && prop.ValueKind == JsonValueKind.String) {
                    rawKey = prop.GetString();
                }
            } catch (JsonException) {
                // Let StateStore surface its own corrupt-file error without masking it.
            }
        }

        var store = new StateStore(configDirectory);
        string resolved = LinuxActivationKeys.Resolve(rawKey, hasAltGr).Id;
        store.Preferences.ActivationKey = resolved;
        if (rawKey != null && rawKey != resolved && LinuxActivationKeys.MovedNote(rawKey, hasAltGr) != null) {
            store.Preferences.MovedActivationKey = rawKey;
        }
        bool save = TemplateAvailability.ClearUnavailableSaved(store.Preferences,
            reports?.Availability(store.Preferences) ?? default);
        if (fresh) {
            store.Preferences.SpeechListener = SpeechListeners.Base;
            save = true;
            try { File.WriteAllText(Path.Combine(configDirectory, "offer-listeners"), ""); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        // Linux and Windows have separate profiles but share the one-time migration marker.
        if (!store.Preferences.WindowsLiveWordsMigrated) {
            if (store.LoadedLiveTextOff) store.Preferences.LiveTextMode = LiveTextModes.Show;
            store.Preferences.WindowsLiveWordsMigrated = true;
            save = true;
        }
        if (save && settingsFileValid) {
            SavePreferences(store, hasAltGr);
        }
        return store;
    }

    public static void SavePreferences(StateStore store, bool hasAltGr = false)
    {
        string key = LinuxActivationKeys.Resolve(store.Preferences.ActivationKey, hasAltGr).Id;
        store.Preferences.Validate();
        store.Preferences.ActivationKey = key;
        store.Write("settings.json", store.Preferences);
    }
}

/// Connects an activation key source (pflow-keyd or GlobalShortcuts portal) to PFlow.Core.Trigger.
/// Escape is never wired to cancel dictation.
public sealed class LinuxKeyTrigger : IDisposable
{
    readonly IActivationKeySource source;
    readonly Trigger trigger = new();
    readonly object sync = new();
    long actionTimeMs;
    long actionSeenMs;
    internal DesktopKeyReservation? Desktop { get; set; }
    internal event Action<string>? HeldEditor;
    CancellationTokenSource? protection;
    internal void Protect(HeldEditorKeys keys)
    {
        if (Desktop == null || source is not KeydClient client) return;
        protection = new();
        _ = Desktop.ProtectAsync(client.ArmedKey, keys, protection.Token);
    }

    void EndProtection()
    {
        var old = Interlocked.Exchange(ref protection, null);
        old?.Cancel();
        old?.Dispose();
    }

    void OnEditor(string key, long time)
    {
        lock (sync) {
            if (!trigger.Down || trigger.Chord) return;
            if (!trigger.Continuous && trigger.Recording) {
                HeldEditor?.Invoke(key);
                return;
            }
        }
        OnChordAborted(time);
    }

    bool triggerKeyHeld;
    bool disposed;

    public bool Recording { get { lock (sync) return trigger.Recording; } }
    public bool Continuous { get { lock (sync) return trigger.Continuous; } }
    public bool IsTriggerKeyHeld { get { lock (sync) return triggerKeyHeld; } }
    public long ActionTimeMs { get { lock (sync) return actionTimeMs; } }
    public long ActionSeenMs { get { lock (sync) return actionSeenMs; } }

    public event Action<TriggerAction>? ActionTriggered;

    public LinuxKeyTrigger(IActivationKeySource source)
    {
        this.source = source;
        if (source is KeydClient client) client.EditorKey += OnEditor;
        source.KeyDown += OnKeyDown;
        source.KeyUp += OnKeyUp;
        source.ChordAborted += OnChordAborted;
    }

    public Task StartAsync(Preferences preferences, bool hasAltGr, CancellationToken cancel)
    {
        var key = LinuxActivationKeys.Resolve(preferences.ActivationKey, hasAltGr);
        return source.StartAsync(key.EvdevCode, hasAltGr, cancel);
    }

    public async Task<bool> ApplyKeyAsync(StateStore? store, Preferences preferences, LinuxActivationKey key, bool hasAltGr, CancellationToken cancel)
    {
        if (LinuxActivationKeys.Refusal(key.EvdevCode, hasAltGr) != null) return false;
        bool ok = await source.SetKeyAsync(key.EvdevCode, hasAltGr, cancel);
        if (!ok) return false;

        preferences.ActivationKey = key.Id;
        preferences.MovedActivationKey = null;
        if (store != null) {
            store.Preferences.ActivationKey = key.Id;
            store.Preferences.MovedActivationKey = null;
            LinuxSettingsStore.SavePreferences(store, hasAltGr);
        }
        lock (sync) trigger.Reset();
        return true;
    }

    public async Task<LearnKeyResult> LearnAndSaveAsync(StateStore? store, Preferences preferences, bool hasAltGr, CancellationToken cancel)
    {
        var result = await source.LearnOneKeyAsync(hasAltGr, cancel);
        if (result.Status != LearnKeyStatus.Learned || result.Key == null) return result;

        bool applied = await ApplyKeyAsync(store, preferences, result.Key, hasAltGr, cancel);
        if (!applied) {
            return new LearnKeyResult(LearnKeyStatus.Refused, Message: "Key helper refused that key.");
        }
        return result;
    }

    public Task CancelLearnAsync(CancellationToken cancel) => source.CancelLearnAsync(cancel);

    public void Reset()
    {
        EndProtection();
        lock (sync) {
            // Never mark triggerKeyHeld false here: physical key-up is the only thing that releases it.
            trigger.Reset();
        }
    }

    void OnKeyDown(long monoMs)
    {
        TriggerAction action;
        lock (sync) {
            triggerKeyHeld = true;
            actionTimeMs = monoMs;
            actionSeenMs = Environment.TickCount64;
            action = trigger.Press(monoMs);
        }
        if (action != TriggerAction.None) {
            ActionTriggered?.Invoke(action);
        }
    }

    void OnKeyUp(long monoMs)
    {
        EndProtection();
        TriggerAction action;
        lock (sync) {
            triggerKeyHeld = false;
            actionTimeMs = monoMs;
            actionSeenMs = Environment.TickCount64;
            action = trigger.Release(monoMs);
        }
        if (action != TriggerAction.None) {
            ActionTriggered?.Invoke(action);
        }
    }

    void OnChordAborted(long monoMs)
    {
        EndProtection();
        TriggerAction action;
        lock (sync) {
            // Physical activation key is still down during a chord; only OnKeyUp marks it up.
            actionTimeMs = monoMs;
            actionSeenMs = Environment.TickCount64;
            action = trigger.OtherKey();
        }
        if (action != TriggerAction.None) {
            ActionTriggered?.Invoke(action);
        }
    }

    public void Dispose()
    {
        EndProtection();
        if (disposed) return;
        disposed = true;
        if (source is KeydClient client) client.EditorKey -= OnEditor;
        source.KeyDown -= OnKeyDown;
        source.KeyUp -= OnKeyUp;
        source.ChordAborted -= OnChordAborted;
    }
}
