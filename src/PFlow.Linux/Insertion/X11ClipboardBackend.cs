using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace PFlow.Linux.Insertion;

/// Native X11 CLIPBOARD + XFixes ownership tracker + XTest Ctrl+V backend via libX11, libXfixes, and libXtst.
/// Runs a dedicated event-pump thread so restored multi-MIME clipboards remain servable until another app copies.
public sealed class X11ClipboardBackend : IClipboardPasteBackend
{
    const int SelectionClear = 29;
    const int SelectionRequest = 30;
    const int SelectionNotify = 31;
    const int PropModeReplace = 0;
    const nuint CurrentTime = 0;
    const nuint XaAtom = 4;
    const nuint XkShiftL = 0xffe1;
    const nuint XkControlL = 0xffe3;
    const nuint XkV = 0x0076;
    const nuint XFixesSetSelectionOwnerNotifyMask = 1;
    internal const int MaxMimeItems = 32;
    internal const int MaxItemBytes = 16 * 1024 * 1024;
    internal const int MaxTotalBytes = 32 * 1024 * 1024;

    static readonly HashSet<string> MetaTargets = new(StringComparer.Ordinal) {
        "TARGETS", "MULTIPLE", "TIMESTAMP", "SAVE_TARGETS", "DELETE", "INSERT_SELECTION", "INSERT_PROPERTY",
    };

    readonly BlockingCollection<Action> commands = new();
    readonly Thread workerThread;
    readonly ManualResetEventSlim ready = new(false);

    Exception? startError;
    volatile uint sequence = 1;
    volatile bool disposed;

    nint display;
    nuint window;
    nuint atomClipboard;
    nuint atomTargets;
    nuint atomUtf8String;
    nuint atomTextPlainUtf8;
    nuint atomTextPlain;
    nuint atomPasswordHint;
    nuint atomProperty;
    nuint atomIncr;
    int xfixesEventBase = -1;
    bool settingOwner;

    readonly Dictionary<nuint, byte[]> servedTargets = new();

    public X11ClipboardBackend(string? displayName = null)
    {
        workerThread = new Thread(() => RunEventLoop(displayName)) {
            IsBackground = true,
            Name = "pflow-x11-clipboard",
        };
        workerThread.Start();
        ready.Wait();
        if (startError != null) {
            Dispose();
            throw startError;
        }
    }

    public uint CurrentSequence() => RunOnThread(() => {
        DrainEvents();
        return sequence;
    });

    public Task<(ClipboardSnapshot Snapshot, uint Sequence)?> SnapshotAsync(CancellationToken cancel) =>
        RunOnThreadAsync<(ClipboardSnapshot Snapshot, uint Sequence)?>(SnapshotOnThread, cancel);

    public Task<uint?> SetSecretTextAsync(string text, uint expectedSequence, CancellationToken cancel) =>
        RunOnThreadAsync<uint?>(() => SetSecretOnThread(text, expectedSequence), cancel);

    public Task<(bool? Restored, uint CurrentSequence)> RestoreAsync(ClipboardSnapshot snapshot, uint expectedSequence, CancellationToken cancel) =>
        RunOnThreadAsync(() => RestoreOnThread(snapshot, expectedSequence), cancel);

    public Task<PasteDispatch> SendPasteAsync(CancellationToken cancel, bool terminal = false) =>
        RunOnThreadAsync(() => SendPasteOnThread(terminal) ? PasteDispatch.Sent : PasteDispatch.Failed, cancel);

    T RunOnThread<T>(Func<T> func)
    {
        if (disposed) throw new ObjectDisposedException(nameof(X11ClipboardBackend));
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.Add(() => {
            try { tcs.TrySetResult(func()); } catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task.GetAwaiter().GetResult();
    }

    Task<T> RunOnThreadAsync<T>(Func<T> func, CancellationToken cancel)
    {
        if (disposed) return Task.FromException<T>(new ObjectDisposedException(nameof(X11ClipboardBackend)));
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        commands.Add(() => {
            if (cancel.IsCancellationRequested) { tcs.TrySetCanceled(cancel); return; }
            try { tcs.TrySetResult(func()); } catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    void RunEventLoop(string? displayName)
    {
        try {
            display = XOpenDisplay(displayName);
            if (display == 0) throw new InvalidOperationException("Cannot open X11 display.");
            nuint root = XDefaultRootWindow(display);
            window = XCreateSimpleWindow(display, root, 0, 0, 1, 1, 0, 0, 0);
            atomClipboard = XInternAtom(display, "CLIPBOARD", false);
            atomTargets = XInternAtom(display, "TARGETS", false);
            atomUtf8String = XInternAtom(display, "UTF8_STRING", false);
            atomTextPlainUtf8 = XInternAtom(display, "text/plain;charset=utf-8", false);
            atomTextPlain = XInternAtom(display, "text/plain", false);
            atomPasswordHint = XInternAtom(display, GuardedPasteInserter.PasswordManagerHintMime, false);
            atomProperty = XInternAtom(display, "PFLOW_CLIP_PROP", false);
            atomIncr = XInternAtom(display, "INCR", false);

            if (XFixesQueryExtension(display, out int evBase, out _) != 0) {
                xfixesEventBase = evBase;
                XFixesSelectSelectionInput(display, window, atomClipboard, XFixesSetSelectionOwnerNotifyMask);
            }
            XFlush(display);
        } catch (Exception ex) {
            startError = ex;
            ready.Set();
            return;
        }

        ready.Set();

        while (!disposed) {
            DrainEvents();
            if (commands.TryTake(out var cmd, 15)) {
                cmd();
                DrainEvents();
            }
        }

        try {
            if (window != 0) XDestroyWindow(display, window);
            if (display != 0) XCloseDisplay(display);
        } catch { }
    }

    void DrainEvents()
    {
        if (display == 0) return;
        while (XPending(display) > 0) {
            XNextEvent(display, out XEvent ev);
            HandleEvent(ref ev);
        }
    }

    void HandleEvent(ref XEvent ev)
    {
        if (ev.Type == SelectionRequest) {
            ServeSelectionRequest(ev.SelectionRequest);
            return;
        }
        if (ev.Type == SelectionClear) {
            if (ev.SelectionClear.Selection == atomClipboard && !settingOwner) {
                servedTargets.Clear();
                sequence++;
            }
            return;
        }
        if (xfixesEventBase >= 0 && ev.Type == xfixesEventBase) {
            if (ev.XFixesSelectionNotify.Selection == atomClipboard &&
                ev.XFixesSelectionNotify.Owner != window &&
                !settingOwner) {
                sequence++;
            }
        }
    }

    void ServeSelectionRequest(XSelectionRequestEvent req)
    {
        var notify = new XSelectionEvent {
            Type = SelectionNotify,
            Display = req.Display,
            Requestor = req.Requestor,
            Selection = req.Selection,
            Target = req.Target,
            Property = req.Property == 0 ? req.Target : req.Property,
            Time = req.Time,
        };

        if (req.Selection != atomClipboard || servedTargets.Count == 0) {
            notify.Property = 0;
        } else if (req.Target == atomTargets) {
            nuint[] atoms = new nuint[servedTargets.Count + 1];
            atoms[0] = atomTargets;
            int idx = 1;
            foreach (nuint k in servedTargets.Keys) atoms[idx++] = k;
            XChangePropertyAtoms(display, req.Requestor, notify.Property, XaAtom, 32, PropModeReplace, atoms, atoms.Length);
        } else if (servedTargets.TryGetValue(req.Target, out byte[]? data)) {
            XChangePropertyBytes(display, req.Requestor, notify.Property, req.Target, 8, PropModeReplace, data, data.Length);
        } else {
            notify.Property = 0;
        }

        XEvent sendEv = default;
        sendEv.Selection = notify;
        XSendEvent(display, req.Requestor, false, 0, ref sendEv);
        XFlush(display);
    }

    (ClipboardSnapshot Snapshot, uint Sequence)? SnapshotOnThread()
    {
        DrainEvents();
        uint snapSeq = sequence;
        nuint owner = XGetSelectionOwner(display, atomClipboard);
        if (owner == 0) {
            return (new ClipboardSnapshot([]), snapSeq);
        }

        if (owner == window) {
            var ownItems = new List<ClipboardMimeItem>(servedTargets.Count);
            foreach (var kv in servedTargets) {
                string? name = AtomName(kv.Key);
                if (!string.IsNullOrEmpty(name) && !MetaTargets.Contains(name)) {
                    ownItems.Add(new ClipboardMimeItem(name, kv.Value.ToArray()));
                }
            }
            return (new ClipboardSnapshot(ownItems), snapSeq);
        }

        nuint[]? targetAtoms = RequestTargetsAtomList();
        if (targetAtoms == null) {
            // Owner exists but did not respond to TARGETS — refuse to clobber unknown clipboard.
            return null;
        }

        var snapshot = CollectSnapshotTargets(targetAtoms, AtomName, RequestTargetBytes);
        return snapshot == null ? null : (snapshot, snapSeq);
    }

    internal static ClipboardSnapshot? CollectSnapshotTargets(
        IReadOnlyList<nuint> targetAtoms,
        Func<nuint, string?> resolveAtomName,
        Func<nuint, byte[]?> readTargetBytes)
    {
        var items = new List<ClipboardMimeItem>();
        int totalBytes = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (nuint target in targetAtoms) {
            string? name = resolveAtomName(target);
            if (string.IsNullOrEmpty(name)) return null;
            if (MetaTargets.Contains(name) || !seen.Add(name)) continue;
            if (items.Count >= MaxMimeItems) return null;
            byte[]? payload = readTargetBytes(target);
            if (payload == null) return null;
            if (payload.Length > MaxItemBytes || payload.Length > MaxTotalBytes - totalBytes) return null;
            totalBytes += payload.Length;
            items.Add(new ClipboardMimeItem(name, payload));
        }

        return new ClipboardSnapshot(items);
    }

    uint? SetSecretOnThread(string text, uint expectedSequence)
    {
        DrainEvents();
        if (expectedSequence != 0 && sequence != expectedSequence) return null;

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        byte[] hint = Encoding.ASCII.GetBytes(GuardedPasteInserter.PasswordManagerHintValue);

        settingOwner = true;
        try {
            servedTargets.Clear();
            servedTargets[atomTextPlainUtf8] = utf8;
            servedTargets[atomTextPlain] = utf8;
            servedTargets[atomUtf8String] = utf8;
            servedTargets[atomPasswordHint] = hint;
            XSetSelectionOwner(display, atomClipboard, window, CurrentTime);
            XSync(display, false);
            if (XGetSelectionOwner(display, atomClipboard) != window) {
                servedTargets.Clear();
                return null;
            }
            sequence++;
            DrainEvents();
            return sequence;
        } finally {
            settingOwner = false;
        }
    }

    (bool? Restored, uint CurrentSequence) RestoreOnThread(ClipboardSnapshot snapshot, uint expectedSequence)
    {
        DrainEvents();
        if (sequence != expectedSequence) return (null, sequence);

        settingOwner = true;
        try {
            servedTargets.Clear();
            if (snapshot.Items.Count == 0) {
                XSetSelectionOwner(display, atomClipboard, 0, CurrentTime);
                XSync(display, false);
                sequence++;
                DrainEvents();
                return (true, sequence);
            }

            foreach (var item in snapshot.Items) {
                nuint atom = XInternAtom(display, item.MimeType, false);
                if (atom != 0) servedTargets[atom] = item.Data.ToArray();
            }
            XSetSelectionOwner(display, atomClipboard, window, CurrentTime);
            XSync(display, false);
            bool ok = XGetSelectionOwner(display, atomClipboard) == window;
            if (ok) sequence++;
            DrainEvents();
            return (ok, sequence);
        } finally {
            settingOwner = false;
        }
    }

    bool SendPasteOnThread(bool terminal)
    {
        uint ctrlCode = XKeysymToKeycode(display, XkControlL);
        uint vCode = XKeysymToKeycode(display, XkV);
        uint shiftCode = terminal ? XKeysymToKeycode(display, XkShiftL) : 0;
        if (ctrlCode == 0 || vCode == 0 || (terminal && shiftCode == 0)) return false;

        bool ctrl = XTestFakeKeyEvent(display, ctrlCode, true, 0) != 0;
        bool shift = terminal && ctrl && XTestFakeKeyEvent(display, shiftCode, true, 0) != 0;
        bool sent = ctrl && (!terminal || shift) && XTestFakeKeyEvent(display, vCode, true, 0) != 0;
        if (sent) sent &= XTestFakeKeyEvent(display, vCode, false, 0) != 0;
        if (shift) sent &= XTestFakeKeyEvent(display, shiftCode, false, 0) != 0;
        if (ctrl) sent &= XTestFakeKeyEvent(display, ctrlCode, false, 0) != 0;
        XFlush(display);
        return sent;
    }

    nuint[]? RequestTargetsAtomList()
    {
        XDeleteProperty(display, window, atomProperty);
        XConvertSelection(display, atomClipboard, atomTargets, atomProperty, window, CurrentTime);
        XFlush(display);
        if (!WaitForSelectionNotify(atomTargets, 500, out nuint prop) || prop == 0) return null;

        if (XGetWindowProperty(display, window, prop, 0, 1024, true, 0, out _, out int fmt, out nint nitems, out nint bytesAfter, out nint ptr) != 0 || ptr == 0)
            return null;
        try {
            if (bytesAfter != 0 || nitems > 256) return null;
            if (fmt != 32 || nitems <= 0) return [];
            int count = (int)nitems.ToInt64();
            var atoms = new nuint[count];
            for (int i = 0; i < count; i++) {
                atoms[i] = (nuint)Marshal.ReadIntPtr(ptr, i * IntPtr.Size).ToInt64();
            }
            return atoms;
        } finally {
            XFree(ptr);
        }
    }

    byte[]? RequestTargetBytes(nuint target)
    {
        XDeleteProperty(display, window, atomProperty);
        XConvertSelection(display, atomClipboard, target, atomProperty, window, CurrentTime);
        XFlush(display);
        if (!WaitForSelectionNotify(target, 500, out nuint prop) || prop == 0) return null;

        if (XGetWindowProperty(display, window, prop, 0, MaxItemBytes / 4, true, 0, out nuint actualType, out int fmt, out nint nitems, out nint bytesAfter, out nint ptr) != 0 || ptr == 0)
            return null;
        try {
            if (actualType == atomIncr || bytesAfter != 0) return null;
            int bytesPerItem = fmt switch { 8 => 1, 16 => 2, 32 => IntPtr.Size, _ => 1 };
            long total = nitems.ToInt64() * bytesPerItem;
            if (total < 0 || total > MaxItemBytes) return null;
            byte[] data = new byte[total];
            if (total > 0) Marshal.Copy(ptr, data, 0, (int)total);
            return data;
        } finally {
            XFree(ptr);
        }
    }

    bool WaitForSelectionNotify(nuint target, int timeoutMs, out nuint property)
    {
        property = 0;
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline) {
            while (XPending(display) > 0) {
                XNextEvent(display, out XEvent ev);
                if (ev.Type == SelectionNotify && ev.Selection.Selection == atomClipboard && ev.Selection.Target == target) {
                    property = ev.Selection.Property;
                    return true;
                }
                HandleEvent(ref ev);
            }
            Thread.Sleep(5);
        }
        return false;
    }

    string? AtomName(nuint atom)
    {
        if (atom == 0) return null;
        nint ptr = XGetAtomName(display, atom);
        if (ptr == 0) return null;
        try {
            return Marshal.PtrToStringUTF8(ptr);
        } finally {
            XFree(ptr);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        commands.CompleteAdding();
        try { workerThread.Join(1000); } catch { }
        commands.Dispose();
        ready.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XSelectionClearEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public nint Display;
        public nuint Window;
        public nuint Selection;
        public nuint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XSelectionRequestEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public nint Display;
        public nuint Owner;
        public nuint Requestor;
        public nuint Selection;
        public nuint Target;
        public nuint Property;
        public nuint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XSelectionEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public nint Display;
        public nuint Requestor;
        public nuint Selection;
        public nuint Target;
        public nuint Property;
        public nuint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct XFixesSelectionNotifyEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public nint Display;
        public nuint Window;
        public int Subtype;
        public nuint Owner;
        public nuint Selection;
        public nuint Timestamp;
        public nuint SelectionTimestamp;
    }

    [StructLayout(LayoutKind.Explicit, Size = 192)]
    struct XEvent
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(0)] public XSelectionClearEvent SelectionClear;
        [FieldOffset(0)] public XSelectionRequestEvent SelectionRequest;
        [FieldOffset(0)] public XSelectionEvent Selection;
        [FieldOffset(0)] public XFixesSelectionNotifyEvent XFixesSelectionNotify;
    }

    [DllImport("libX11.so.6")] static extern nint XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);
    [DllImport("libX11.so.6")] static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] static extern nuint XCreateSimpleWindow(nint display, nuint parent, int x, int y, uint w, uint h, uint bw, nuint border, nuint bg);
    [DllImport("libX11.so.6")] static extern int XDestroyWindow(nint display, nuint w);
    [DllImport("libX11.so.6")] static extern nuint XInternAtom(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, bool onlyIfExists);
    [DllImport("libX11.so.6")] static extern nint XGetAtomName(nint display, nuint atom);
    [DllImport("libX11.so.6")] static extern int XPending(nint display);
    [DllImport("libX11.so.6")] static extern int XNextEvent(nint display, out XEvent ev);
    [DllImport("libX11.so.6")] static extern int XFlush(nint display);
    [DllImport("libX11.so.6")] static extern int XSync(nint display, bool discard);
    [DllImport("libX11.so.6")] static extern int XFree(nint data);
    [DllImport("libX11.so.6")] static extern int XSetSelectionOwner(nint display, nuint selection, nuint owner, nuint time);
    [DllImport("libX11.so.6")] static extern nuint XGetSelectionOwner(nint display, nuint selection);
    [DllImport("libX11.so.6")] static extern int XConvertSelection(nint display, nuint selection, nuint target, nuint property, nuint requestor, nuint time);
    [DllImport("libX11.so.6")] static extern int XDeleteProperty(nint display, nuint window, nuint property);
    [DllImport("libX11.so.6")] static extern int XGetWindowProperty(
        nint display, nuint window, nuint property, nint longOffset, nint longLength, bool delete, nuint reqType,
        out nuint actualType, out int actualFormat, out nint nitems, out nint bytesAfter, out nint prop);
    [DllImport("libX11.so.6", EntryPoint = "XChangeProperty")]
    static extern int XChangePropertyBytes(nint display, nuint window, nuint property, nuint type, int format, int mode, byte[] data, int nelements);
    [DllImport("libX11.so.6", EntryPoint = "XChangeProperty")]
    static extern int XChangePropertyAtoms(nint display, nuint window, nuint property, nuint type, int format, int mode, nuint[] data, int nelements);
    [DllImport("libX11.so.6")] static extern int XSendEvent(nint display, nuint window, bool propagate, nint eventMask, ref XEvent ev);
    [DllImport("libX11.so.6")] static extern uint XKeysymToKeycode(nint display, nuint keysym);

    [DllImport("libXfixes.so.3")] static extern int XFixesQueryExtension(nint display, out int eventBase, out int errorBase);
    [DllImport("libXfixes.so.3")] static extern void XFixesSelectSelectionInput(nint display, nuint window, nuint selection, nuint eventMask);

    [DllImport("libXtst.so.6")] static extern int XTestFakeKeyEvent(nint display, uint keycode, bool isPress, nuint delay);
}
