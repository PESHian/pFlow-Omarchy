namespace PFlow.Core;

/// W11: LibreOffice's first contact. Its accessibility bridge starts at the first accessibility request and then
/// knows no focus until LibreOffice reports a focus or caret event (the person clicks, types or switches windows):
/// accFocus is empty and no object says FOCUSED, so the first take in a fresh LibreOffice found no field and went
/// to History and the Copy card (W029 writer probe, LibreOffice 26.8). In a LibreOffice window whose accFocus gives
/// nothing, one breadth-first pass over the window's objects finds the field instead (Find); other apps keep
/// AccessibleWalk. When the pass at the take's start runs out of time, one more look at the take's end (LooksAgain).
public static class LibreOfficeField
{
    /// LibreOffice's program: Writer, Calc, Impress and their dialogs all run in it.
    public const string Program = "soffice.bin";
    /// MSAA roles the pass looks at but never opens: a menu bar, a menu, a menu item. Their items would use up the
    /// pass (the depth-first walk spent its whole budget in Writer's menu bar), and the field is never in one.
    public const int RoleMenuBar = 0x2, RoleMenu = 0xb, RoleMenuItem = 0xc;
    /// The most objects one pass looks at (a fresh Writer window has about 500 outside its menus).
    public const int Budget = 1500;

    public static bool Applies(string? program) => string.Equals(program, Program, StringComparison.OrdinalIgnoreCase);

    /// What a pass found: the field or null, whether the field was found by its caret (no object said FOCUSED),
    /// whether the deadline stopped the pass (then nothing is known), how many objects it looked at, why, and how many
    /// objects could not be read (gone while the pass ran: LibreOffice rebuilds parts of a window it is still starting).
    public readonly record struct Pass<T>(T? Field, bool ByCaret, bool Stopped, int Objects, string Why, int Unreadable = 0) where T : class
    {
        /// The pass did not see the whole window, so it could not say that nothing is focused: the deadline stopped it,
        /// or it found no field while some objects could not be read. Then nothing is known (LooksAgain may look again).
        public bool Unfinished => Stopped || (Field == null && Unreadable > 0);
    }
    public const string Focused = "a focused object", CaretInDocument = "the caret in the only document", NoDocument = "no document and nothing focused",
        NoCaret = "no caret in the document and nothing focused";

    /// Breadth first from the window's own object, never opening a menu bar, menu or menu item, at most `budget`
    /// objects, stopping when the deadline is over:
    /// - the first object that says FOCUSED is the field. Breadth first, a focused container comes before what is
    ///   inside it (Writer's find bar and toolbar boxes are focused containers, so those boxes are refused by the
    ///   field rules), and a focused object anywhere wins over the document's caret, however deep it sits;
    /// - with no FOCUSED object in the whole window: exactly one document (MSAA role 0xf) and exactly one object
    ///   inside it whose caret offset is 0 or more (the caret paragraph) is the field, found by its caret;
    /// - anything else, or the pass cut short: no field, with the reason.
    /// `caret` is the object's IAccessibleText caret offset, or null when it has none; it is asked only inside a document.
    /// A call that fails with an error `gone` accepts marks that one object unreadable: it is skipped and counted, a
    /// FOCUSED object elsewhere is still the field, but with nothing FOCUSED the pass is unfinished and finds no field.
    public static Pass<T> Find<T>(T window, Func<T, IReadOnlyList<T>?> children, Func<T, int> role, Func<T, int> state, Func<T, int?> caret,
        CallDeadline deadline, int budget = Budget, Func<Exception, bool>? gone = null) where T : class
    {
        var queue = new Queue<(T Node, bool InDocument)>(); queue.Enqueue((window, false));
        int objects = 0, documents = 0, carets = 0, unreadable = 0; T? caretObject = null;
        while (queue.Count > 0) {
            var (node, inDocument) = queue.Dequeue();
            if (deadline.Over) return new(null, false, true, objects, WeakFieldRule.TooSlow, unreadable);
            if (objects == budget) return new(null, false, false, objects, "more than " + budget + " objects", unreadable);
            objects++;
            bool document, hasCaret; IReadOnlyList<T>? list = null;
            try {
                int kind = role(node);
                if ((state(node) & WeakFieldRule.StateFocused) != 0) return new(node, false, false, objects, Focused, unreadable);
                document = kind == WeakFieldRule.RoleDocument;
                hasCaret = inDocument && caret(node) is >= 0;
                if (kind is not (RoleMenuBar or RoleMenu or RoleMenuItem)) {
                    if (deadline.Over) return new(null, false, true, objects, WeakFieldRule.TooSlow, unreadable);
                    list = children(node);
                }
            } catch (Exception error) when (gone?.Invoke(error) == true) { unreadable++; continue; }
            if (document) documents++;
            if (hasCaret) { carets++; caretObject = node; }
            if (list != null) foreach (var child in list) queue.Enqueue((child, inDocument || document));
        }
        if (unreadable > 0) return new(null, false, false, objects, unreadable + (unreadable == 1 ? " object" : " objects") + " could not be read and nothing focused", unreadable);
        if (documents != 1) return new(null, false, false, objects, documents == 0 ? NoDocument : documents + " documents and nothing focused");
        if (carets != 1) return new(null, false, false, objects, carets == 0 ? NoCaret : carets + " objects with a caret in the document and nothing focused");
        return new(caretObject, true, false, objects, CaretInDocument);
    }

    /// Where a look found the person: the front window, its process and its focused control (window handles as numbers).
    public readonly record struct Spot(long Window, long Process, long Control);

    /// The look at the take's start could not finish in a LibreOffice window (Pass.Unfinished: it ran out of time, or
    /// LibreOffice was still rebuilding the window it had just opened): one more look when the take ends, before
    /// delivery, stands in for it, and only at the very same window, process and focused control. Its answer becomes the
    /// target and delivery checks it as every target is checked. A start refused for any other reason, any other app,
    /// or anything moved: no second look (History and the card).
    public static bool LooksAgain(bool office, bool unfinished, Spot atStart, Spot now) =>
        office && unfinished && atStart.Window != 0 && atStart.Control != 0 && atStart == now;

    /// The take's end (InsertionTarget.AtTakeEnd): the spot first, from cheap calls, so another window is never read; then
    /// the look, whose answer must still be at that spot. Any error in the look keeps the start, so the words still reach
    /// History and the card (W11 review: an error that left here failed the take, and its recording was deleted before it
    /// was written down). `log` gets fixed words and the error's scrubbed reason.
    public static T AtTakeEnd<T>(bool office, bool unfinished, Spot atStart, T start, Func<Spot> now, Func<T> look, Func<T, Spot> spotOf, Action<string> log)
    {
        if (!office || !unfinished) return start;
        if (!LooksAgain(office, unfinished, atStart, now())) { log("look again skipped: another window, process or focused control; kept the start"); return start; }
        T again;
        try { again = look(); }
        catch (Exception error) { log("look again refused: " + PrivateLog.Reason(error)); return start; }
        if (LooksAgain(office, unfinished, atStart, spotOf(again))) return again;
        log("looked again: another window, process or focused control; kept the start"); return start;
    }
}
