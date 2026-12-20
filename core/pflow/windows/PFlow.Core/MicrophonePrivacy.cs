namespace PFlow.Core;

public static class MicrophonePrivacy
{
    public const string SettingsUri = "ms-settings:privacy-microphone";
    public static string BlockedMessage => SettingsCopy.Shared.Speech.MicBlockedLine("Windows");
    public static string OpenSettingsLabel => SettingsCopy.Shared.Speech.OpenSettings;

    // True when Windows privacy settings or Group Policy deny desktop apps microphone access.
    public static bool IsBlocked(int? policyForce, params string?[] consentValues)
        => policyForce == 2
           || consentValues.Any(v => string.Equals(v, "Deny", StringComparison.OrdinalIgnoreCase));
}
