using System.Net.Sockets;
using PFlow.Linux.Input;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Tests;

static class DesktopKeyTests
{
    public static void Run(Action<string, bool, string?> check)
    {
        TestClassic(check);
        foreach (var mod in new[] { "ALT", "CTRL" }) {
            check($"Lua {mod} uses the arriving Shift mask for both sides",
                DesktopKeyReservation.LuaChord(mod, 50) == mod + " + SHIFT + code:50" &&
                DesktopKeyReservation.LuaChord(mod, 62) == mod + " + SHIFT + code:62" &&
                DesktopKeyReservation.LuaChord(mod, 36) == mod + " + code:36" &&
                DesktopKeyReservation.LuaChord(mod, 104) == mod + " + code:104", null);
        }
        const string warning = "Right Alt can open an app menu when you let go. Try Right Ctrl instead.";
        foreach (var desktop in new[] { LinuxSessionKind.GnomeWayland, LinuxSessionKind.X11 }) {
            check($"{desktop} shows the Alt warning and does not bind",
                DesktopKeyReservation.Create(desktop) == null &&
                DesktopKeyReservation.Status("Ready", "rightAlt", true, true) == "Ready\n" + warning, null);
        }
        check("No Alt warning on Ctrl or a reserved Alt", DesktopKeyReservation.Status("Ready", "rightControl", true, true) == "Ready" &&
            DesktopKeyReservation.Status("Ready", "rightAlt", true, false) == "Ready", null);

        check("Disabled dictation hides even an unavailable Alt warning",
            DesktopKeyReservation.Status("Ready", "rightAlt", false, true) == "Ready", null);
        string layout = "us", other = "[]";
        var calls = new List<string>();
        var desktopKeys = new DesktopKeyReservation(command => {
            if (command == "j/binds") return other;
            if (command == "j/devices") return $$"""{"keyboards":[{"layout":"{{layout}}","variant":"","options":""}]}""";
            calls.Add(command);
            if (command.Contains("b.down=hl.bind")) {
                var owner = System.Text.RegularExpressions.Regex.Match(command, @"_pflow_[a-f0-9]{32}").Value;
                int keycode = int.Parse(System.Text.RegularExpressions.Regex.Match(command, @"code:(\d+)").Groups[1].Value);
                other = System.Text.Json.JsonSerializer.Serialize(new[] {
                    new { description = owner, keycode, key = "", release = false },
                    new { description = owner, keycode, key = "", release = true }
                });
            } else if (command.EndsWith(".drop() end")) other = "[]";
            return "1";
        });
        foreach (var code in Enumerable.Range(0, 195).Select(n => (uint)n).Where(n => LinuxActivationKeys.IsAllowedEvdev(n))) {
            calls.Clear();
            check($"Reserve only key {code} with expiry and release",
                desktopKeys.Reconcile(code) == code && calls.Last().Contains($"code:{code + 8}\"") &&
                calls.Last().Contains("release=true") && calls.Last().Contains("hl.timer(expire") &&
                calls.Last().Contains("if not b.fresh then b.drop()") &&
                calls.Last().Contains("b.down:remove()") && calls.Last().Contains("b.up:remove()") &&
                !calls.Last().Contains("hl.unbind") && (code == 59 || calls[0].Contains(".drop()")), null);
        }
        calls.Clear();
        check("Disarm removes the binding", desktopKeys.Reconcile(0) == 0 && calls.Count == 1 && calls[0].Contains(".drop()"), null);
        foreach (string altGr in new[] { "de", "us,de", "" }) {
            layout = altGr;
            calls.Clear();
            check($"AltGr or unknown layout '{layout}' does not reserve Alt", desktopKeys.Reconcile(100) == 0 && calls.Count == 0, null);
        }
        layout = "us";
        foreach (string conflict in new[] { """[{"keycode":108,"key":"","description":""}]""",
            """[{"keycode":0,"key":"Alt_R","description":"user"}]""", "not json" }) {
            other = conflict;
            calls.Clear();
            check("Keep existing keycode and symbol bindings, including unreadable lists",
                desktopKeys.Reconcile(100) == 0 && calls.Count == 0, null);
        }
        other = "[]";
        desktopKeys.Reconcile(100);
        calls.Clear();
        check("Renew the existing Alt pair for 100 ticks without releasing or reinstalling it",
            Enumerable.Range(0, 100).All(_ => !desktopKeys.AltUnavailable(100)) &&
            calls.Count == 100 && calls.All(c => c.Contains(".fresh=true") && !c.Contains(".drop()") &&
                !c.Contains("hl.bind")), null);
        calls.Clear();
        other = "[]";
        check("Desktop reload re-establishes the binding", desktopKeys.Reconcile(100) == 100 &&
            calls.Last().Contains("ALT + code:108"), null);
        other = """[{"keycode":108,"key":"","description":"another app"}]""";
        calls.Clear();
        check("A new user binding releases only our handles", desktopKeys.Reconcile(100) == 0 &&
            calls.Count == 1 && calls[0].Contains(".drop()"), null);

        int requests = 0;
        bool supported = false;
        var legacy = new DesktopKeyReservation(command => {
            requests++;
            return command switch {
                "j/devices" => """{"keyboards":[{"layout":"us","variant":"","options":""}]}""",
                "j/binds" => "[]",
                _ => supported ? "1" : "unknown request"
            };
        });
        check("No warning before the helper arms a key or while a different key is selected",
            !legacy.AltUnavailable(0) && requests == 0 && !legacy.AltUnavailable(97), null);
        check("Switching to Alt warns only after a refused installation", legacy.AltUnavailable(100), null);
        int first = requests;
        check("Unsupported Lua sends no more requests, including on unrelated desktop events",
            !legacy.Reloaded("activewindow>>") && Enumerable.Range(0, 100).All(_ => legacy.AltUnavailable(100))
                && first == requests, null);
        check("Changing the key retries a refused install", !legacy.AltUnavailable(97) && requests > first, null);
        supported = true;
        check("A desktop reload permits another attempt with the same key",
            legacy.Reloaded("configreloaded>>") && legacy.Reconcile(97) == 97, null);
        check("Switching to supported Alt does not flash a warning", !legacy.AltUnavailable(100), null);
        check("Desktop reload wakes the refused-key loop and clears its warning",
            TestReloadAsync().GetAwaiter().GetResult(), null);
    }

    sealed class ClosePipe(Action close) : IClassicKeyWatcher
    {
        public bool Exited { get; set; }
        public void Dispose() { if (!Exited) close(); }
    }

    static void TestClassic(Action<string, bool, string?> check)
    {
        string owner = "", bindings = "[]", layout = "us";
        int watches = 0, installs = 0, unbinds = 0;
        ClosePipe? watcher = null;
        bool watcherAvailable = true, collideDuringStartup = false;
        const string conflict = """[{"description":"user","keycode":108,"key":"","modmask":0,"release":false}]""";
        string Pair(string first, string second, bool up = true) => System.Text.Json.JsonSerializer.Serialize(new[] {
            new { description = first, keycode = 108, key = "", modmask = 0, release = false },
            new { description = second, keycode = 108, key = "", modmask = 0, release = up }
        });
        string Query(string command)
        {
            if (command == "j/devices") return $$"""{"keyboards":[{"layout":"{{layout}}","variant":"","options":""}]}""";
            if (command == "j/binds") return bindings;
            if (command.StartsWith("/repl ")) return "eval is only supported with the lua config manager";
            if (command.StartsWith("[[BATCH]]")) {
                installs++;
                string chord = $",code:108,{owner},event,pflow";
                if (command == $"[[BATCH]]keyword bindd {chord};keyword bindrd {chord}")
                    bindings = Pair(owner, owner);
                return "ok";
            }
            if (command.StartsWith("/keyword unbind")) {
                unbinds++;
                if (command == "/keyword unbind ,code:108") bindings = "[]";
                return "ok";
            }
            return "unknown request";
        }

        var cleanup = new DesktopKeyReservation(Query);
        var desktop = new DesktopKeyReservation(Query, startWatcher: (name, key) => {
            watches++;
            if (!watcherAvailable) return null;
            if (collideDuringStartup) bindings = conflict;
            owner = name;
            return watcher = new ClosePipe(() => cleanup.RemoveClassic(name, key));
        });
        layout = "de";
        check("Classic AltGr never starts a watcher", desktop.Reconcile(100) == 0 && watches == 0, null);
        layout = "us";
        bindings = conflict;
        check("Classic user binding wins", desktop.Reconcile(100) == 0 && watches == 0, null);
        bindings = "[]";
        watcherAvailable = false;
        check("Classic requires a watcher before binding", desktop.AltUnavailable(100) && installs == 0, null);
        check("One later retry after cold startup failure, then stop", desktop.AltUnavailable(100) &&
            desktop.AltUnavailable(100) && watches == 2 && installs == 0, null);
        desktop.Reconcile(0);
        watcherAvailable = true;
        check("A key changed during cold startup cannot be bound", desktop.Reconcile(100, () => false) == 0 && installs == 0, null);
        collideDuringStartup = true;
        check("A user binding added during watcher startup survives", desktop.AltUnavailable(100) &&
            installs == 0 && unbinds == 0 && bindings == conflict, null);
        collideDuringStartup = false;
        bindings = "[]";
        check("Classic reserves both edges once, without an Alt mask",
            Enumerable.Range(0, 100).All(_ => desktop.Reconcile(100) == 100) &&
            installs == 1 && unbinds == 0 && owner.StartsWith("_pflow_"), null);
        string old = owner;
        bindings = "[]";
        check("Classic reload replaces the vanished pair with a new owner",
            desktop.Reconcile(100) == 100 && installs == 2 && unbinds == 0 && old != owner, null);
        cleanup.RemoveClassic(old, 100);
        check("A previous watcher cannot remove a replacement", unbinds == 0, null);
        bindings = Pair(owner, "user");
        cleanup.RemoveClassic(owner, 100);
        bindings = Pair(owner, owner, false);
        cleanup.RemoveClassic(owner, 100);
        check("Only a matching press and release permit cleanup", unbinds == 0, null);
        bindings = Pair(owner, owner);
        desktop.Reconcile(0);
        check("Disarming closes the watcher and removes the owned pair", unbinds == 1 && bindings == "[]", null);
        desktop.Reconcile(100);
        old = owner;
        watcher!.Exited = true;
        check("Dead watcher releases its chord before a fresh watcher takes over",
            desktop.Reconcile(100) == 100 && unbinds == 2 && owner != old && installs == 4, null);
        watcher!.Exited = true;
        watcherAvailable = false;
        int before = watches;
        check("One failed replacement leaves Alt free and warns without looping",
            desktop.AltUnavailable(100) && desktop.AltUnavailable(100) && watches == before + 1 &&
            unbinds == 3 && bindings == "[]", null);
    }

    static async Task<bool> TestReloadAsync()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pflow-{Guid.NewGuid():N}.sock");
        using var server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        server.Bind(new UnixDomainSocketEndPoint(path));
        server.Listen(1);
        int attempts = 0;
        var desktop = new DesktopKeyReservation(command => command switch {
            "j/devices" => """{"keyboards":[{"layout":"us","variant":"","options":""}]}""",
            "j/binds" => "[]",
            _ => ++attempts == 1 ? "unknown request" : "1"
        }, path);
        var warnings = new List<bool>();
        try {
            var running = desktop.RunAsync(() => 100, value => {
                warnings.Add(value);
                if (!value) stop.Cancel();
            }, stop.Token);
            using var client = await server.AcceptAsync(stop.Token);
            using var stream = new NetworkStream(client);
            await stream.WriteAsync("activewindow>>\nconfigreloaded>>\n"u8.ToArray(), stop.Token);
            await running;
            return warnings.SequenceEqual(new[] { true, false });
        } catch (OperationCanceledException) {
            return false;
        } finally {
            stop.Cancel();
            File.Delete(path);
        }
    }
}
