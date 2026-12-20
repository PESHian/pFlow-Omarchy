namespace PFlow.Core;

/// W029 IMG: which of the clipboard's formats pFlow saves before its words go on (ClipboardLease), so the person's copy
/// can come back. Windows makes some formats from another one whenever an app asks (Microsoft's "Synthesized Clipboard
/// Formats" table) and lists them beside it: a picture's CF_BITMAP from its CF_DIB or CF_DIBV5, CF_TEXT and CF_OEMTEXT
/// from CF_UNICODETEXT, CF_METAFILEPICT from CF_ENHMETAFILE. Such a format is not saved while its source is listed:
/// Windows makes it again from the saved source once the copy is back. Saving it is never needed and can fail: CopyImage
/// refused the CF_BITMAP Windows rendered for a copied picture (error 6), so every paste ended in History and the Copy
/// card while a picture was on the clipboard (0.1.28). The sources (CF_DIB, CF_DIBV5, CF_UNICODETEXT, CF_ENHMETAFILE)
/// are always saved, so a picture, text or drawing keeps at least one format of its kind. CF_PALETTE is in the table too,
/// but Windows listed none for an 8-bit DIB on the test PC, so an app's own palette might not come back: it is saved like
/// every other format, or the paste is refused before anything changes (ClipboardLease).
public static class ClipboardFormats
{
    public const uint Text = 1, Bitmap = 2, MetafilePicture = 3, OemText = 7, Dib = 8, Palette = 9, UnicodeText = 13, EnhancedMetafile = 14, DibV5 = 17;

    /// The listed formats (EnumClipboardFormats' order) that pFlow saves, in the same order.
    public static List<uint> ToSave(IReadOnlyCollection<uint> listed) => [.. listed.Where(format => !MadeAgain(format, listed))];

    /// Windows makes `format` again from a listed source, which is always saved.
    static bool MadeAgain(uint format, IReadOnlyCollection<uint> listed) => format switch {
        Bitmap => listed.Contains(Dib) || listed.Contains(DibV5),
        Text or OemText => listed.Contains(UnicodeText),
        MetafilePicture => listed.Contains(EnhancedMetafile),
        _ => false,
    };
}
