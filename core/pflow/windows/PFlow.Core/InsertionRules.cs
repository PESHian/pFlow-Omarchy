namespace PFlow.Core;

public static class NoTypePlaces
{
    /// Window classes: the console host, Windows Terminal, the pseudo-console window, mintty (Git Bash, MSYS2,
    /// Cygwin), ConEmu, PuTTY; Remote Desktop's session window.
    static readonly string[] TerminalClasses = [
        "ConsoleWindowClass", "CASCADIA_HOSTING_WINDOW_CLASS", "PseudoConsoleWindow", "mintty", "VirtualConsoleClass", "PuTTY",
        "foot", "kitty", "ghostty", "com.mitchellh.ghostty", "org.gnome.Console", "org.gnome.Terminal", "org.gnome.Ptyxis",
        "org.kde.konsole", "konsole", "XTerm", "UXTerm", "URxvt", "Alacritty", "org.wezfurlong.wezterm"
    ];
    static readonly RemoteViewers? Viewers = RemoteViewers.Load();
    public static bool ViewerListAvailable => Viewers != null;
    /// Program names (no .exe).
    static readonly string[] TerminalPrograms = [
        "WindowsTerminal", "OpenConsole", "conhost", "mintty", "putty", "ConEmu", "ConEmu64", "alacritty", "wezterm-gui",
        "foot", "footclient", "kitty", "ghostty", "kgx", "gnome-terminal", "gnome-terminal-server", "konsole",
        "xterm", "uxterm", "urxvt", "rxvt", "st", "xfce4-terminal", "tilix", "terminator", "wezterm", "rio", "ptyxis"
    ];
    /// The element class of a terminal inside an app: xterm.js's input box (VS Code's terminal panel, web terminals).
    static readonly string[] TerminalElements = ["xterm-helper-textarea"];

    public const string Terminal = "pFlow couldn't paste here safely.";
    public const string Remote = "pFlow does not paste into remote desktop or virtual machine windows.";
    public const string Elevated = "That app runs as administrator, so Windows does not let pFlow type into it. Your words are in History.";

    /// The refusal for this window, its focused control, its program and the focused element's class, or null.
    public static string? Refusal(string windowClass, string focusedClass, string program, string? elementClass) =>
        Refusal(windowClass, focusedClass, program, elementClass, Viewers);

    internal static string? Refusal(string windowClass, string focusedClass, string program, string? elementClass, RemoteViewers? viewers)
    {
        bool Has(string[] list, string? value) => value != null && list.Contains(value, StringComparer.OrdinalIgnoreCase);
        if (viewers == null || viewers.Matches(windowClass, focusedClass, program)) return Remote;
        if (Has(TerminalClasses, windowClass) || Has(TerminalClasses, focusedClass) || Has(TerminalPrograms, program)) return Terminal;
        if (elementClass != null && elementClass.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(part => Has(TerminalElements, part))) return Terminal;
        return null;
    }
}

public static class WeakFieldRule
{
    public const int RoleText = 42, RoleDocument = 15;
    public const string TooSlow = "the app took too long to answer";
    public const int StateUnavailable = 0x1, StateFocused = 0x4, StateReadOnly = 0x40, StateFocusable = 0x100000, StateProtected = 0x20000000;
}

/// A total time limit for a run of calls into another app (each one a cross-process call on pFlow's UI
/// thread): once it is over, the caller stops and says it could not check, or refuses.
public sealed class CallDeadline(int milliseconds, Func<long>? clock = null)
{
    public const int Default = 300;
    readonly Func<long> now = clock ?? (() => Environment.TickCount64);
    long? end;
    public bool Over { get { long t = now(); end ??= t + milliseconds; return t > end; } }
    /// What is left of the limit, at least 1 ms while it is not over (a call's own timeout: SendMessageTimeout), 0 once over.
    public uint Remaining { get { long t = now(); end ??= t + milliseconds; return t > end ? 0 : (uint)Math.Max(1, end.Value - t); } }
    /// Starts the clock now (otherwise it starts at the first look).
    public CallDeadline Start() { _ = Over; return this; }
}

public static class AccessibleWalk
{
    /// The deepest descendant whose state says focused, at most `depth` levels and `budget` objects down,
    /// stopping when the deadline is over (then `stopped` is true and the result is null: nothing is known).
    public static T? FocusedBelow<T>(T parent, Func<T, IReadOnlyList<T>?> children, Func<T, bool> focused, CallDeadline deadline, out bool stopped, int depth = 8, int budget = 400) where T : class
    {
        stopped = false;
        var found = Walk(parent, children, focused, deadline, depth, ref budget, ref stopped);
        return stopped ? null : found;
    }

    static T? Walk<T>(T parent, Func<T, IReadOnlyList<T>?> children, Func<T, bool> focused, CallDeadline deadline, int depth, ref int budget, ref bool stopped) where T : class
    {
        if (depth <= 0 || budget <= 0) return null;
        if (deadline.Over) { stopped = true; return null; }
        var list = children(parent);
        if (list == null) return null;
        foreach (var child in list) {
            if (deadline.Over) { stopped = true; return null; }
            if (--budget <= 0) return null;
            if (focused(child)) return Walk(child, children, focused, deadline, depth - 1, ref budget, ref stopped) ?? (stopped ? null : child);
            if (Walk(child, children, focused, deadline, depth - 1, ref budget, ref stopped) is { } deeper) return deeper;
            if (stopped) return null;
        }
        return null;
    }
}

/// The person's own input, as a low-level keyboard or mouse hook sees it, between pFlow's selection of its own
/// words and the first key it sends: a key going down or a mouse button going down that no program sent. Never
/// the pointer moving, the wheel, a key or button coming up (the activation key's release ends the take), the
/// activation key itself (held or repeating), or input a program injected (pFlow's own keys among them).
public static class PersonInput
{
    public const int KeyDown = 0x100, SystemKeyDown = 0x104, LeftDown = 0x201, RightDown = 0x204, MiddleDown = 0x207, ExtraDown = 0x20B;
    public static bool Counts(int message, bool injected, bool activationKey) =>
        !injected && !activationKey && message is KeyDown or SystemKeyDown or LeftDown or RightDown or MiddleDown or ExtraDown;
}

/// Windows' own input panels on screen: an input method's candidate or prediction list, the emoji panel (Win+.),
/// clipboard history (Win+V), voice typing. All are windows of Windows' text input host (TextInputHost), hidden
/// (cloaked) while closed. The touch keyboard is one too, but wide (a third of the screen or more): it is not a
/// panel the person is choosing in, and counting it would refuse every take on a tablet.
public static class InputPanels
{
    public static bool Counts(bool textInputHost, bool visible, bool cloaked, int width, int height, int screenWidth) =>
        textInputHost && visible && !cloaked && width > 0 && height > 0 && screenWidth > 0 && width * 3 < screenWidth;
}
