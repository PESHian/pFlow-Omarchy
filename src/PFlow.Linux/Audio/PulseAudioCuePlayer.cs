using System.Diagnostics;
using System.Runtime.InteropServices;
using PFlow.Windows;

namespace PFlow.Linux.Audio;

public interface ICueSoundPlayer
{
    void Play(bool start);
}

/// Plays the shared mono 48 kHz sound pairs through PipeWire/PulseAudio.
/// Never blocks the trigger path and never throws.
public sealed class PulseAudioCuePlayer : ICueSoundPlayer
{
    const int PaStreamPlayback = 1;
    const int PaSampleS16Le = 3;

    readonly Action<string>? log;

    readonly Func<string?>? choice;

    public PulseAudioCuePlayer(Action<string>? log = null, Func<string?>? choice = null)
    {
        this.log = log;
        this.choice = choice;
    }

    public void Play(bool start)
    {
        _ = Task.Run(() => PlayBlocking(start));
    }

    internal bool PlayBlocking(bool start)
    {
        byte[] pcm;
        try { pcm = RecordingSound.Wave(choice?.Invoke(), start)[44..]; }
        catch (Exception ex) { log?.Invoke($"cue unavailable: {ex.GetType().Name}"); return false; }

        if (TryPlayLibPulse(pcm, start)) return true;
        return TryPlayPaplay(pcm, start);
    }

    bool TryPlayLibPulse(byte[] pcm, bool start)
    {
        try {
            var spec = new PaSampleSpec {
                Format = PaSampleS16Le,
                Rate = 48000,
                Channels = 1,
            };
            IntPtr handle = pa_simple_new(
                null, "pFlow", PaStreamPlayback, null,
                start ? "Start dictation" : "Stop dictation",
                ref spec, IntPtr.Zero, IntPtr.Zero, out int err);
            if (handle == IntPtr.Zero) return false;
            try {
                if (pa_simple_write(handle, pcm, (nuint)pcm.Length, out err) < 0) return false;
                pa_simple_drain(handle, out _);
                return true;
            } finally {
                pa_simple_free(handle);
            }
        } catch (DllNotFoundException) {
            return false;
        } catch (EntryPointNotFoundException) {
            return false;
        } catch (Exception ex) {
            log?.Invoke($"cue sound failed: {ex.GetType().Name}");
            return false;
        }
    }

    bool TryPlayPaplay(byte[] pcm, bool start)
    {
        try {
            using var proc = Process.Start(new ProcessStartInfo("paplay",
                $"--raw --format=s16le --rate=48000 --channels=1 --client-name=pFlow --stream-name={(start ? "pflow-start" : "pflow-stop")}") {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (proc == null) return false;
            proc.StandardInput.BaseStream.Write(pcm, 0, pcm.Length);
            proc.StandardInput.BaseStream.Flush();
            proc.StandardInput.Close();
            return proc.WaitForExit(1500) && proc.ExitCode == 0;
        } catch {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PaSampleSpec
    {
        public int Format;
        public uint Rate;
        public byte Channels;
    }

    const string LibPulseSimple = "libpulse-simple.so.0";

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr pa_simple_new(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? server,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        int dir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? dev,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string streamName,
        ref PaSampleSpec ss,
        IntPtr map,
        IntPtr attr,
        out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    static extern int pa_simple_write(IntPtr s, byte[] data, nuint bytes, out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    static extern int pa_simple_drain(IntPtr s, out int error);

    [DllImport(LibPulseSimple, CallingConvention = CallingConvention.Cdecl)]
    static extern void pa_simple_free(IntPtr s);
}
