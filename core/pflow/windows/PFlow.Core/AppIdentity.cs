namespace PFlow.Core;

/// Which pFlow a build is (W6). The release is the copy Setup installs and people use. Every other build, Debug or
/// Release, is pFlow Dev, which runs beside the installed pFlow and never touches it. Every name two copies could
/// share comes from here. The release names are the ones every release has used, byte for byte, so an update keeps
/// settings, History, launch at sign-in and the Installed apps row.
public sealed class AppIdentity
{
    /// The assembly metadata key the build writes (PFlow.App.csproj) and the packager reads (package-universal.py).
    public const string MetadataKey = "PFlowIdentity";

    public static readonly AppIdentity Release = new("release", "pFlow", "pFlow", "pFlow by Pesh", @"Local\pFlow-by-Pesh-Windows", "pFlow");
    public static readonly AppIdentity Dev = new("dev", "pFlow Dev", "pFlowDev", "pFlow by Pesh (Dev)", @"Local\pFlow-by-Pesh-Windows-Dev", null);

    AppIdentity(string kind, string dataFolder, string processName, string displayName, string instanceLock, string? installFolder)
    {
        Kind = kind; DataFolder = dataFolder; ProcessName = processName; DisplayName = displayName; InstanceLock = instanceLock; InstallFolder = installFolder;
    }

    /// The build's PFlowIdentity value: "release" or "dev".
    public string Kind { get; }
    public bool IsRelease => Kind == "release";
    /// The folder under %LOCALAPPDATA% that holds settings, History, the dictionary, templates and logs.
    public string DataFolder { get; }
    /// The program's file name without ".exe": the name Windows lists the running copy under.
    public string ProcessName { get; }
    public string Executable => ProcessName + ".exe";
    /// The name people see in the tray and Installed apps; the sign-in Run value and the shortcut carry it.
    public string DisplayName { get; }
    public string RunValue => DisplayName;
    public string Shortcut => DisplayName + ".lnk";
    /// The single-instance lock, and the signals copies of this same identity send each other.
    public string InstanceLock { get; }
    public string QuitSignal => InstanceLock + "-quit";
    public string OpenSettingsSignal => InstanceLock + "-settings";
    public string UninstallQuitSignal => InstanceLock + "-uninstall-quit";
    public string UninstallingLock => InstanceLock + "-uninstalling";
    /// The folder under %LOCALAPPDATA%\Programs that Setup installs into; null for pFlow Dev, which is never installed.
    public string? InstallFolder { get; }
    /// The Installed apps row (HKCU); null for pFlow Dev, which never writes one.
    public string? UninstallKey => IsRelease ? @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + DisplayName : null;

    // Only the release does these. pFlow Dev never writes an Installed apps row, never points launch at sign-in at
    // itself, never asks another pFlow to quit or takes over from one, and never installs an update.
    public bool RegistersUninstallEntry => IsRelease;
    public bool RepointsRunKey => IsRelease;
    public bool TakesOverOtherCopies => IsRelease;
    public bool InstallsUpdates => IsRelease;

    public string DataDirectory(string localAppData) => Path.Combine(localAppData, DataFolder);
    public string? InstallRoot(string localAppData) => InstallFolder == null ? null : Path.Combine(localAppData, "Programs", InstallFolder);

    /// The identity a build's PFlowIdentity metadata names. Only exactly "release" (set when the package build asks for
    /// it) is the release; anything else, missing included, is pFlow Dev.
    public static AppIdentity FromMetadata(string? value) => value == Release.Kind ? Release : Dev;

    /// What a dev build says when asked to uninstall or to install an update.
    public const string DevUninstall = "This is pFlow Dev, a test build. It is not installed, so there is nothing to remove. The installed pFlow was not changed.";
    public const string DevUpdate = "This is pFlow Dev, a test build. It does not install updates. The installed pFlow was not changed.";
}
