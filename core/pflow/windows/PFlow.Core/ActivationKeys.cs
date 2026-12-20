namespace PFlow.Core;

public sealed record ActivationKey(string Id, string Name, uint VirtualKey, bool Extended = false, uint ScanCode = 0)
{
    public bool Matches(uint key, uint scan = 0, bool? extended = null) => ScanCode != 0 && scan != 0
        ? ScanCode == scan && (extended == null || Extended == extended)
        : VirtualKey == key && (extended == null || !Id.StartsWith("key:", StringComparison.Ordinal) || Extended == extended);
}

public static class ActivationKeys
{
    public const string DefaultId = "rightWindows";
    /// Every preset, Right Alt included; Settings lists `Offered`.
    public static IReadOnlyList<ActivationKey> Choices { get; } = Array.AsReadOnly<ActivationKey>([
        new(DefaultId, "Right Windows", 0x5C, true),
        new("rightControl", "Right Ctrl", 0xA3, true), new("leftControl", "Left Ctrl", 0xA2),
        new("rightAlt", "Right Alt", 0xA5, true), new("menu", "Menu / App", 0x5D, true),
        new("f8", "F8", 0x77), new("f9", "F9", 0x78), new("f10", "F10", 0x79),
        new("f11", "F11", 0x7A), new("f12", "F12", 0x7B)
    ]);
    /// The presets this PC can use, by the one rule (`Refusal`): Right Alt only when no keyboard layout has AltGr.
    public static IReadOnlyList<ActivationKey> Offered(bool altGr) => Choices.Where(choice => Refusal(choice.VirtualKey, altGr) == null).ToArray();
    /// Windows reported one specific keyboard key: not a mouse button, not the generic Shift/Ctrl/Alt codes, not
    /// Escape. FromEvent can name it; whether it can be the activation key is `Refusal`.
    public static bool IsKey(uint key) => key is >= 8 and <= 255 && key != 0x1B && key is not (0x10 or 0x11 or 0x12);
    const string Types = "That key types. Press one that doesn't, like Right Ctrl or an F key.";
    const string AltGr = "A keyboard layout on this PC uses Right Alt as AltGr to type symbols like @ and \u20AC. Press another key.";
    /// Why `key` cannot be the activation key, in one plain sentence; null when it can.
    /// Escape is reserved for dialogs and key selection; AltGr sends Left Ctrl with Right Alt.
    public static string? Refusal(uint key, bool altGr) => key switch {
        0x1B => "Escape cancels dialogs and key selection, so it can't start dictation. Press another key.",
        _ when !IsKey(key) => "Windows did not report a usable keyboard key. Try another key.",
        0xA5 => altGr ? AltGr : null,
        >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A or >= 0x60 and <= 0x6F or 0x08 or 0x09 or 0x0C or 0x0D or 0x20
            or >= 0x92 and <= 0x96 or >= 0xBA and <= 0xC2 or >= 0xDB and <= 0xDF or 0xE1 or 0xE2 or 0xE4 or 0xE7 => Types,
        >= 0x21 and <= 0x28 or 0x2D or 0x2E => "That key moves the cursor or edits text. Press another key.",
        0x14 => "Caps Lock turns capitals on and off. Press another key.",
        0x90 => "Num Lock switches the number keys. Press another key.",
        0xA0 or 0xA1 => "Shift types capitals and is part of many shortcuts. Press another key.",
        0x5B => "Windows uses Left Windows for Start and its shortcuts. Press another key.",
        >= 0x15 and <= 0x1A or >= 0x1C and <= 0x1F or 0xE5 or >= 0xF0 and <= 0xF5 => "That key switches the typing language or input method. Press another key.",
        >= 0xA6 and <= 0xAC => "That key controls the web browser. Press another key.",
        >= 0xAD and <= 0xAF => "That key controls the sound. Press another key.",
        >= 0xB0 and <= 0xB3 => "That key controls music and video. Press another key.",
        0x2C => "Windows uses Print Screen for screenshots. Press another key.",
        0x5F => "That key puts the PC to sleep. Press another key.",
        _ => null
    };
    /// The layout's Left Ctrl that AltGr sends just before Right Alt. In the keyboard hook Windows gives it scan code
    /// 0x21D, which no keyboard sends: it is part of AltGr, never a key of the person's own.
    public static bool AltGrControl(uint key, uint rawScan) => key == 0xA2 && rawScan == 0x21D;
    /// The line Settings shows once after pFlow moved a saved key (Preferences.FitActivationKey, Preferences.Validate):
    /// Right Alt on a PC with AltGr, or any other saved key the rule now refuses (a key 0.1.28 learned), named. Null
    /// for anything else: a key the rule allows, or a value that names no key.
    public static string? MovedNote(string? from)
    {
        if (from == "rightAlt") return "A keyboard layout on this PC uses Right Alt as AltGr to type symbols like @ and \u20AC, so your activation key is now Right Windows.";
        return Saved(from) is { } key && Refusal(key.VirtualKey, false) != null ? key.Name + " can no longer be your activation key, so it is now Right Windows." : null;
    }
    /// The key a saved value names (a preset or "key:VK:SCAN:EXT"), whatever the rule says of it; null when none.
    static ActivationKey? Saved(string? id)
    {
        if (Choices.FirstOrDefault(key => key.Id == id) is { } known) return known;
        var parts = id?.Split(':');
        return parts is ["key", var vk, var scan, var ext] && vk.Length == 2 && scan.Length == 2 && ext is "0" or "1"
            && uint.TryParse(vk, System.Globalization.NumberStyles.HexNumber, null, out uint code) && IsKey(code)
            && uint.TryParse(scan, System.Globalization.NumberStyles.HexNumber, null, out uint scanCode) ? FromEvent(code, scanCode, ext == "1") : null;
    }
    public static ActivationKey FromEvent(uint key, uint scan = 0, bool extended = false)
    {
        if (!IsKey(key)) throw new ArgumentException("Choose a keyboard key. Escape is kept for cancellation.");
        return Choices.FirstOrDefault(choice => choice.VirtualKey == key) ?? new($"key:{key:X2}:{scan & 255:X2}:{(extended ? 1 : 0)}", Name(key), key, extended, scan & 255);
    }
    /// A saved key: a preset or a learned key ("key:VK:SCAN:EXT") the rule allows. Anything else, a key the rule now
    /// refuses included, is Right Windows. `altGr` as in Refusal; saved settings are read without it, and the app fits
    /// a saved Right Alt to the PC once at start (Preferences.FitActivationKey).
    public static ActivationKey Resolve(string? id, bool altGr = false)
    {
        if (Choices.FirstOrDefault(key => key.Id == id) is { } known) return Refusal(known.VirtualKey, altGr) == null ? known : Choices[0];
        var parts = id?.Split(':');
        if (parts is ["key", var vk, var scan, var ext] && vk.Length == 2 && scan.Length == 2 && ext is "0" or "1" &&
            uint.TryParse(vk, System.Globalization.NumberStyles.HexNumber, null, out uint code) && Refusal(code, altGr) == null &&
            uint.TryParse(scan, System.Globalization.NumberStyles.HexNumber, null, out uint scanCode)) return FromEvent(code, scanCode, ext == "1");
        return Choices[0];
    }
    static string Name(uint key) => key switch {
        >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39 => ((char)key).ToString(),
        >= 0x70 and <= 0x87 => "F" + (key - 0x6F),
        0xA0 => "Left Shift", 0xA1 => "Right Shift", 0xA2 => "Left Ctrl", 0xA3 => "Right Ctrl", 0xA4 => "Left Alt", 0xA5 => "Right Alt",
        0x5B => "Left Windows", 0x5C => "Right Windows", 0x5D => "Menu / App", 0xB6 => "App 1", 0xB7 => "App 2",
        0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x20 => "Space", 0x14 => "Caps Lock", 0x2E => "Delete", _ => $"Key {key:X2}"
    };
}

public readonly record struct KeyRoute(TriggerAction Action = TriggerAction.None, bool Consume = false, ActivationKey? Replay = null);

// Tracks whether a suppressed down or replayed modifier still owns a physical up.
// Resetting dictation must not lose that ownership or start again during key-repeat.
public sealed class ActivationRouter
{
    static readonly uint[] modifiers = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];
    readonly Trigger trigger = new();
    bool blockedUntilUp, passUntilUp;
    volatile ActivationKey selected = ActivationKeys.Resolve(ActivationKeys.DefaultId);
    public ActivationKey Selected { get => selected; private set => selected = value; }
    public bool Enabled { get; private set; } = true;
    public bool Held => trigger.Down || blockedUntilUp || passUntilUp;
    public bool CanRebind => !Held && !trigger.Recording;
    public ActivationRouter(string? id = ActivationKeys.DefaultId) => Selected = ActivationKeys.Resolve(id);
    public void Select(string id)
    {
        var selected = ActivationKeys.Resolve(id);
        if (selected == Selected) return;
        if (!CanRebind) throw new InvalidOperationException("Finish or cancel recording, then release the activation key before changing it.");
        Selected = selected; trigger.Reset();
    }
    public TriggerAction SetEnabled(bool enabled)
    {
        if (enabled == Enabled) return TriggerAction.None;
        bool recording = trigger.Recording;
        Reset(); Enabled = enabled;
        return recording ? TriggerAction.Cancel : TriggerAction.None;
    }
    public void Reset()
    {
        if (trigger.Down && !trigger.Chord) blockedUntilUp = true;
        trigger.Reset();
    }
    public void ReplayFailed()
    {
        passUntilUp = false; blockedUntilUp = true; trigger.Reset();
    }
    /// `scan` is the hook's raw scan code: AltGr's own Left Ctrl (ActivationKeys.AltGrControl) is neither the activation
    /// key nor another key, so it passes untouched: no take starts, nothing is cancelled or replayed.
    public KeyRoute Process(uint key, bool down, bool injected, long time, Func<uint, bool> held, uint scan = 0, bool? extended = null)
    {
        if (injected || ActivationKeys.AltGrControl(key, scan)) return default;
        scan &= 255;
        bool selectedKey = Selected.Matches(key, scan, extended);
        if (selectedKey) {
            if (blockedUntilUp) { if (!down) blockedUntilUp = false; return new(Consume: true); }
            if (passUntilUp) {
                if (!down) { passUntilUp = false; if (trigger.Chord) trigger.Reset(); }
                return default;
            }
        }
        // A canceled/unsupported recording still owes the suppressed modifier to
        // a later real shortcut, until the physical activation key is released.
        if (blockedUntilUp && down && key != 0x1B) {
            blockedUntilUp = false; passUntilUp = true;
            return new(Replay: Selected);
        }
        if (!Enabled) return default;
        if (key == 0x1B && down) return default;
        if (selectedKey) {
            if (down && !trigger.Down && modifiers.Any(modifier => modifier != key && held(modifier))) {
                passUntilUp = true; return default;
            }
            if (!down && !trigger.Down) return default;
            return new(down ? trigger.Press(time) : trigger.Release(time), true);
        }
        if (down && trigger.Down && !trigger.Chord) {
            // Quick modifier shortcuts still replay. During a held take let the editor receive Enter and Shift.
            if (key is 0x0D or 0x10 or 0xA0 or 0xA1 && trigger.HeldForDictation(time)) return default;
            var action = trigger.OtherKey(); passUntilUp = true;
            return new(action, Replay: Selected);
        }
        return default;
    }
}
