using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Input;

// hyprctl's runtime interface. Only the compositor consumes the selected key.
// Sway cannot enumerate runtime bindings or remove one by its owner.
internal sealed partial class DesktopKeyReservation(Func<string, string> query, string? eventsPath = null,
    Func<string, uint, IClassicKeyWatcher?>? startWatcher = null)
{
    internal const string AltWarning = "Right Alt can open an app menu when you let go. Try Right Ctrl instead.";
    IClassicKeyWatcher? classic;
    uint retryKey;
    string owner = "_pflow_" + Guid.NewGuid().ToString("N");
    uint requested;
    uint refused;

    internal static string Status(string status, string key, bool enabled, bool unavailable) =>
        enabled && key == "rightAlt" && unavailable ? status + "\n" + AltWarning : status;

    internal static DesktopKeyReservation? Create(LinuxSessionKind session)
    {
        string? instance = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        string? dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (session != LinuxSessionKind.HyprlandWlroots || string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(instance))
            return null;
        string path = Path.Combine(dir, "hypr", instance, ".socket.sock");
        return new(command => {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) {
                SendTimeout = 250, ReceiveTimeout = 250
            };
            socket.Connect(new UnixDomainSocketEndPoint(path));
            using var stream = new NetworkStream(socket);
            stream.Write(Encoding.UTF8.GetBytes(command));
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Trim();
        }, Path.Combine(dir, "hypr", instance, ".socket2.sock"));
    }

    internal async Task RunAsync(Func<uint> selected, Action<bool> changed, CancellationToken stop)
    {
        bool unavailable = false;
        try {
            while (!stop.IsCancellationRequested) {
                uint code = selected();
                bool next = AltUnavailable(code, () => !stop.IsCancellationRequested && selected() == code);
                if (unavailable != next) changed(unavailable = next);
                if (refused != 0) await WaitForReloadAsync(selected, stop);
                else await Task.Delay(400, stop);
            }
        } catch (OperationCanceledException) when (stop.IsCancellationRequested) {
        } finally { Reconcile(0); }
    }

    internal bool AltUnavailable(uint code, Func<bool>? current = null) =>
        Reconcile(code, current) == 0 && code == LinuxActivationKeys.KeyRightAlt;

    async Task WaitForReloadAsync(Func<uint> selected, CancellationToken stop)
    {
        using var events = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        StreamReader? reader = null;
        try {
            if (eventsPath != null) {
                events.Connect(new UnixDomainSocketEndPoint(eventsPath));
                reader = new StreamReader(new NetworkStream(events));
            }
        } catch (Exception e) when (e is SocketException or ArgumentException) { }
        using (reader) {
            Task<string?>? line = reader?.ReadLineAsync();
            while (selected() == refused) {
                stop.ThrowIfCancellationRequested();
                if (line == null) { await Task.Delay(400, stop); continue; }
                if (await Task.WhenAny(line, Task.Delay(400, stop)) != line) continue;
                string? value;
                try { value = await line; }
                catch (IOException) { value = null; }
                if (value == null) { line = null; continue; }
                if (Reloaded(value)) return;
                line = reader!.ReadLineAsync();
            }
        }
    }

    internal bool Reloaded(string line)
    {
        if (!line.StartsWith("configreloaded>>", StringComparison.Ordinal)) return false;
        refused = 0;
        return true;
    }

    internal uint Reconcile(uint code, Func<bool>? current = null)
    {
        try {
            if (refused != 0 && refused == code) return 0;
            refused = 0;
            if (retryKey != code) retryKey = 0;
            if (classic is { Exited: true }) {
                RemoveClassic(owner, requested);
                if (requested == code) retryKey = code;
                Release();
            }
            if (requested != 0 && requested != code) Release();
            if (!LinuxActivationKeys.IsAllowedEvdev(code)) return 0;
            if (!Available(code, out int own)) {
                Release();
                return 0;
            }
            if (own == 2 && requested == code && (classic != null ||
                query($"/repl if {owner} then {owner}.fresh=true return 1 end") == "1")) return code;
            Release();
            owner = "_pflow_" + Guid.NewGuid().ToString("N");
            requested = code;
            // Lua timers expire the two handles if the app dies. Classic uses
            // a separate watcher and checks ownership before unbinding by chord.
            string key = Key(code).Modifier + "code:" + (code + 8).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string install = $$"""
                /repl local b={}
                b.held={}
                function b.clearHeld()
                  for _,h in ipairs(b.held) do h:remove() end
                  b.held={}
                end
                function b.drop()
                  b.clearHeld()
                  if b.down then b.down:remove() end
                  if b.up then b.up:remove() end
                  {{owner}}=nil
                end
                local function expire()
                  if {{owner}}~=b then return end
                  if not b.fresh then b.drop() return end
                  b.fresh=false
                  hl.timer(expire,{type="oneshot",timeout=750})
                end
                hl.timer(expire,{type="oneshot",timeout=750})
                {{owner}}=b
                b.down=hl.bind("{{key}}",function() end,{description="{{owner}}"})
                b.up=hl.bind("{{key}}",function() end,{description="{{owner}}",release=true})
                return 1
                """;
            string result = query(install.Replace('\n', ' '));
            if (result == "1") return code;
            if (result == ClassicKeyWatcher.Refusal) {
                var watcher = (startWatcher ?? ClassicKeyWatcher.Start)(owner, code);
                if (watcher == null) {
                    requested = 0;
                    if (retryKey == code) {
                        refused = code;
                        retryKey = 0;
                    } else retryKey = code;
                    return 0;
                }
                retryKey = 0;
                classic = watcher;
                if (current?.Invoke() == false || !Available(code, out _) || watcher.Exited) {
                    Release();
                    return 0;
                }
                // Classic matches the modifier before its own bit becomes active.
                // A custom event has no action and contains no user input.
                string chord = $",code:{code + 8},{owner},event,pflow";
                query($"[[BATCH]]keyword bindd {chord};keyword bindrd {chord}");
                if (OwnsClassic(owner, code)) return code;
            }
            refused = code;
            if (result == "unknown request") requested = 0;
            else Release();
        } catch (Exception e) when (e is IOException or SocketException or JsonException or ArgumentException
            or InvalidOperationException or KeyNotFoundException or FormatException) {
            // Only Lua expires on missed renewal. Classic needs explicit cleanup.
        }
        return 0;
    }

    void Release()
    {
        if (requested == 0) return;
        if (classic != null) {
            classic.Dispose();
            classic = null;
        } else query($"/repl if {owner} then {owner}.drop() end");
        requested = 0;
    }

    bool Available(uint code, out int own)
    {
        own = 0;
        if (code == LinuxActivationKeys.KeyRightAlt && !PlainAlt(query("j/devices"))) return false;
        using var list = JsonDocument.Parse(query("j/binds"));
        foreach (var bind in list.RootElement.EnumerateArray()) {
            if (bind.GetProperty("description").GetString() == owner) { own++; continue; }
            if (bind.GetProperty("keycode").GetInt32() == code + 8 ||
                string.Equals(bind.GetProperty("key").GetString(), Key(code).Symbol, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    bool OwnsClassic(string description, uint code)
    {
        using var list = JsonDocument.Parse(query("j/binds"));
        int edges = 0;
        foreach (var bind in list.RootElement.EnumerateArray()) {
            if (bind.GetProperty("keycode").GetInt32() != code + 8 ||
                bind.GetProperty("modmask").GetInt32() != 0) continue;
            if (bind.GetProperty("description").GetString() != description) return false;
            edges |= bind.GetProperty("release").GetBoolean() ? 2 : 1;
        }
        return edges == 3;
    }

    internal void RemoveClassic(string description, uint code)
    {
        RemoveHeld(description, code);
        if (OwnsClassic(description, code)) query($"/keyword unbind ,code:{code + 8}");
    }

    static (string Modifier, string Symbol) Key(uint code) => code switch {
        LinuxActivationKeys.KeyRightAlt => ("ALT + ", "Alt_R"),
        LinuxActivationKeys.KeyRightCtrl => ("CTRL + ", "Control_R"),
        LinuxActivationKeys.KeyRightMeta => ("SUPER + ", "Super_R"),
        _ => ("", LinuxActivationKeys.FromEvdev(code).Name)
    };

    static bool PlainAlt(string devices)
    {
        using var doc = JsonDocument.Parse(devices);
        var keyboards = doc.RootElement.GetProperty("keyboards");
        if (keyboards.GetArrayLength() == 0) return false;
        foreach (var k in keyboards.EnumerateArray()) {
            var layout = k.GetProperty("layout").GetString();
            if (string.IsNullOrEmpty(layout) || layout.Contains(',') ||
                !string.IsNullOrEmpty(k.GetProperty("variant").GetString()) ||
                XkbLayoutInspector.HasAltGrFromSpec(layout, null, k.GetProperty("options").GetString())) return false;
        }
        return true;
    }
}
