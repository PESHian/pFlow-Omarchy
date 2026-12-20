namespace PFlow.Linux.Input;

public enum LearnKeyStatus
{
    Learned,
    Refused,
    RateLimited,
    TimedOut,
    Canceled,
    Unavailable,
}

public sealed record LearnKeyResult(
    LearnKeyStatus Status,
    LinuxActivationKey? Key = null,
    string? Message = null,
    int RetryAfterMs = 0);

public interface IActivationKeySource : IDisposable
{
    event Action<long>? KeyDown;
    event Action<long>? KeyUp;
    event Action<long>? ChordAborted;

    Task StartAsync(uint initialEvdevCode, bool hasAltGr, CancellationToken cancel);
    Task<bool> SetKeyAsync(uint evdevCode, bool hasAltGr, CancellationToken cancel);
    Task<LearnKeyResult> LearnOneKeyAsync(bool hasAltGr, CancellationToken cancel);
    Task CancelLearnAsync(CancellationToken cancel);
}
