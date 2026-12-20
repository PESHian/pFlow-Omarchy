namespace PFlow.Core;

public enum DeliveryRefusal
{
    Password,
    TerminalOrRemote,
    FocusChanged,
    KeysBlocked,
    ClipboardUnavailable,
    Composing,
    NotEditable
}

public enum DeliveryCard
{
    CopyOnly,
    ClipboardPaste,
    ClickAndPaste
}

public sealed record DeliveryFacts(
    long KeyDownApp,
    long? KeyDownWindow,
    long FrontApp,
    long? FrontWindow,
    bool Password = false,
    string? TerminalOrRemoteReason = null,
    bool Elevated = false,
    bool AccessibilityOff = false,
    bool KeysStillHeld = false,
    bool ClipboardUnavailable = false,
    bool Composing = false,
    bool? FieldEditable = null,
    bool MenuOpen = false);

public sealed record DeliveryDecision(
    bool ShouldSend,
    DeliveryRefusal? Refusal = null,
    DeliveryCard? Card = null,
    string? Status = null,
    bool PutWordsOnClipboard = false)
{
    public static readonly DeliveryDecision Send = new(true);
}

public static class Delivery
{
    public const int KeyWaitLimitMs = 2000;
    public const int CaretReadLimitMs = 150;
    public const string PressPaste = "Press Ctrl+V";
    public const string ClickAndPaste = "Click where you want it and press Ctrl+V";
    public const string PasswordStatus = "Dictation is off in password fields. Your words are in History.";
    public const string FocusChangedStatus = "Focus changed. Your words are on your clipboard. Press Ctrl+V.";
    public const string KeysHeldStatus = "A key stayed held, so pFlow could not paste. Press Ctrl+V.";
    public const string KeysBlockedStatus = "Windows blocked keyboard input. Press Ctrl+V.";
    public const string ClipboardStatus = "The clipboard could not be saved. Your text is in History.";
    public const string ComposingStatus = "You were still writing with an input method. Press Ctrl+V.";
    public const string MenuOpenStatus = "A menu was open. Click where you want it and press Ctrl+V.";
    public const string NotEditableStatus = "That box cannot take text right now. Click where you want it and press Ctrl+V.";

    public static DeliveryDecision Decide(DeliveryFacts facts)
    {
        if (facts.Password)
            return Refuse(DeliveryRefusal.Password, DeliveryCard.CopyOnly, PasswordStatus, putWords: false);

        if (!string.IsNullOrEmpty(facts.TerminalOrRemoteReason))
            return Refuse(DeliveryRefusal.TerminalOrRemote, DeliveryCard.CopyOnly, facts.TerminalOrRemoteReason, putWords: false);

        bool canUseClipboard = !facts.ClipboardUnavailable;

        if (WindowChanged(facts))
            return FocusChanged(canUseClipboard);

        if (facts.Elevated || facts.AccessibilityOff || facts.KeysStillHeld) {
            string status = facts.Elevated ? NoTypePlaces.Elevated : facts.KeysStillHeld ? KeysHeldStatus : KeysBlockedStatus;
            return Refuse(DeliveryRefusal.KeysBlocked, canUseClipboard ? DeliveryCard.ClipboardPaste : DeliveryCard.CopyOnly,
                status, putWords: canUseClipboard);
        }

        if (facts.ClipboardUnavailable)
            return Refuse(DeliveryRefusal.ClipboardUnavailable, DeliveryCard.CopyOnly, ClipboardStatus, putWords: false);

        if (facts.Composing)
            return Refuse(DeliveryRefusal.Composing, DeliveryCard.ClipboardPaste, ComposingStatus, putWords: true);

        if (facts.FieldEditable == false || facts.MenuOpen) {
            string status = facts.MenuOpen ? MenuOpenStatus : NotEditableStatus;
            return Refuse(DeliveryRefusal.NotEditable, DeliveryCard.ClickAndPaste, status, putWords: true);
        }

        return DeliveryDecision.Send;
    }

    public static bool ShouldKeepOnRefusal(DeliveryDecision decision, bool keepClipboard) =>
        decision.PutWordsOnClipboard || (keepClipboard && decision.Refusal != DeliveryRefusal.ClipboardUnavailable);

    public static DeliveryDecision FocusChanged(bool clipboardAvailable) =>
        Refuse(DeliveryRefusal.FocusChanged, clipboardAvailable ? DeliveryCard.ClipboardPaste : DeliveryCard.CopyOnly,
            clipboardAvailable ? FocusChangedStatus : "Focus changed. Your text is in History.", putWords: clipboardAvailable);

    public static DeliveryDecision SendFailed(bool clipboardAvailable = true) =>
        Refuse(DeliveryRefusal.KeysBlocked, clipboardAvailable ? DeliveryCard.ClipboardPaste : DeliveryCard.CopyOnly,
            clipboardAvailable ? KeysBlockedStatus : "Windows blocked keyboard input. Copy your words from the card.", putWords: clipboardAvailable);

    static bool WindowChanged(DeliveryFacts f)
    {
        if (f.FrontApp != f.KeyDownApp) return true;
        if (f.KeyDownWindow is > 0 && f.FrontWindow is > 0 && f.KeyDownWindow != f.FrontWindow) return true;
        return false;
    }

    static DeliveryDecision Refuse(DeliveryRefusal refusal, DeliveryCard card, string status, bool putWords) =>
        new(false, refusal, card, status, putWords);
}
