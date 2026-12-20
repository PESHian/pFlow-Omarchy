namespace PFlow.Core;

public enum BeforeCaret
{
    Unknown,
    Gap,
    NoGapAfter,
    Space,
    LineBreak
}

public sealed class CaretSpacing
{
    readonly object sync = new();
    long lastWindow;
    BeforeCaret state = BeforeCaret.Unknown;

    public BeforeCaret State { get { lock (sync) return state; } }

    public void OnWindowChanged(long window)
    {
        lock (sync) {
            if (window == lastWindow) return;
            lastWindow = window;
            state = BeforeCaret.Unknown;
        }
    }

    public void OnClick()
    {
        lock (sync) state = BeforeCaret.Unknown;
    }

    public static bool ClickInOwnWindow(IntPtr topWindow, ReadOnlySpan<IntPtr> ownWindows) =>
        topWindow != IntPtr.Zero && ownWindows.Contains(topWindow);

    /// A dead key (< 0), no character (0), more than one character (> 1), or a control/surrogate char gives null (Unknown).
    public static char? SingleTypedChar(int unicodeCount, ReadOnlySpan<char> chars) =>
        unicodeCount == 1 && chars.Length >= 1 && !char.IsControl(chars[0]) && !char.IsSurrogate(chars[0])
            ? chars[0]
            : null;

    public static bool IsModifierOnly(uint vk) =>
        vk is 0x10 or 0x11 or 0x12 or 0x14 or 0x5B or 0x5C or 0x90 or 0x91 or (>= 0xA0 and <= 0xA5);

    public void OnKeyDown(uint vk, bool ctrl, bool alt, bool win, char? typedChar)
    {
        lock (sync) {
            if (IsModifierOnly(vk)) return;
            if (ctrl || alt || win) { state = BeforeCaret.Unknown; return; }
            if (vk is 0x20 or 0x09) { state = BeforeCaret.Space; return; }
            if (vk == 0x0D) { state = BeforeCaret.LineBreak; return; }
            if (typedChar is char c && !char.IsControl(c) && !char.IsSurrogate(c)) {
                state = InsertionSpacing.ClassifyBefore(c);
                return;
            }
            state = BeforeCaret.Unknown;
        }
    }

    public void OnPasted(string pastedText, long window)
    {
        lock (sync) {
            lastWindow = window;
            if (string.IsNullOrEmpty(pastedText)) return;
            state = InsertionSpacing.ClassifyLast(pastedText);
        }
    }
}
