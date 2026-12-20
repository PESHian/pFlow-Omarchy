namespace PFlow.Core;

public readonly record struct CaptureRoute(bool Consume = false, ActivationKey? Key = null, string? Issue = null);

// Own every suppressed down through its up, even after cancellation or window close.
// A key the rule refuses (ActivationKeys.Refusal) ends the selection at once with its plain reason.
public sealed class KeyCapture
{
    /// `altGr`: a keyboard layout on this PC types with Right Alt (ActivationKeys.Refusal).
    public KeyCapture(IEnumerable<uint>? initiallyHeld = null, bool altGr = false)
    {
        if (initiallyHeld?.Any() == true) throw new InvalidOperationException("Release held keys, then choose Press a key again.");
        this.altGr = altGr;
    }
    readonly bool altGr;
    readonly HashSet<uint> owned = [];
    ActivationKey? candidate;
    long candidateTime;
    bool canceled, completed;
    public bool Listening => !canceled && !completed;
    public bool Drained => !Listening && owned.Count == 0;
    public bool Cancel() { bool active = Listening; canceled = true; return active; }
    public CaptureRoute Process(uint key, uint scan, bool extended, bool down, bool injected, long time)
    {
        if (injected) return default;
        uint token = scan == 0 ? key : 0x10000u | (scan & 255) | (extended ? 0x100u : 0);
        if (!Listening) {
            bool consume = owned.Contains(token);
            if (!down) owned.Remove(token);
            return new(consume);
        }
        if (down) {
            if (!owned.Add(token)) return new(true);
            if (key == 0x1B) { Cancel(); return new(true, Issue: "Key selection canceled."); }
            if (candidate != null) {
                Cancel();
                // AltGr is delivered as a same-timestamp Left Ctrl / Right Alt pair: the layout in use types with Right Alt.
                return new(true, Issue: candidate.VirtualKey == 0xA2 && key == 0xA5 && candidateTime == time
                    ? ActivationKeys.Refusal(0xA5, altGr: true) : "Press one key on its own, then release it.");
            }
            if (ActivationKeys.Refusal(key, altGr) is string refused) { Cancel(); return new(true, Issue: refused); }
            candidate = ActivationKeys.FromEvent(key, scan, extended); candidateTime = time;
            return new(true);
        }
        if (!owned.Remove(token)) return default;
        if (owned.Count != 0 || candidate == null) return new(true);
        completed = true;
        return new(true, candidate);
    }
}
