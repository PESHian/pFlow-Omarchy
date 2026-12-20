namespace PFlow.Core;

/// Which audio the next live window covers, in 16 kHz samples. Windows start
/// where the kept words end and never exceed `MaximumMs`, so a long take is
/// never decoded again from the beginning. Same rules as the Mac planner,
/// except the first window: it comes `FirstSpeechMs` after speech starts, not
/// after a second of audio, so the first words show sooner (W029 W4a).
public sealed record LiveWindowPlanner(int MaximumMs = 15_000, int StrideMs = 700, int MinimumMs = 1_000, int FirstSpeechMs = 600)
{
    public const int SamplesPerMs = 16;

    /// null until `StrideMs` of new audio arrived after `lastEndSample`.
    public (long Start, long End)? Next(long totalSamples, int committedEndMs, long lastEndSample)
    {
        if (totalSamples - lastEndSample < (long)StrideMs * SamplesPerMs) return null;
        long start = Math.Max(Math.Max((long)committedEndMs * SamplesPerMs, totalSamples - (long)MaximumMs * SamplesPerMs), 0);
        if (totalSamples - start < (long)MinimumMs * SamplesPerMs) return null;
        return (start, totalSamples);
    }

    /// The first window of a take: null until `FirstSpeechMs` of audio followed
    /// `speechStartSample`; then all the audio so far, at most `MaximumMs`.
    public (long Start, long End)? First(long totalSamples, long speechStartSample)
    {
        if (totalSamples - speechStartSample < (long)FirstSpeechMs * SamplesPerMs) return null;
        return (Math.Max(totalSamples - (long)MaximumMs * SamplesPerMs, 0), totalSamples);
    }
}

/// Skips inference on audio with no speech in it, which is also where Whisper
/// invents words: speech needs five 30 ms frames louder than the line, and it
/// starts with `RunNeeded` of them in a row. The line is RMS 0.01 unless the take's
/// own quiet level says a lower one is safe (LiveQuietLevel).
public static class LiveAudioGate
{
    public const int Frame = 480, FramesNeeded = 5;
    /// Loud frames in a row that start speech (120 ms). A click (a key's, up to
    /// 60 ms) lights at most three frames, so a click followed by quiet never
    /// starts the speech clock (W029 FINAL).
    public const int RunNeeded = 4;
    public const float Threshold = 0.01f;

    /// A window after the first is worth recognizing: five loud frames anywhere in it.
    public static bool HasSpeech(ReadOnlySpan<float> samples, float threshold = Threshold)
    {
        int heard = 0;
        for (int start = 0; start < samples.Length; start += Frame) if (Loud(samples, start, threshold) && ++heard >= FramesNeeded) return true;
        return false;
    }

    /// Where speech starts in `samples`, or -1 when they hold none yet: the first
    /// frame of the first run of `RunNeeded` loud frames in a row, once
    /// `FramesNeeded` loud frames were heard from it. Loud frames before that run
    /// (a click, the second tap of a double-tap) are not speech.
    public static int SpeechStart(ReadOnlySpan<float> samples, float threshold = Threshold)
    {
        int run = 0, heard = 0, first = -1;
        for (int start = 0; start < samples.Length; start += Frame) {
            if (!Loud(samples, start, threshold)) { run = 0; continue; }
            run++;
            if (first < 0) {
                if (run < RunNeeded) continue;
                first = start - (RunNeeded - 1) * Frame; heard = RunNeeded;
            } else heard++;
            if (heard >= FramesNeeded) return first;
        }
        return -1;
    }

    static bool Loud(ReadOnlySpan<float> samples, int start, float threshold)
    {
        var frame = samples.Slice(start, Math.Min(Frame, samples.Length - start));
        float sum = 0;
        foreach (float value in frame) sum += value * value;
        return MathF.Sqrt(sum / frame.Length) > threshold;
    }
}

/// How loud a frame must be to count as speech in this take (W031). The fixed line, RMS 0.01, was set
/// with loud recordings. A laptop's own microphone can give speech under it: on the owner's Intel laptop
/// (2026-11-17) 25 spoken words were skipped as silence ten times before the first window, and whole
/// strides in the middle and at the end of each take. So the line follows the take's own quiet level:
/// the quietest tenth of the 30 ms frames of the last `seconds`. A frame is loud above 0.01, as before,
/// or above `Ratio` times that quiet level and above `Minimum`. The line is never above 0.01, so nothing
/// that counted as speech before stops counting. Frames of exact digital silence (a virtual cable, a
/// muted device) say nothing about a room and are left out; until `FramesToKnow` frames of sound were
/// heard (one second, which also covers the start sound) the line stays 0.01.
public sealed class LiveQuietLevel(int seconds = 20)
{
    public const float Ratio = 3f, Minimum = 0.002f, DigitalSilence = 0.00005f;
    public const int FramesToKnow = 33;

    readonly float[] levels = new float[Math.Max(FramesToKnow, seconds * 16_000 / LiveAudioGate.Frame)];
    int count, next, filled;
    double sum;
    float quiet;
    bool stale;
    /// The loudest frame of the take so far.
    public float Loudest { get; private set; }

    /// 16 kHz mono PCM as it arrives; whole 30 ms frames are counted, the rest waits for the next block.
    public void Add(ReadOnlySpan<short> pcm)
    {
        foreach (short sample in pcm) {
            float value = sample / 32768f;
            sum += value * value;
            if (++filled < LiveAudioGate.Frame) continue;
            float level = (float)Math.Sqrt(sum / LiveAudioGate.Frame);
            sum = 0; filled = 0;
            if (level > Loudest) Loudest = level;
            if (level <= DigitalSilence) continue;
            levels[next] = level; next = (next + 1) % levels.Length;
            if (count < levels.Length) count++;
            stale = true;
        }
    }

    /// The quietest tenth of the frames of sound heard lately, or 0 while too few were heard to say.
    public float Quiet
    {
        get {
            if (count < FramesToKnow) return 0;
            if (!stale) return quiet;
            var sorted = levels.AsSpan(0, count).ToArray();
            Array.Sort(sorted);
            stale = false;
            return quiet = sorted[(count - 1) / 10];
        }
    }

    /// The line a frame must be above to count as loud now.
    public float Threshold => Quiet is > 0 and var room ? Math.Min(LiveAudioGate.Threshold, Math.Max(Minimum, Ratio * room)) : LiveAudioGate.Threshold;

    /// A level in dB below full scale, to one decimal, for the diagnostic report; null for no level.
    public static double? Decibels(float level) => level > 0 ? Math.Round(20 * Math.Log10(level), 1) : null;
}

/// The last few seconds of a take, fixed size, so memory never grows with
/// the length of a recording.
public sealed class LiveAudioRing(int seconds)
{
    readonly float[] storage = new float[seconds * 16_000];
    public int Capacity => storage.Length;
    /// Samples written since the take began.
    public long Total { get; private set; }
    public long Oldest => Math.Max(0, Total - storage.Length);

    public void Append(ReadOnlySpan<short> pcm)
    {
        // Audio older than the ring holds is counted, never stored.
        int skip = Math.Max(0, pcm.Length - storage.Length);
        Total += skip;
        foreach (short sample in pcm[skip..]) { storage[Total % storage.Length] = sample / 32768f; Total++; }
    }

    /// A copy of the held part of [from, to).
    public float[] Snapshot(long from, long to)
    {
        long lower = Math.Max(from, Oldest), upper = Math.Min(to, Total);
        if (lower >= upper) return [];
        var copy = new float[upper - lower];
        for (long index = lower; index < upper; index++) copy[index - lower] = storage[index % storage.Length];
        return copy;
    }
}

/// One live window to recognize. `Samples` is an immutable copy taken from the
/// ring; the recorder never waits for it.
public sealed record LiveWindowRequest(uint Session, uint Sequence, long StartSample, long EndSample, float[] Samples)
{
    public WhisperWindow Window(IReadOnlyList<WhisperWindowSegment> segments) =>
        new((int)(StartSample / LiveWindowPlanner.SamplesPerMs), (int)(EndSample / LiveWindowPlanner.SamplesPerMs), segments);
}

/// Live Whisper bookkeeping for one take, without any engine or UI. Audio goes
/// into a bounded ring from the recorder thread; `Next` hands out at most one
/// window at a time, always over the newest audio, so pending work never queues.
/// Results for another take, an older window, or a closed take are dropped.
/// `clock` is milliseconds from any fixed start. Without one there is no rest
/// between windows, which replays of recorded windows rely on.
public sealed class LiveSession(uint session, LiveWindowPlanner? planner = null, int ringSeconds = 20, Func<long>? clock = null, Preferences? preferences = null)
{
    /// After each window, live recognition rests as long as that window took,
    /// so it keeps the processor busy at most half the time. A window that
    /// finishes well inside the 1 s stride is never delayed by this. Measured on
    /// the 6-core ARM64 test VM with fixed recordings: back-to-back windows kept
    /// 3.0-3.5 cores busy; resting cut that to 2.0-2.2, first words unchanged
    /// at about 1.7 s, updates every 1.5-1.8 s instead of about 1.1 s.
    public const double RestRatio = 1.0;
    public const int SlowWindowFloorMs = 3000, WindowLimitMs = 10_000;
    /// How often the live loop asks `Next` for a window: once per recorder block
    /// (100 ms), so the first window starts within a block of `FirstSpeechMs`.
    /// At 250 ms it waited up to 250 ms more (W029 W4a, measured on the ARM64 VM).
    public const int CheckMs = 100;

    readonly object sync = new();
    readonly Func<long>? clock = clock;
    long inFlightSince, restUntil;
    bool began;
    readonly LiveWindowPlanner planner = planner ?? new();
    readonly LiveAudioRing ring = new(ringSeconds);
    readonly LiveQuietLevel quiet = new(ringSeconds);
    readonly WhisperLiveMerger merger = new(preferences);
    long lastEndSample;
    bool settlePause;
    uint nextSequence;
    LiveWindowRequest? inFlight;
    public uint Session { get; } = session;
    public bool Closed { get; private set; }
    public bool Failed { get; private set; }
    public int SlowWindows { get; private set; }
    public int Inferences { get; private set; }
    /// Audio that arrived after the first window was due (`FirstSpeechMs` after
    /// speech started) and before the live loop asked for it, in ms; -1 until then.
    public long FirstWindowLateMs { get; private set; } = -1;
    public int SilentWindows { get; private set; }
    /// For the diagnostic report (numbers only): the take's quiet level, its loudest 30 ms frame, and the
    /// line a frame must be above to count as speech now (LiveQuietLevel). RMS, where 1 is full scale.
    public float QuietLevel { get { lock (sync) return quiet.Quiet; } }
    public float LoudLevel { get { lock (sync) return quiet.Loudest; } }
    public float GateLevel { get { lock (sync) return quiet.Threshold; } }
    public int RingCapacity => ring.Capacity;
    public bool Busy { get { lock (sync) return inFlight != null; } }
    public long TotalSamples { get { lock (sync) return ring.Total; } }
    public string Committed { get { lock (sync) return merger.Committed; } }
    public string Text { get { lock (sync) return merger.Text; } }

    /// 16 kHz mono PCM from the recorder thread. Ignored after Close.
    public void Append(ReadOnlySpan<short> pcm) { lock (sync) if (!Closed) { ring.Append(pcm); quiet.Add(pcm); } }

    /// The next window to recognize, or null when one is already running, the
    /// take is over, there is not enough new audio, or the new audio is silent.
    public LiveWindowRequest? Next()
    {
        lock (sync) {
            if (Closed || Failed || inFlight != null) return null;
            long now = clock?.Invoke() ?? 0;
            if (now < restUntil) return null;
            long start, end, late = -1;
            // What counts as loud in this take: 0.01, or lower when the room is quiet (LiveQuietLevel).
            float gate = quiet.Threshold;
            if (Inferences == 0) {
                // Before the first window: as soon as speech has gone on for FirstSpeechMs.
                // A second with no speech counts once as silent, and the search goes on after it.
                var heard = ring.Snapshot(lastEndSample, ring.Total);
                int at = LiveAudioGate.SpeechStart(heard, gate);
                if (at < 0) {
                    if (heard.Length >= (long)planner.StrideMs * LiveWindowPlanner.SamplesPerMs) { SilentWindows++; lastEndSample = ring.Total; }
                    return null;
                }
                long speech = Math.Max(lastEndSample, ring.Oldest) + at;
                if (planner.First(ring.Total, speech) is not var (first, last)) return null;
                (start, end) = (first, last);
                settlePause = true;
                late = (end - speech) / LiveWindowPlanner.SamplesPerMs - planner.FirstSpeechMs;
            } else {
                if (planner.Next(ring.Total, merger.CommittedEndMs, lastEndSample) is not var (from, to)) return null;
                bool speech = LiveAudioGate.HasSpeech(ring.Snapshot(lastEndSample, to), gate);
                if (!speech) {
                    if (!settlePause) { lastEndSample = to; SilentWindows++; return null; }
                    // One last window across the speech and new quiet lets its last words settle.
                    settlePause = false;
                } else settlePause = true;
                (start, end) = (from, to);
            }
            lastEndSample = end;
            var window = ring.Snapshot(start, end);
            if (window.Length == 0) { SilentWindows++; return null; }
            if (Inferences == 0) FirstWindowLateMs = late;
            Inferences++;
            inFlightSince = now; began = false;
            return inFlight = new LiveWindowRequest(Session, nextSequence++, end - window.Length, end, window);
        }
    }

    /// The window has the worker and recognition starts now. Time spent waiting
    /// for the worker (a launch prewarm, a model load) is never held against it.
    public void Begin(LiveWindowRequest request)
    {
        lock (sync) { if (ReferenceEquals(request, inFlight)) { began = true; inFlightSince = clock?.Invoke() ?? 0; } }
    }

    /// Applies a finished window. Returns the update to show, or null when the
    /// result is late or belongs elsewhere. Repeats still settle words.
    public TranscriptUpdate? Complete(LiveWindowRequest request, IReadOnlyList<WhisperWindowSegment> segments)
    {
        lock (sync) {
            if (!ReferenceEquals(request, inFlight) || request.Session != Session) return null;
            inFlight = null;
            Rest(request, canceled: false);
            if (Closed || Failed) return null;
            // A window that changed nothing is still an update: its repeat is how the newest words settle (LiveSettledWords).
            merger.Apply(request.Window(segments));
            return new TranscriptUpdate(Session.ToString(), request.Sequence, merger.Text, false) { Committed = merger.Committed };
        }
    }

    /// Called under `sync` when the window in flight ends, however it ended. A
    /// window the recognizer canceled while the take was still going was at
    /// its time limit, so it counts as slow whatever the clock says. A window
    /// that never began (canceled while waiting for the worker) says nothing.
    void Rest(LiveWindowRequest ended, bool canceled)
    {
        long now = clock?.Invoke() ?? 0;
        // A window that never ran has nothing to rest from and says nothing about speed.
        long audioMs = (ended.EndSample - ended.StartSample) / LiveWindowPlanner.SamplesPerMs;
        if (!began) { restUntil = now; LastVerdict = new(ended.Sequence, audioMs, -1, -1, canceled, false, false); return; }
        long took = Math.Max(0, now - inFlightSince);
        restUntil = now + (long)(took * RestRatio);
        if (clock == null || Closed) { LastVerdict = new(ended.Sequence, audioMs, took, -1, canceled, false, false); return; }
        long limit = Math.Max(audioMs, SlowWindowFloorMs);
        bool slow = canceled || took > limit;
        if (slow) SlowWindows++;
        LastVerdict = new(ended.Sequence, audioMs, took, limit, canceled, true, slow);
    }

    /// How the last window that ended was judged, for the diagnostic report.
    public LiveWindowVerdict? LastVerdict { get; private set; }

    /// The window was canceled (the take stopped, or it reached the time limit); a later one may run, after the same rest.
    public void Abandon(LiveWindowRequest request)
    {
        lock (sync) {
            if (!ReferenceEquals(request, inFlight)) return;
            inFlight = null;
            Rest(request, canceled: true);
        }
    }

    /// Live recognition stopped working for this take. The words shown stay.
    public void Fail() { lock (sync) { Failed = true; inFlight = null; } }

    /// Ends the take for live recognition and returns the words shown so far.
    public string Close() { lock (sync) { Closed = true; return merger.Text; } }
}

/// One live window as the speed rule saw it: `TookMs` is recognition only (-1: it never got the
/// worker), `LimitMs` the most it may take before it counts as slow (-1: not judged).
public readonly record struct LiveWindowVerdict(uint Sequence, long AudioMs, long TookMs, long LimitMs, bool Canceled, bool Judged, bool Slow);

/// Which words a finished take keeps. The finished text always comes from the
/// whole-recording pass, so it includes the last words even if no live window
/// heard them. Only when that pass fails are the live words kept, in History,
/// with an honest status, and never typed.
public static class LiveTake
{
    public const string KeptStatus = "Kept in History. Recognition stopped before it finished, so nothing was typed.";

    /// Words worth keeping after the final pass failed, or null.
    public static string? Recoverable(string? live) => string.IsNullOrWhiteSpace(live) ? null : live.Trim();
}
