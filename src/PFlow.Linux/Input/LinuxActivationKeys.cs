using System.Globalization;

namespace PFlow.Linux.Input;

public sealed record LinuxActivationKey(string Id, string Name, uint EvdevCode);

/// Linux evdev key allowlist shared with pflow-keyd (F1-F24 and right-side modifiers only).
/// Plugs into PFlow.Core Seam #1 (IKeyCatalog) once fix/windows-0.1.46 merges.
public static class LinuxActivationKeys
{
    public const string DefaultId = "rightControl";

    public const uint KeyEsc = 1;
    public const uint KeyLeftShift = 42;
    public const uint KeyRightShift = 54;
    public const uint KeyCapsLock = 58;
    public const uint KeyF1 = 59;
    public const uint KeyF10 = 68;
    public const uint KeyF11 = 87;
    public const uint KeyF12 = 88;
    public const uint KeyRightCtrl = 97;
    public const uint KeySysRq = 99;
    public const uint KeyRightAlt = 100;
    public const uint KeyLeftMeta = 125;
    public const uint KeyRightMeta = 126;
    public const uint KeyF13 = 183;
    public const uint KeyF24 = 194;

    public static IReadOnlyList<LinuxActivationKey> Choices { get; } = Array.AsReadOnly<LinuxActivationKey>([
        new(DefaultId, "Right Ctrl", KeyRightCtrl),
        new("rightSuper", "Right Super", KeyRightMeta),
        new("rightAlt", "Right Alt", KeyRightAlt),
        new("f8", "F8", 66),
        new("f9", "F9", 67),
        new("f10", "F10", KeyF10),
        new("f11", "F11", KeyF11),
        new("f12", "F12", KeyF12),
    ]);

    public static IReadOnlyList<LinuxActivationKey> Offered(bool hasAltGr) =>
        Choices.Where(choice => Refusal(choice.EvdevCode, hasAltGr) == null).ToArray();

    public static bool IsAllowedEvdev(uint evdevCode, bool hasAltGr = false) => Refusal(evdevCode, hasAltGr) == null;

    public static string? Refusal(uint evdevCode, bool hasAltGr)
    {
        if (evdevCode == KeyRightCtrl || evdevCode == KeyRightMeta) return null;
        if (evdevCode == KeyRightAlt) {
            return hasAltGr
                ? "Your keyboard layout uses Right Alt as AltGr to type symbols like @ and \u20AC. Press another key."
                : null;
        }
        if (IsFunctionKey(evdevCode)) return null;

        return evdevCode switch {
            KeyEsc => "Escape is used by apps and dialogs, so it can't be your activation key. Press Right Ctrl, Right Super, or an F key.",
            KeyLeftMeta => "Your desktop uses Left Super for the launcher and shortcuts. Press Right Ctrl, Right Super, or an F key.",
            KeyLeftShift or KeyRightShift => "Shift types capitals and is part of many shortcuts. Press Right Ctrl, Right Super, or an F key.",
            KeyCapsLock => "Caps Lock turns capitals on and off. Press Right Ctrl, Right Super, or an F key.",
            KeySysRq => "Print Screen is used for screenshots. Press Right Ctrl, Right Super, or an F key.",
            _ => "Only Right Ctrl, Right Super, Right Alt, or an F key can be your activation key."
        };
    }

    public static LinuxActivationKey FromEvdev(uint evdevCode, bool hasAltGr = false)
    {
        string? refusal = Refusal(evdevCode, hasAltGr);
        if (refusal != null) throw new ArgumentException(refusal, nameof(evdevCode));
        return Choices.FirstOrDefault(choice => choice.EvdevCode == evdevCode)
            ?? new LinuxActivationKey($"linux:evdev:{evdevCode:X2}", Name(evdevCode), evdevCode);
    }

    public static LinuxActivationKey Resolve(string? id, bool hasAltGr = false)
    {
        if (string.IsNullOrWhiteSpace(id)) return Choices[0];

        var known = Choices.FirstOrDefault(choice => choice.Id == id);
        if (known != null) return Refusal(known.EvdevCode, hasAltGr) == null ? known : Choices[0];

        var parts = id.Split(':');
        if (parts is ["linux", "evdev", var hex] && hex.Length is >= 1 and <= 4 &&
            uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint code) &&
            Refusal(code, hasAltGr) == null) {
            return FromEvdev(code, hasAltGr);
        }
        return Choices[0];
    }

    public static string? MovedNote(string? fromId, bool hasAltGr = false)
    {
        if (fromId == "rightAlt" && hasAltGr) {
            return "Your keyboard layout uses Right Alt as AltGr to type symbols like @ and \u20AC, so your activation key is now Right Ctrl.";
        }
        return null;
    }

    public static string Name(uint evdevCode) => evdevCode switch {
        KeyRightCtrl => "Right Ctrl",
        KeyRightMeta => "Right Super",
        KeyRightAlt => "Right Alt",
        >= KeyF1 and <= KeyF10 => "F" + (evdevCode - KeyF1 + 1),
        KeyF11 => "F11",
        KeyF12 => "F12",
        >= KeyF13 and <= KeyF24 => "F" + (evdevCode - KeyF13 + 13),
        _ => $"Key 0x{evdevCode:X2}"
    };

    static bool IsFunctionKey(uint code) =>
        code is (>= KeyF1 and <= KeyF10) or KeyF11 or KeyF12 or (>= KeyF13 and <= KeyF24);
}
