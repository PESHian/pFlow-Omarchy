namespace PFlow.Core;

/// The recorder's audio: 16 kHz, 16-bit, mono PCM. W11f: the one source of its numbers; the microphone (WaveRecorder),
/// its file's header, and every count of a take's audio in bytes (HeldAudio, TakeStart.KeptBytes) use these.
public static class RecordingFormat
{
    public const int SampleRate = 16000, Bits = 16, Channels = 1;
    public const int BlockAlign = Channels * Bits / 8;
    public const int BytesPerSecond = SampleRate * BlockAlign;
    public const int BytesPerMs = BytesPerSecond / 1000;
}

/// W11c: pFlow listens from the key press. The microphone opens at the trigger, before the field lookup (150-300 ms in
/// LibreOffice Writer, W11b), so the first word is never cut off. Until the lookup lets the take go ahead, what the
/// microphone hears stays here, in memory only. `Keep` sends what was held, then every later block, to the take's file
/// and live words: each block once, in recorded order, also a block that arrives while the held ones are sent. `Drop`
/// forgets it all and keeps nothing more, so a refused or failed start writes nothing anywhere.
/// W11d: what is held has a bound, `LimitBytes` (10 s). A start still not over by then has hung: the held audio is
/// dropped, nothing more is held, `Add` answers false (the microphone stops listening), and `Keep` refuses the take
/// with `TooSlow`, so it fails visibly and writes nothing.
/// `Add` runs on the microphone's writer thread; `Keep` and `Drop` on any other.
public sealed class HeldAudio
{
    /// 10 s of the recorder's audio. The field lookup at a take's start takes well under 1 s (LibreOffice Writer's
    /// first look, the slowest measured, about 0.3 s).
    public const int LimitBytes = 10 * 1000 * RecordingFormat.BytesPerMs;
    public const string TooSlow = "The app took too long to answer, so pFlow stopped listening. Try again.";
    readonly object sync = new();
    List<byte[]>? held = [];
    int heldBytes;
    bool overflowed;
    Action<byte[]>? sink;

    /// Blocks waiting for the start's answer.
    public int Held { get { lock (sync) return held?.Count ?? 0; } }
    public bool Kept { get { lock (sync) return sink != null; } }
    /// The start outlasted `LimitBytes`: nothing is held and the take cannot go ahead.
    public bool Overflowed { get { lock (sync) return overflowed; } }

    /// One block from the microphone, in recorded order. False once the start has held more than `LimitBytes`: the
    /// microphone should stop listening.
    public bool Add(byte[] block)
    {
        lock (sync) {
            if (sink != null) { sink(block); return true; }
            if (held == null) return !overflowed;
            if (heldBytes + block.Length > LimitBytes) { held = null; heldBytes = 0; overflowed = true; return false; }
            held.Add(block); heldBytes += block.Length;
            return true;
        }
    }

    /// The take goes ahead. A block that arrives meanwhile waits for the lock, so it follows the held ones. When `to`
    /// fails, nothing more is kept and the error goes to the caller (the start then fails).
    public void Keep(Action<byte[]> to)
    {
        lock (sync) {
            if (overflowed) throw new TimeoutException(TooSlow);
            var blocks = held ?? throw new InvalidOperationException("This take's audio is no longer held.");
            held = null; heldBytes = 0;
            foreach (var block in blocks) to(block);
            sink = to;
        }
    }

    /// The take does not go ahead (refused, failed or canceled): the held audio is forgotten and nothing more is kept.
    public void Drop() { lock (sync) { held = null; heldBytes = 0; sink = null; } }
}

/// W11c: the activation key while a take starts. COM calls in the field lookup can pump messages, so the key's next
/// actions can run before the start is over. None of them starts a second take or shows a pFlow window then. What they
/// ask of this take is done once the start is over: a cancel cancels it, a stop ends it (the stop's own time counts for
/// the minimum), and a press after that stop keeps it going, as a press does once the take records (StopWaitMs, the
/// wait for a double tap). A press with no stop before it is ignored.
/// W11d: a take keeps no audio from later than its stop's own time plus that wait (KeptBytes), however long the start
/// ran; a stop that came during the start finishes the take that long after the stop, or at the start's end when that
/// is later (FinishWaitMs).
/// W11f: that wait counts from when pFlow's key hook saw the stop, as the double-tap window does (the hook can run late
/// while the start's calls into the app hold pFlow's thread); the cut keeps the stop's own time. Only a take whose stop
/// came during the start is cut; any other take keeps its recording to its end, as before W11d.
public sealed class TakeStart
{
    /// A take shorter than this from the key press to the stop is not a take. Counted on the key's own times, so the
    /// field lookup (it can outlast a tap in LibreOffice) and the wait after the release (StopWaitMs) never count.
    public const int MinimumMs = 300;
    /// After a stop the take waits this long for a second press (a double tap into hands-free, or held again), which
    /// keeps it going: 10 ms past the router's double-tap window (Trigger.DoubleTapMs), from the same moment, so every
    /// second press the router takes for a double tap comes before the take ends.
    public const int StopWaitMs = Trigger.DoubleTapMs + 10;
    public bool Starting { get; private set; }
    TriggerAction after;
    long stoppedAt, seenAt;

    /// False while a start runs: never a second take.
    public bool Begin()
    {
        if (Starting) return false;
        Starting = true; after = TriggerAction.None; stoppedAt = seenAt = 0;
        return true;
    }

    /// An action that arrived during the start: when its key event happened (`at`) and when pFlow's key hook saw it
    /// (`seen`). Nothing is done now.
    public void Arrived(TriggerAction action, long at, long seen)
    {
        if (!Starting || after == TriggerAction.Cancel) return;
        if (action == TriggerAction.Cancel) after = action;
        else if (action == TriggerAction.Stop) { after = action; stoppedAt = at; seenAt = seen; }
        else if (action is TriggerAction.Start or TriggerAction.Continuous && after == TriggerAction.Stop) { after = action; stoppedAt = seenAt = 0; }
    }

    /// The start is over: what the actions that arrived meanwhile ask of the take now, and when its stop happened and was
    /// seen (0 unless the action is that stop: a press after a stop takes the stop's times away with it).
    public (TriggerAction Action, long StoppedAt, long SeenAt) End()
    {
        var result = Starting ? (after, stoppedAt, seenAt) : (TriggerAction.None, 0L, 0L);
        Starting = false; after = TriggerAction.None; stoppedAt = seenAt = 0;
        return result;
    }

    /// Not a take: under MinimumMs from the key press to the stop, or under MinimumMs of recorded audio (a microphone
    /// that gave almost nothing).
    public static bool TooShort(long pressedAt, long stoppedAt, double recordedSeconds) =>
        stoppedAt - pressedAt < MinimumMs || recordedSeconds * 1000 < MinimumMs;

    /// W11d: how long a take whose stop came during the start still waits once the start is over (at `now`): until
    /// StopWaitMs after pFlow's key hook saw the stop (W11f: `seenAt`, where the router's double-tap window starts too),
    /// and not at all when that is past. A stop with no time waits the whole StopWaitMs, as a stop after the start does.
    public static int FinishWaitMs(long seenAt, long now) =>
        seenAt <= 0 ? StopWaitMs : (int)Math.Clamp(seenAt + StopWaitMs - now, 0, StopWaitMs);

    /// W11d: how many bytes of the recording a take keeps: none from later than its stop's own time plus StopWaitMs,
    /// counted from when the microphone opened (both on Environment.TickCount64's clock). Words said before the stop
    /// are always kept; what the microphone heard while a long field lookup ran on after the release is not.
    /// W11f: only a take whose stop came before its start was over (`startOver`) is cut: only that take can have
    /// listened on long after its stop's wait, and it is short, so counting from the opening is exact. Every other take
    /// keeps its recording to its end (long.MaxValue), as before W11d, so the microphone's own clock, a little fast or
    /// slow over a long take, never cuts the person's last words. A stop, an opening or a start's end with no time keeps
    /// everything too.
    public static long KeptBytes(long openedAt, long stoppedAt, long startOver) =>
        openedAt <= 0 || stoppedAt <= 0 || stoppedAt >= startOver ? long.MaxValue
            : Math.Max(0, stoppedAt + StopWaitMs - openedAt) * RecordingFormat.BytesPerMs;
}
