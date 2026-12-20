using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PFlow.Core;
using PFlow.Linux.Insertion;
using PFlow.Linux.Platform;
using Tmds.DBus.Protocol;

namespace PFlow.Linux.UI;

public enum TrayVisualState
{
    Idle,
    Recording,
    Processing,
    Paused,
    Warning,
}

public sealed record TrayPixmap(int Width, int Height, byte[] Argb32NetworkOrder);

/// Pure-C# minimal RGBA8 PNG decoder (PNG32) producing network-byte-order ARGB32 pixmaps for
/// org.kde.StatusNotifierItem.IconPixmap without requiring GTK or GdkPixbuf.
internal static class TrayIconLoader
{
    public static TrayPixmap? LoadPngAsArgb32(string path)
    {
        if (!File.Exists(path)) return null;
        try {
            byte[] data = File.ReadAllBytes(path);
            return DecodePng(data);
        } catch {
            return null;
        }
    }

    internal static TrayPixmap? DecodePng(byte[] data)
    {
        if (data.Length < 33) return null;
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!data.AsSpan(0, 8).SequenceEqual(sig)) return null;

        int pos = 8;
        int width = 0, height = 0;
        byte bitDepth = 0, colorType = 0;
        using var idat = new MemoryStream();

        while (pos + 12 <= data.Length) {
            int len = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
            if (len < 0 || pos + 12 + len > data.Length) return null;
            string type = Encoding.ASCII.GetString(data, pos + 4, 4);
            int payloadStart = pos + 8;

            if (type == "IHDR" && len >= 13) {
                width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(payloadStart, 4));
                height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(payloadStart + 4, 4));
                bitDepth = data[payloadStart + 8];
                colorType = data[payloadStart + 9];
            } else if (type == "IDAT") {
                idat.Write(data, payloadStart, len);
            } else if (type == "IEND") {
                break;
            }
            pos = payloadStart + len + 4;
        }

        if (width <= 0 || height <= 0 || width > 512 || height > 512 || bitDepth != 8 || colorType is not (6 or 2)) {
            return null;
        }

        int bpp = colorType == 6 ? 4 : 3;
        int stride = width * bpp;
        idat.Position = 0;
        byte[] raw = new byte[height * (stride + 1)];
        using (var zlib = new ZLibStream(idat, CompressionMode.Decompress)) {
            int readTotal = 0;
            while (readTotal < raw.Length) {
                int n = zlib.Read(raw, readTotal, raw.Length - readTotal);
                if (n <= 0) break;
                readTotal += n;
            }
            if (readTotal != raw.Length) return null;
        }

        byte[] prev = new byte[stride];
        byte[] cur = new byte[stride];
        byte[] argb = new byte[width * height * 4];

        for (int y = 0; y < height; y++) {
            int srcOffset = y * (stride + 1);
            byte filter = raw[srcOffset];
            for (int x = 0; x < stride; x++) {
                byte val = raw[srcOffset + 1 + x];
                byte a = x >= bpp ? cur[x - bpp] : (byte)0;
                byte b = prev[x];
                byte c = x >= bpp ? prev[x - bpp] : (byte)0;
                cur[x] = filter switch {
                    0 => val,
                    1 => (byte)(val + a),
                    2 => (byte)(val + b),
                    3 => (byte)(val + ((a + b) >> 1)),
                    4 => (byte)(val + Paeth(a, b, c)),
                    _ => val,
                };
            }

            int dstRow = y * width * 4;
            for (int px = 0; px < width; px++) {
                int s = px * bpp;
                int d = dstRow + px * 4;
                argb[d] = bpp == 4 ? cur[s + 3] : (byte)255;
                argb[d + 1] = cur[s];
                argb[d + 2] = cur[s + 1];
                argb[d + 3] = cur[s + 2];
            }
            (prev, cur) = (cur, prev);
        }

        return new TrayPixmap(width, height, argb);
    }

    static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    public static TrayPixmap FallbackDot(byte r, byte g, byte b)
    {
        const int sz = 22;
        byte[] argb = new byte[sz * sz * 4];
        double mid = (sz - 1) / 2.0;
        for (int y = 0; y < sz; y++) {
            for (int x = 0; x < sz; x++) {
                double dist = Math.Sqrt((x - mid) * (x - mid) + (y - mid) * (y - mid));
                if (dist <= 8.5) {
                    int i = (y * sz + x) * 4;
                    argb[i] = 255;
                    argb[i + 1] = r;
                    argb[i + 2] = g;
                    argb[i + 3] = b;
                }
            }
        }
        return new TrayPixmap(sz, sz, argb);
    }
}

/// Session D-Bus org.kde.StatusNotifierItem + com.canonical.dbusmenu implementation for Waybar
/// (Omarchy/Hyprland) and GNOME AppIndicator (Debian 13).
public sealed class LinuxTray : IDisposable
{
    public const string SniObjectPath = "/StatusNotifierItem";
    public const string MenuObjectPath = "/MenuBar";
    public const string SniInterface = "org.kde.StatusNotifierItem";
    public const string WatcherService = "org.kde.StatusNotifierWatcher";
    public const string WatcherPath = "/StatusNotifierWatcher";
    public const string WatcherInterface = "org.kde.StatusNotifierWatcher";
    public const string MenuInterface = "com.canonical.dbusmenu";
    public const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    public const string IntrospectInterface = "org.freedesktop.DBus.Introspectable";

    public const int MenuIdCenterCapsule = 1;
    public const int MenuIdSettings = 2;
    public const int MenuIdHistory = 4;
    public const int MenuIdEnabled = 5;
    public const int MenuIdCancel = 6;
    public const int MenuIdQuit = 7;
    public const int MenuIdGnomeWarning = 8;

    readonly LinuxSessionKind session;
    readonly string iconThemePath;
    readonly string? dbusAddressOverride;
    readonly Dictionary<TrayVisualState, TrayPixmap> pixmaps = new();
    readonly object sync = new();

    DBusConnection? connection;
    IDisposable? watcherSubscription;
    string? busName;
    bool disposed;
    uint menuRevision = 1;

    TrayVisualState visualState = TrayVisualState.Idle;
    bool dictationEnabled = true;
    bool busy;
    GnomeInputSourceStatus? gnomeStatus;

    public string? BusName => busName;
    public bool WatcherRegistered { get; private set; }
    public TrayVisualState VisualState { get { lock (sync) return visualState; } }

    public event Action? CenterCapsuleRequested;
    public event Action? OpenSettingsRequested;
    public event Action? OpenHistoryRequested;
    public event Action<bool>? EnabledToggled;
    public event Action? CancelRequested;
    public event Action? QuitRequested;

    public LinuxTray(LinuxSessionKind session, string? appBaseDirectory = null, string? dbusAddress = null)
    {
        this.session = session;
        dbusAddressOverride = dbusAddress;
        string baseDir = appBaseDirectory ?? AppContext.BaseDirectory;
        string[] themeCandidates = [
            Path.Combine(baseDir, "Assets", "icons"),
            "/usr/share/icons",
        ];
        iconThemePath = themeCandidates.FirstOrDefault(Directory.Exists) ?? themeCandidates[0];
        LoadPixmaps(baseDir);
    }

    void LoadPixmaps(string baseDir)
    {
        string statusDir = Path.Combine(baseDir, "Assets", "icons", "hicolor", "48x48", "status");
        pixmaps[TrayVisualState.Idle] =
            TrayIconLoader.LoadPngAsArgb32(Path.Combine(statusDir, "dev.pesh.pflow-tray-idle.png"))
            ?? TrayIconLoader.LoadPngAsArgb32(Path.Combine(baseDir, "Assets", "pflow-linux-tray-48.png"))
            ?? TrayIconLoader.FallbackDot(0x3D, 0xFF, 0x85);
        pixmaps[TrayVisualState.Recording] =
            TrayIconLoader.LoadPngAsArgb32(Path.Combine(statusDir, "dev.pesh.pflow-tray-recording.png"))
            ?? TrayIconLoader.FallbackDot(0x3D, 0xFF, 0x85);
        pixmaps[TrayVisualState.Processing] =
            TrayIconLoader.LoadPngAsArgb32(Path.Combine(statusDir, "dev.pesh.pflow-tray-processing.png"))
            ?? TrayIconLoader.FallbackDot(0x52, 0xF0, 0xDD);
        pixmaps[TrayVisualState.Paused] =
            TrayIconLoader.LoadPngAsArgb32(Path.Combine(statusDir, "dev.pesh.pflow-tray-paused.png"))
            ?? TrayIconLoader.FallbackDot(0x7F, 0x96, 0xA6);
        pixmaps[TrayVisualState.Warning] =
            TrayIconLoader.LoadPngAsArgb32(Path.Combine(statusDir, "dev.pesh.pflow-tray-warning.png"))
            ?? TrayIconLoader.FallbackDot(0xFF, 0xBB, 0x66);
    }

    public async Task<bool> StartAsync(CancellationToken cancel)
    {
        string? addr = dbusAddressOverride ?? DBusAddress.Session;
        if (string.IsNullOrEmpty(addr)) return false;

        connection = new DBusConnection(addr);
        await connection.ConnectAsync().AsTask().WaitAsync(cancel);

        connection.AddMethodHandler(new SniHandler(this));
        connection.AddMethodHandler(new MenuHandler(this));

        string candidateName = $"org.kde.StatusNotifierItem-{Environment.ProcessId}-1";
        try {
            await connection.RequestNameAsync(candidateName, RequestNameOptions.None).WaitAsync(cancel);
            busName = candidateName;
        } catch {
            busName = connection.UniqueName;
        }

        // Re-register automatically if Waybar or gnome-shell-extension-appindicator restarts.
        try {
            watcherSubscription = await connection.AddMatchAsync(
                new MatchRule {
                    Type = MessageType.Signal,
                    Sender = "org.freedesktop.DBus",
                    Path = "/org/freedesktop/DBus",
                    Interface = "org.freedesktop.DBus",
                    Member = "NameOwnerChanged",
                },
                static (Message m, object? _) => {
                    var r = m.GetBodyReader();
                    return (Name: r.ReadString(), OldOwner: r.ReadString(), NewOwner: r.ReadString());
                },
                note => {
                    if (note.HasValue && note.Value.Name == WatcherService && !string.IsNullOrEmpty(note.Value.NewOwner)) {
                        _ = RegisterWithWatcherAsync(CancellationToken.None);
                    }
                }).AsTask().WaitAsync(cancel);
        } catch { }

        await RegisterWithWatcherAsync(cancel);
        return true;
    }

    public async Task<bool> RegisterWithWatcherAsync(CancellationToken cancel)
    {
        if (connection == null || string.IsNullOrEmpty(busName)) return false;
        try {
            var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: WatcherService,
                path: WatcherPath,
                @interface: WatcherInterface,
                signature: "s",
                member: "RegisterStatusNotifierItem");
            writer.WriteString(busName);
            var msg = writer.CreateMessage();
            await connection.CallMethodAsync(msg).WaitAsync(cancel);
            WatcherRegistered = true;
            return true;
        } catch {
            WatcherRegistered = false;
            return false;
        }
    }

    public void UpdateState(Phase phase, bool enabled, GnomeInputSourceStatus? gnome = null)
    {
        bool changed;
        lock (sync) {
            bool gnomeChanged = gnome != null && gnome != gnomeStatus;
            if (gnome != null) gnomeStatus = gnome;
            bool nextBusy = phase is Phase.Recording or Phase.Continuous or Phase.Processing or Phase.Inserting;
            bool needsGnomeSetup = session == LinuxSessionKind.GnomeWayland && (gnomeStatus == null || gnomeStatus.NeedsSetupBanner);
            TrayVisualState nextState = !enabled ? TrayVisualState.Paused
                : phase is Phase.Recording or Phase.Continuous ? TrayVisualState.Recording
                : phase is Phase.Processing or Phase.Inserting ? TrayVisualState.Processing
                : needsGnomeSetup ? TrayVisualState.Warning
                : TrayVisualState.Idle;

            changed = nextState != visualState || enabled != dictationEnabled || nextBusy != busy || gnomeChanged;
            visualState = nextState;
            dictationEnabled = enabled;
            busy = nextBusy;
            if (changed) menuRevision++;
        }

        if (changed) {
            EmitSniSignals();
            EmitMenuUpdated();
        }
    }

    internal string CurrentIconName()
    {
        lock (sync) {
            return visualState switch {
                TrayVisualState.Recording => "dev.pesh.pflow-tray-recording",
                TrayVisualState.Processing => "dev.pesh.pflow-tray-processing",
                TrayVisualState.Paused => "dev.pesh.pflow-tray-paused",
                TrayVisualState.Warning => "dev.pesh.pflow-tray-warning",
                _ => "dev.pesh.pflow-tray-idle",
            };
        }
    }

    internal string CurrentTitle()
    {
        lock (sync) {
            if (session == LinuxSessionKind.GnomeWayland) {
                return visualState switch {
                    TrayVisualState.Recording => "REC",
                    TrayVisualState.Processing => "…",
                    TrayVisualState.Warning => "pFlow !",
                    _ => "pFlow",
                };
            }
            return "pFlow";
        }
    }

    internal (string Title, string Description) CurrentTooltip()
    {
        lock (sync) {
            if (!dictationEnabled) return ("pFlow (Paused)", "Dictation is paused.");
            if (visualState == TrayVisualState.Recording) return ("pFlow · Listening", "Release your activation key to insert.");
            if (visualState == TrayVisualState.Processing) return ("pFlow · Finishing", "Recognizing speech locally.");
            if (session == LinuxSessionKind.GnomeWayland && (gnomeStatus == null || gnomeStatus.NeedsSetupBanner)) {
                string detail = gnomeStatus is { Available: true, IsAdded: true, IsActive: false }
                    ? "Switch back to pFlow Dictation in GNOME Input Sources."
                    : "Select pFlow Dictation in GNOME Input Sources.";
                return ("pFlow · Setup needed", detail);
            }
            return ("pFlow by Pesh", "Hold your activation key to dictate.");
        }
    }

    internal IReadOnlyList<MenuItemSpec> BuildMenuItems()
    {
        lock (sync) {
            var items = new List<MenuItemSpec>();
            if (session == LinuxSessionKind.GnomeWayland && (gnomeStatus == null || gnomeStatus.NeedsSetupBanner)) {
                items.Add(new(MenuIdGnomeWarning, "pFlow Dictation not active — Open Settings", Enabled: true, IsToggle: false, Checked: false));
            }
            if (session != LinuxSessionKind.GnomeWayland) {
                items.Add(new(MenuIdCenterCapsule, TrayMenu.CenterCapsule, Enabled: true, IsToggle: false, Checked: false));
            }
            items.Add(new(MenuIdSettings, TrayMenu.Settings, Enabled: true, IsToggle: false, Checked: false));
            items.Add(new(MenuIdHistory, TrayMenu.History, Enabled: true, IsToggle: false, Checked: false));
            items.Add(new(MenuIdEnabled, TrayMenu.Enabled, Enabled: true, IsToggle: true, Checked: dictationEnabled));
            if (busy) {
                items.Add(new(MenuIdCancel, TrayMenu.Cancel, Enabled: true, IsToggle: false, Checked: false));
            }
            items.Add(new(MenuIdQuit, TrayMenu.Quit, Enabled: true, IsToggle: false, Checked: false));
            return items;
        }
    }

    internal void HandleMenuClick(int id)
    {
        switch (id) {
            case MenuIdCenterCapsule: CenterCapsuleRequested?.Invoke(); break;
            case MenuIdSettings:
            case MenuIdGnomeWarning: OpenSettingsRequested?.Invoke(); break;
            case MenuIdHistory: OpenHistoryRequested?.Invoke(); break;
            case MenuIdEnabled:
                bool next;
                lock (sync) {
                    dictationEnabled = !dictationEnabled;
                    next = dictationEnabled;
                    visualState = next ? TrayVisualState.Idle : TrayVisualState.Paused;
                    menuRevision++;
                }
                EnabledToggled?.Invoke(next);
                EmitSniSignals();
                EmitMenuUpdated();
                break;
            case MenuIdCancel: CancelRequested?.Invoke(); break;
            case MenuIdQuit: QuitRequested?.Invoke(); break;
        }
    }

    void EmitSniSignals()
    {
        if (connection == null) return;
        foreach (string sig in new[] { "NewIcon", "NewTitle", "NewToolTip", "NewStatus" }) {
            try {
                var w = connection.GetMessageWriter();
                w.WriteSignalHeader(path: SniObjectPath, @interface: SniInterface, member: sig, signature: sig == "NewStatus" ? "s" : null);
                if (sig == "NewStatus") w.WriteString("Active");
                connection.TrySendMessage(w.CreateMessage());
            } catch { }
        }
    }

    void EmitMenuUpdated()
    {
        if (connection == null) return;
        try {
            uint rev;
            lock (sync) rev = menuRevision;
            var w = connection.GetMessageWriter();
            w.WriteSignalHeader(path: MenuObjectPath, @interface: MenuInterface, member: "LayoutUpdated", signature: "ui");
            w.WriteUInt32(rev);
            w.WriteInt32(0);
            connection.TrySendMessage(w.CreateMessage());
        } catch { }
    }

    TrayPixmap CurrentPixmap()
    {
        lock (sync) {
            return pixmaps.TryGetValue(visualState, out var px) ? px : pixmaps[TrayVisualState.Idle];
        }
    }

    internal sealed record MenuItemSpec(int Id, string Label, bool Enabled, bool IsToggle, bool Checked);

    sealed class SniHandler(LinuxTray owner) : IPathMethodHandler
    {
        static readonly byte[] IntrospectXml = Encoding.UTF8.GetBytes("""
            <node>
              <interface name="org.kde.StatusNotifierItem">
                <property name="Category" type="s" access="read"/>
                <property name="Id" type="s" access="read"/>
                <property name="Title" type="s" access="read"/>
                <property name="Status" type="s" access="read"/>
                <property name="WindowId" type="i" access="read"/>
                <property name="IconName" type="s" access="read"/>
                <property name="IconThemePath" type="s" access="read"/>
                <property name="IconPixmap" type="a(iiay)" access="read"/>
                <property name="OverlayIconName" type="s" access="read"/>
                <property name="AttentionIconName" type="s" access="read"/>
                <property name="ItemIsMenu" type="b" access="read"/>
                <property name="Menu" type="o" access="read"/>
                <property name="ToolTip" type="(sa(iiay)ss)" access="read"/>
                <method name="Activate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
                <method name="SecondaryActivate"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
                <method name="ContextMenu"><arg name="x" type="i" direction="in"/><arg name="y" type="i" direction="in"/></method>
                <method name="Scroll"><arg name="delta" type="i" direction="in"/><arg name="orientation" type="s" direction="in"/></method>
                <signal name="NewTitle"/>
                <signal name="NewIcon"/>
                <signal name="NewToolTip"/>
                <signal name="NewStatus"><arg name="status" type="s"/></signal>
              </interface>
            </node>
            """);

        public string Path => SniObjectPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var req = context.Request;
            string iface = req.InterfaceAsString ?? "";
            string member = req.MemberAsString ?? "";

            if (iface == IntrospectInterface && member == "Introspect") {
                var w = context.CreateReplyWriter("s");
                w.WriteString(Encoding.UTF8.GetString(IntrospectXml));
                context.Reply(w.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (iface == PropertiesInterface && member == "Get") {
                var r = req.GetBodyReader();
                string propIface = r.ReadString();
                string propName = r.ReadString();
                if (propIface != SniInterface && !string.IsNullOrEmpty(propIface)) {
                    context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", "Unknown interface");
                    return ValueTask.CompletedTask;
                }
                var w = context.CreateReplyWriter("v");
                if (!WritePropertyVariant(ref w, propName)) {
                    context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", $"Unknown property: {propName}");
                    return ValueTask.CompletedTask;
                }
                context.Reply(w.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (iface == PropertiesInterface && member == "GetAll") {
                var w = context.CreateReplyWriter("a{sv}");
                var dict = w.WriteDictionaryStart();
                foreach (string prop in new[] {
                    "Category", "Id", "Title", "Status", "WindowId",
                    "IconName", "IconThemePath", "IconPixmap",
                    "OverlayIconName", "AttentionIconName", "ItemIsMenu", "Menu", "ToolTip"
                }) {
                    w.WriteDictionaryEntryStart();
                    w.WriteString(prop);
                    WritePropertyVariant(ref w, prop);
                }
                w.WriteDictionaryEnd(dict);
                context.Reply(w.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (iface == SniInterface) {
                switch (member) {
                    case "Activate":
                    case "ContextMenu":
                        owner.OpenSettingsRequested?.Invoke();
                        context.Reply(context.CreateReplyWriter(null).CreateMessage());
                        return ValueTask.CompletedTask;
                    case "SecondaryActivate":
                        owner.OpenSettingsRequested?.Invoke();
                        context.Reply(context.CreateReplyWriter(null).CreateMessage());
                        return ValueTask.CompletedTask;
                    case "Scroll":
                        context.Reply(context.CreateReplyWriter(null).CreateMessage());
                        return ValueTask.CompletedTask;
                }
            }

            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }

        bool WritePropertyVariant(ref MessageWriter w, string name)
        {
            switch (name) {
                case "Category": w.WriteVariantString("ApplicationStatus"); return true;
                case "Id": w.WriteVariantString(LinuxAppIdentity.Release.AppId); return true;
                case "Title": w.WriteVariantString(owner.CurrentTitle()); return true;
                case "Status": w.WriteVariantString("Active"); return true;
                case "WindowId": w.WriteVariantInt32(0); return true;
                case "IconName": w.WriteVariantString(owner.CurrentIconName()); return true;
                case "IconThemePath": w.WriteVariantString(owner.iconThemePath); return true;
                case "OverlayIconName": w.WriteVariantString(""); return true;
                case "AttentionIconName": w.WriteVariantString(""); return true;
                case "ItemIsMenu": w.WriteVariantBool(false); return true;
                case "Menu": w.WriteVariantObjectPath(MenuObjectPath); return true;
                case "IconPixmap": {
                    var px = owner.CurrentPixmap();
                    w.WriteSignature("a(iiay)");
                    var arr = w.WriteArrayStart(DBusType.Struct);
                    w.WriteStructureStart();
                    w.WriteInt32(px.Width);
                    w.WriteInt32(px.Height);
                    w.WriteArray(px.Argb32NetworkOrder);
                    w.WriteArrayEnd(arr);
                    return true;
                }
                case "ToolTip": {
                    var (tipTitle, tipBody) = owner.CurrentTooltip();
                    w.WriteSignature("(sa(iiay)ss)");
                    w.WriteStructureStart();
                    w.WriteString(owner.CurrentIconName());
                    var emptyArr = w.WriteArrayStart(DBusType.Struct);
                    w.WriteArrayEnd(emptyArr);
                    w.WriteString(tipTitle);
                    w.WriteString(tipBody);
                    return true;
                }
                default:
                    return false;
            }
        }
    }

    sealed class MenuHandler(LinuxTray owner) : IPathMethodHandler
    {
        static readonly string IntrospectXml = """
            <node>
              <interface name="com.canonical.dbusmenu">
                <property name="Version" type="u" access="read"/>
                <property name="TextDirection" type="s" access="read"/>
                <property name="Status" type="s" access="read"/>
                <method name="GetLayout">
                  <arg name="parentId" type="i" direction="in"/>
                  <arg name="recursionDepth" type="i" direction="in"/>
                  <arg name="propertyNames" type="as" direction="in"/>
                  <arg name="revision" type="u" direction="out"/>
                  <arg name="layout" type="(ia{sv}av)" direction="out"/>
                </method>
                <method name="GetGroupProperties">
                  <arg name="ids" type="ai" direction="in"/>
                  <arg name="propertyNames" type="as" direction="in"/>
                  <arg name="properties" type="a(ia{sv})" direction="out"/>
                </method>
                <method name="GetProperty">
                  <arg name="id" type="i" direction="in"/>
                  <arg name="name" type="s" direction="in"/>
                  <arg name="value" type="v" direction="out"/>
                </method>
                <method name="Event">
                  <arg name="id" type="i" direction="in"/>
                  <arg name="eventId" type="s" direction="in"/>
                  <arg name="data" type="v" direction="in"/>
                  <arg name="timestamp" type="u" direction="in"/>
                </method>
                <method name="AboutToShow">
                  <arg name="id" type="i" direction="in"/>
                  <arg name="needUpdate" type="b" direction="out"/>
                </method>
                <signal name="LayoutUpdated">
                  <arg name="revision" type="u"/>
                  <arg name="parent" type="i"/>
                </signal>
              </interface>
            </node>
            """;

        public string Path => MenuObjectPath;
        public bool HandlesChildPaths => false;

        public ValueTask HandleMethodAsync(MethodContext context)
        {
            var req = context.Request;
            string iface = req.InterfaceAsString ?? "";
            string member = req.MemberAsString ?? "";

            if (iface == IntrospectInterface && member == "Introspect") {
                var w = context.CreateReplyWriter("s");
                w.WriteString(IntrospectXml);
                context.Reply(w.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (iface == PropertiesInterface && member == "Get") {
                var r = req.GetBodyReader();
                _ = r.ReadString();
                string prop = r.ReadString();
                var w = context.CreateReplyWriter("v");
                if (prop == "Version") w.WriteVariantUInt32(3);
                else if (prop == "TextDirection") w.WriteVariantString("ltr");
                else if (prop == "Status") w.WriteVariantString("normal");
                else {
                    context.ReplyError("org.freedesktop.DBus.Error.InvalidArgs", $"Unknown property: {prop}");
                    return ValueTask.CompletedTask;
                }
                context.Reply(w.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (iface == PropertiesInterface && member == "GetAll") {
                var w = context.CreateReplyWriter("a{sv}");
                var d = w.WriteDictionaryStart();
                w.WriteDictionaryEntryStart(); w.WriteString("Version"); w.WriteVariantUInt32(3);
                w.WriteDictionaryEntryStart(); w.WriteString("TextDirection"); w.WriteVariantString("ltr");
                w.WriteDictionaryEntryStart(); w.WriteString("Status"); w.WriteVariantString("normal");
                w.WriteDictionaryEnd(d);
                context.Reply(w.CreateMessage());
                return ValueTask.CompletedTask;
            }

            if (iface == MenuInterface) {
                switch (member) {
                    case "GetLayout": {
                        var r = req.GetBodyReader();
                        int parentId = r.ReadInt32();
                        var items = owner.BuildMenuItems();
                        uint rev;
                        lock (owner.sync) rev = owner.menuRevision;

                        var w = context.CreateReplyWriter("u(ia{sv}av)");
                        w.WriteUInt32(rev);
                        WriteLayoutNode(ref w, parentId, items);
                        context.Reply(w.CreateMessage());
                        return ValueTask.CompletedTask;
                    }
                    case "GetGroupProperties": {
                        var r = req.GetBodyReader();
                        int[] ids = r.ReadArrayOfInt32();
                        var items = owner.BuildMenuItems().ToDictionary(x => x.Id);
                        var w = context.CreateReplyWriter("a(ia{sv})");
                        var arr = w.WriteArrayStart(DBusType.Struct);
                        foreach (int id in ids) {
                            if (id == 0) {
                                w.WriteStructureStart();
                                w.WriteInt32(0);
                                var d = w.WriteDictionaryStart();
                                w.WriteDictionaryEntryStart(); w.WriteString("children-display"); w.WriteVariantString("submenu");
                                w.WriteDictionaryEnd(d);
                            } else if (items.TryGetValue(id, out var item)) {
                                w.WriteStructureStart();
                                w.WriteInt32(id);
                                WriteItemProps(ref w, item);
                            }
                        }
                        w.WriteArrayEnd(arr);
                        context.Reply(w.CreateMessage());
                        return ValueTask.CompletedTask;
                    }
                    case "AboutToShow": {
                        var w = context.CreateReplyWriter("b");
                        w.WriteBool(false);
                        context.Reply(w.CreateMessage());
                        return ValueTask.CompletedTask;
                    }
                    case "Event": {
                        var r = req.GetBodyReader();
                        int id = r.ReadInt32();
                        string eventId = r.ReadString();
                        if (eventId == "clicked") {
                            owner.HandleMenuClick(id);
                        }
                        context.Reply(context.CreateReplyWriter(null).CreateMessage());
                        return ValueTask.CompletedTask;
                    }
                    case "GetProperty": {
                        var r = req.GetBodyReader();
                        int id = r.ReadInt32();
                        string prop = r.ReadString();
                        var item = owner.BuildMenuItems().FirstOrDefault(x => x.Id == id);
                        var w = context.CreateReplyWriter("v");
                        if (item != null && prop == "label") w.WriteVariantString(item.Label);
                        else if (item != null && prop == "enabled") w.WriteVariantBool(item.Enabled);
                        else if (item != null && prop == "visible") w.WriteVariantBool(true);
                        else if (item != null && prop == "toggle-state") w.WriteVariantInt32(item.Checked ? 1 : 0);
                        else w.WriteVariantString("");
                        context.Reply(w.CreateMessage());
                        return ValueTask.CompletedTask;
                    }
                }
            }

            context.ReplyUnknownMethodError();
            return ValueTask.CompletedTask;
        }

        static void WriteLayoutNode(ref MessageWriter w, int parentId, IReadOnlyList<MenuItemSpec> items)
        {
            w.WriteStructureStart();
            w.WriteInt32(parentId);
            if (parentId == 0) {
                var d = w.WriteDictionaryStart();
                w.WriteDictionaryEntryStart(); w.WriteString("children-display"); w.WriteVariantString("submenu");
                w.WriteDictionaryEnd(d);
                var children = w.WriteArrayStart(DBusType.Variant);
                foreach (var item in items) {
                    w.WriteSignature("(ia{sv}av)");
                    w.WriteStructureStart();
                    w.WriteInt32(item.Id);
                    WriteItemProps(ref w, item);
                    var emptyChildren = w.WriteArrayStart(DBusType.Variant);
                    w.WriteArrayEnd(emptyChildren);
                }
                w.WriteArrayEnd(children);
            } else {
                var item = items.FirstOrDefault(x => x.Id == parentId);
                if (item != null) WriteItemProps(ref w, item);
                else {
                    var emptyD = w.WriteDictionaryStart();
                    w.WriteDictionaryEnd(emptyD);
                }
                var emptyChildren = w.WriteArrayStart(DBusType.Variant);
                w.WriteArrayEnd(emptyChildren);
            }
        }

        static void WriteItemProps(ref MessageWriter w, MenuItemSpec item)
        {
            var d = w.WriteDictionaryStart();
            w.WriteDictionaryEntryStart(); w.WriteString("label"); w.WriteVariantString(item.Label);
            w.WriteDictionaryEntryStart(); w.WriteString("enabled"); w.WriteVariantBool(item.Enabled);
            w.WriteDictionaryEntryStart(); w.WriteString("visible"); w.WriteVariantBool(true);
            if (item.IsToggle) {
                w.WriteDictionaryEntryStart(); w.WriteString("toggle-type"); w.WriteVariantString("checkmark");
                w.WriteDictionaryEntryStart(); w.WriteString("toggle-state"); w.WriteVariantInt32(item.Checked ? 1 : 0);
            }
            w.WriteDictionaryEnd(d);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { watcherSubscription?.Dispose(); } catch { }
        try { connection?.Dispose(); } catch { }
    }
}
