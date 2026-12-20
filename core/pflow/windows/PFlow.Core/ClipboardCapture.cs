namespace PFlow.Core;

/// Owns a background clipboard read, including a result that arrives after its caller left.
public sealed class ClipboardCapture<T> : IDisposable where T : class, IDisposable
{
    readonly Task<(T Copy, uint Sequence)> read;
    bool ended, abandoned;
    public bool Changed { get; private set; }
    readonly object gate = new();
    public ClipboardCapture(Func<(T Copy, uint Sequence)> save)
    {
        read = Task.Factory.StartNew(save, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _ = read.ContinueWith(task => {
            lock (gate) if (abandoned && task.IsCompletedSuccessfully) task.Result.Copy.Dispose();
            _ = task.Exception;
        }, TaskScheduler.Default);
    }
    public async Task<T?> Take(int milliseconds, Func<uint> sequence, CancellationToken cancel)
    {
        await Task.WhenAny(read, Task.Delay(milliseconds, cancel));
        cancel.ThrowIfCancellationRequested();
        lock (gate) {
            if (ended || !read.IsCompletedSuccessfully) return null;
            ended = true;
            var result = read.Result;
            if (result.Sequence == sequence()) return result.Copy;
            Changed = true; result.Copy.Dispose();
            return null;
        }
    }
    public void Dispose()
    {
        lock (gate) {
            if (ended) return;
            ended = true;
            if (read.IsCompletedSuccessfully) read.Result.Copy.Dispose();
            else abandoned = true;
        }
    }
    public enum Landing { Paste, Type, Refuse }
    public static Landing Choose(bool keepCopy, bool ready, bool typeable) =>
        keepCopy || ready ? Landing.Paste : typeable ? Landing.Type : Landing.Refuse;
}
