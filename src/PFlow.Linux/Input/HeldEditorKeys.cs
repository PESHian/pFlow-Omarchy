using System.Net.Sockets;
using System.Text.Json;
using PFlow.Core;

namespace PFlow.Linux.Input;

// Per physical hold. A shortcut may have sent a message even if focus stayed put.
// Only matching positive receipts authorize delivery after an editor key.
internal sealed class HeldEditorKeys
{
    readonly List<string> presses = [];
    readonly List<string> consumed = [];
    internal void Press(string key) { lock (presses) presses.Add(key); }
    internal void Confirm(string key) { lock (presses) consumed.Add(key); }
    internal bool Safe(string? plain)
    {
        lock (presses) {
            if (presses.Count == 0) return true;
            if (plain != null) return consumed.Count == 0 && presses.Count == 1 && presses[0] == plain;
            return presses.SequenceEqual(consumed);
        }
    }
}

internal sealed partial class DesktopKeyReservation
{
    static readonly (int Code, string Name, string Symbol)[] Editors = [
        (36, "editor_return", "Return"), (104, "editor_keypad", "KP_Enter"),
        (50, "editor_left", "Shift_L"), (62, "editor_right", "Shift_R")
    ];

    internal async Task ProtectAsync(uint code, HeldEditorKeys receipt, CancellationToken stop)
    {
        if (eventsPath == null || code is not (97 or 100 or 126)) return;
        string tag = owner;
        string token = tag + "_" + Guid.NewGuid().ToString("N");
        bool legacy = false;
        bool installed = false;
        try {
            await Task.Delay(Trigger.DoubleTapMs + 1, stop);
            if (requested != code || owner != tag) return;
            legacy = classic != null;
            using var events = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await events.ConnectAsync(new UnixDomainSocketEndPoint(eventsPath), stop);
            using var reader = new StreamReader(new NetworkStream(events));
            using var list = JsonDocument.Parse(query("j/binds"));
            string mod = Modifier(code);
            var free = Editors.Where(e => !list.RootElement.EnumerateArray().Any(b =>
                b.GetProperty("modmask").GetInt32() == (Mask(code) | (!legacy && IsShift(e.Code) ? 1 : 0)) &&
                (b.GetProperty("keycode").GetInt32() == e.Code ||
                 string.Equals(b.GetProperty("key").GetString(), e.Symbol, StringComparison.OrdinalIgnoreCase)))).ToArray();
            if (free.Length == 0 || stop.IsCancellationRequested || owner != tag ||
                (legacy && classic is not { Exited: false })) return;
            installed = true;
            if (legacy) {
                query("[[BATCH]]" + string.Join(";", free.Select(e =>
                    $"keyword bindd {mod},code:{e.Code},{token},event,{token}_{e.Name}")));
            } else {
                string binds = string.Join(" ", free.Select(e =>
                    $"table.insert(b.held,hl.bind('{LuaChord(mod, e.Code)}',function() hl.dispatch(hl.dsp.event('{token}_{e.Name}')) end,{{description='{token}'}}))"));
                query($"/repl local b={tag} if b then b.clearHeld() b.id='{token}' {binds} end");
            }
            while (await reader.ReadLineAsync(stop) is { } line) {
                foreach (var key in free)
                    if (line == "custom>>" + token + "_" + key.Name) receipt.Confirm(key.Name);
            }
        } catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or JsonException or InvalidOperationException or KeyNotFoundException) {
            // No receipt means Copy.
        } finally {
            if (installed) {
                try {
                    if (legacy) RemoveHeld(token, code);
                    else query($"/repl local b={tag} if b and b.id=='{token}' then b.clearHeld() end");
                } catch (Exception e) when (e is IOException or SocketException or JsonException or InvalidOperationException or KeyNotFoundException) { }
            }
        }
    }

    static bool IsShift(int code) => code is 50 or 62;

    // Lua matches the new Shift bit. The classic manager matches the prior mask.
    internal static string LuaChord(string modifier, int code) =>
        modifier + (IsShift(code) ? " + SHIFT" : "") + " + code:" + code;

    static int Mask(uint code) => code switch { 97 => 4, 100 => 8, _ => 64 };
    static string Modifier(uint code) => code switch { 97 => "CTRL", 100 => "ALT", _ => "SUPER" };

    void RemoveHeld(string prefix, uint code)
    {
        using var list = JsonDocument.Parse(query("j/binds"));
        foreach (var key in Editors) {
            var matches = list.RootElement.EnumerateArray().Where(b =>
                b.GetProperty("keycode").GetInt32() == key.Code && b.GetProperty("modmask").GetInt32() == Mask(code)).ToArray();
            if (matches.Length == 1 && matches[0].GetProperty("description").GetString() is string description &&
                (description == prefix || description.StartsWith(prefix + "_", StringComparison.Ordinal)))
                query($"/keyword unbind {Modifier(code)},code:{key.Code}");
        }
    }
}
