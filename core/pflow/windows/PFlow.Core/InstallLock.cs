namespace PFlow.Core;

// Setup and the updater serialize their UI before asking the old app to quit.
// The script also holds Swap during each transaction, even if Setup dies.
public sealed class InstallLock : IDisposable
{
    public const string Busy = "pFlow is already being installed. Wait for it to finish, then try again.";
    public const string Installer = @"Local\pFlow-by-Pesh-Installer";
    public const string Swap = @"Local\pFlow-by-Pesh-Swap";
    Mutex? mutex;
    InstallLock(Mutex mutex) => this.mutex = mutex;

    public static InstallLock? Enter(string name)
    {
        var mutex = new Mutex(false, name);
        try {
            if (mutex.WaitOne(0)) return new(mutex);
        } catch (AbandonedMutexException) { return new(mutex); }
        mutex.Dispose();
        return null;
    }

    public void Dispose() { mutex?.ReleaseMutex(); mutex?.Dispose(); mutex = null; }
}
