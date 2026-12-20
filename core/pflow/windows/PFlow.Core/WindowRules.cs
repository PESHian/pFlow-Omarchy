namespace PFlow.Core;

public static class WindowRules
{
    public const uint GuiInMenuMode = 0x00000004;
    public const uint GuiSystemMenuMode = 0x00000008;
    public const uint GuiPopupMenuMode = 0x00000010;
    public const int MsaaStateProtected = 0x20000000;

    public static string NormalizeBaseClass(string kind)
    {
        var parts = kind.Split('.');
        return parts.Length > 3 && parts[0].StartsWith("WindowsForms", StringComparison.Ordinal) && parts[2] == "app" ? parts[1] : kind;
    }

    public static bool IsElevated(int? ours, int? theirs) => ours is null || theirs is null || theirs > ours;

    public static bool HasOpenMenu(uint guiFlags, long menuOwner) =>
        menuOwner != 0 || (guiFlags & (GuiInMenuMode | GuiSystemMenuMode | GuiPopupMenuMode)) != 0;

    public static bool IsMsaaProtected(int state) => (state & MsaaStateProtected) != 0;
}
