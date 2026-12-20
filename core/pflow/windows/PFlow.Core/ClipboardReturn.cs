namespace PFlow.Core;

/// W029 fix round 1: the person's clipboard after a paste. "Copy dictation to clipboard" keeps pFlow's words. A
/// target app that did not answer after the paste may still read the clipboard when it wakes up, so pFlow's words
/// stay only while it may (WhenAppAnswers): the person's clipboard comes back once the app has answered again for
/// SettleMs, or after LimitMs at most, and never over a newer copy (the lease's sequence check). Otherwise it comes
/// back at once. It is never dropped.
public static class ClipboardReturn
{
    public enum Plan { Now, KeepWords, WhenAppAnswers }
    /// How long the app must keep answering before its queued paste is surely done; the most pFlow's words stay.
    public const long SettleMs = 1000, LimitMs = 30_000;
    /// How often a deferred restore asks the app (each ask may wait up to AskWaitMs on the UI thread).
    public const long AskEveryMs = 500;
    public const uint AskWaitMs = 100;
    public const uint AnswerMs = 2000;
    public static Plan After(bool keepCopy, bool appMayStillRead) => keepCopy ? Plan.KeepWords : appMayStillRead ? Plan.WhenAppAnswers : Plan.Now;
}

/// One deferred restore (ClipboardReturn.Plan.WhenAppAnswers), from the paste at `started`: due once the app has
/// answered at asks SettleMs apart with no miss between, or LimitMs after the paste. Asks at most every AskEveryMs.
public sealed class DeferredRestore(long started)
{
    long answeringSince = -1, lastAsk = long.MinValue / 2;
    public bool Due(long now, Func<bool> answers)
    {
        if (now - started >= ClipboardReturn.LimitMs) return true;
        if (now - lastAsk < ClipboardReturn.AskEveryMs) return false;
        lastAsk = now;
        if (!answers()) { answeringSince = -1; return false; }
        if (answeringSince < 0) answeringSince = now;
        return now - answeringSince >= ClipboardReturn.SettleMs;
    }
}
