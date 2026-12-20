using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;
using PFlow.Linux.Platform;

namespace PFlow.Linux.Input;

internal interface IClassicKeyWatcher : IDisposable
{
    bool Exited { get; }
}

// A separate user unit holds the read end. Even SIGKILL of the entire app
// unit closes the only writer. The watcher receives no keyboard input.
internal sealed class ClassicKeyWatcher(Process process) : IClassicKeyWatcher
{
    internal const string Mode = "--watch-classic-key";
    internal const string Refusal = "eval is only supported with the lua config manager";

    public bool Exited => process.HasExited;
    internal static IClassicKeyWatcher? Start(string owner, uint code)
    {
        var info = new ProcessStartInfo("systemd-run") {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { "--user", "--pipe", "--wait", "--quiet", "--collect",
                "--setenv=HYPRLAND_INSTANCE_SIGNATURE", Environment.ProcessPath!, Mode, owner, code.ToString() }
        };
        try {
            if (Process.Start(info) is not { } child) return null;
            var watcher = new ClassicKeyWatcher(child);
            try {
                if (child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))
                    .GetAwaiter().GetResult() == "ready") return watcher;
            } catch (Exception e) when (e is TimeoutException or IOException) { }
            watcher.Dispose();
        } catch (System.ComponentModel.Win32Exception) { }
        return null;
    }

    public void Dispose()
    {
        process.StandardInput.Close();
        process.WaitForExit(1000);
        process.Dispose();
    }

    internal static int Watch(string owner, string key)
    {
        if (!owner.StartsWith("_pflow_", StringComparison.Ordinal) ||
            !Guid.TryParseExact(owner[7..], "N", out _) || !uint.TryParse(key, out uint code) ||
            !LinuxActivationKeys.IsAllowedEvdev(code) ||
            DesktopKeyReservation.Create(LinuxSessionKind.HyprlandWlroots) is not { } desktop) return 1;
        Console.WriteLine("ready");
        Console.ReadLine();
        for (int attempt = 0; attempt < 3; ++attempt) {
            try {
                desktop.RemoveClassic(owner, code);
                return 0;
            } catch (Exception e) when (e is IOException or SocketException or JsonException or
                InvalidOperationException or KeyNotFoundException or FormatException) {
                Thread.Sleep(100);
            }
        }
        return 1;
    }
}
