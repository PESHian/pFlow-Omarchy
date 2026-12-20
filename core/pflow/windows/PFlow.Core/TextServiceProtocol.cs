using System.Buffers.Binary;
using System.Text;

namespace PFlow.Core;

[Flags]
public enum TextServiceFocusFlags : uint
{
    None = 0,
    HasDoc = 1u << 0,
    HasCtx = 1u << 1,
    CanCompose = 1u << 2,
    IsPassword = 1u << 3,
    HasSelection = 1u << 4,
    OtherComposing = 1u << 5,
    ReadOnly = 1u << 6,
    HasFocus = 1u << 7
}

[Flags]
public enum TextServiceAckFlags : uint
{
    None = 0,
    Ok = 1u << 0,
    Composing = 1u << 1,
    Cleared = 1u << 2,
    Leftover = 1u << 3
}

public enum TextServiceMessageType : ushort
{
    Focus = 1,
    Ack = 2,
    Terminated = 3,
    Mark = 10,
    Clear = 11,
    QueryFocus = 12
}

public readonly record struct TextServiceFocusReport(long WindowHandle, uint ProcessId, TextServiceFocusFlags Flags, long ReceivedAtMs, uint ContextId = 0)
{
    public bool CanCompose => (Flags & TextServiceFocusFlags.CanCompose) != 0;
    public bool IsPassword => (Flags & TextServiceFocusFlags.IsPassword) != 0;
    public bool HasSelection => (Flags & TextServiceFocusFlags.HasSelection) != 0;
    public bool OtherComposing => (Flags & TextServiceFocusFlags.OtherComposing) != 0;
    public bool ReadOnly => (Flags & TextServiceFocusFlags.ReadOnly) != 0;
    public bool HasFocus => (Flags & TextServiceFocusFlags.HasFocus) != 0;
}

public readonly record struct TextServiceFocusHit(long ConnectionId, TextServiceFocusReport Report);

public readonly record struct TextServiceAck(ulong TakeToken, uint Sequence, TextServiceAckFlags Flags, uint CharCount)
{
    public bool Ok => (Flags & TextServiceAckFlags.Ok) != 0;
    public bool Composing => (Flags & TextServiceAckFlags.Composing) != 0;
    public bool Cleared => (Flags & TextServiceAckFlags.Cleared) != 0;
    public bool Leftover => (Flags & TextServiceAckFlags.Leftover) != 0;
}

public readonly record struct TextServiceTerminated(ulong TakeToken, uint Sequence, TextServiceAckFlags Flags)
{
    public bool Leftover => (Flags & TextServiceAckFlags.Leftover) != 0;
}

public interface ILiveTextChannel
{
    bool IsRegistered { get; }
    TextServiceFocusHit? QueryFocus(uint pid, long hwnd, int waitMs = 60);
    bool SendMark(long connectionId, ulong token, uint sequence, string text);
    bool SendClear(long connectionId, ulong token, uint sequence);
    event Action<long, TextServiceFocusReport>? FocusReceived;
    event Action<long, TextServiceAck>? AckReceived;
    event Action<long, TextServiceTerminated>? TerminatedReceived;
    event Action<long>? ClientDisconnected;
}

public readonly record struct DecodedTextServiceFrame(
    TextServiceMessageType Type,
    TextServiceFocusReport? Focus = null,
    TextServiceAck? Ack = null,
    TextServiceTerminated? Terminated = null);

/// Versioned, bounded binary wire codec for the Windows TSF text service (protocol v1).
public static class TextServiceProtocol
{
    public const ushort Version = 1;
    public const int MaxFrameBytes = 8192;
    public const int MaxMarkUtf8Bytes = MaxFrameBytes - 18;

    public static string PipeName(string userSid, uint sessionId) =>
        $"pflow-live-v1-{userSid}-{sessionId}";

    public static string WakeEventName(string userSid, uint sessionId, uint integrityRid) =>
        $"Local\\pflow-live-wake-v1-{userSid}-{sessionId}-{integrityRid}";

    public static bool SameUserSid(string? expectedSid, string? actualSid) =>
        !string.IsNullOrWhiteSpace(expectedSid)
        && string.Equals(expectedSid, actualSid, StringComparison.OrdinalIgnoreCase);

    public static byte[]? EncodeMark(ulong takeToken, uint sequence, string text)
    {
        if (takeToken == 0) return null;
        byte[] utf8 = Encoding.UTF8.GetBytes(text ?? "");
        if (utf8.Length > MaxMarkUtf8Bytes) return null;
        int bodyLen = 18 + utf8.Length;
        byte[] frame = new byte[4 + bodyLen];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)bodyLen);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), (ushort)TextServiceMessageType.Mark);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(8, 8), takeToken);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16, 4), sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(20, 2), (ushort)utf8.Length);
        utf8.CopyTo(frame.AsSpan(22));
        return frame;
    }

    public static byte[] EncodeClear(ulong takeToken, uint sequence)
    {
        byte[] frame = new byte[4 + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), (ushort)TextServiceMessageType.Clear);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(8, 8), takeToken);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16, 4), sequence);
        return frame;
    }

    public static byte[] EncodeQueryFocus(ulong requestId)
    {
        byte[] frame = new byte[4 + 12];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), 12u);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), Version);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), (ushort)TextServiceMessageType.QueryFocus);
        BinaryPrimitives.WriteUInt64LittleEndian(frame.AsSpan(8, 8), requestId);
        return frame;
    }

    public static bool ValidFrameLength(uint bodyLen) => bodyLen >= 4 && bodyLen <= MaxFrameBytes;

    public static bool TryDecodeBody(ReadOnlySpan<byte> body, long nowMs, out DecodedTextServiceFrame frame)
    {
        frame = default;
        if (body.Length < 4 || body.Length > MaxFrameBytes) return false;
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(body[0..2]);
        if (version != Version) return false;
        var type = (TextServiceMessageType)BinaryPrimitives.ReadUInt16LittleEndian(body[2..4]);
        switch (type) {
            case TextServiceMessageType.Focus:
                if (body.Length != 24) return false;
                long hwnd = unchecked((long)BinaryPrimitives.ReadUInt64LittleEndian(body[4..12]));
                uint pid = BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]);
                var flags = (TextServiceFocusFlags)BinaryPrimitives.ReadUInt32LittleEndian(body[16..20]);
                uint contextId = BinaryPrimitives.ReadUInt32LittleEndian(body[20..24]);
                frame = new DecodedTextServiceFrame(type, Focus: new TextServiceFocusReport(hwnd, pid, flags, nowMs, contextId));
                return true;

            case TextServiceMessageType.Ack:
                if (body.Length != 24) return false;
                ulong ackToken = BinaryPrimitives.ReadUInt64LittleEndian(body[4..12]);
                uint ackSeq = BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]);
                var ackFlags = (TextServiceAckFlags)BinaryPrimitives.ReadUInt32LittleEndian(body[16..20]);
                uint chars = BinaryPrimitives.ReadUInt32LittleEndian(body[20..24]);
                frame = new DecodedTextServiceFrame(type, Ack: new TextServiceAck(ackToken, ackSeq, ackFlags, chars));
                return true;

            case TextServiceMessageType.Terminated:
                if (body.Length != 20) return false;
                ulong termToken = BinaryPrimitives.ReadUInt64LittleEndian(body[4..12]);
                uint termSeq = BinaryPrimitives.ReadUInt32LittleEndian(body[12..16]);
                var termFlags = (TextServiceAckFlags)BinaryPrimitives.ReadUInt32LittleEndian(body[16..20]);
                frame = new DecodedTextServiceFrame(type, Terminated: new TextServiceTerminated(termToken, termSeq, termFlags));
                return true;

            default:
                return false;
        }
    }
}

/// Pure per-take token, sequence, stale/replay rejection, and coalescing queue (newest replaces pending).
public sealed class LiveChannelTracker
{
    public ulong ActiveToken { get; private set; }
    public uint LastSentSeq { get; private set; }
    public uint LastAckedSeq { get; private set; }
    public bool LeftoverReported { get; private set; }
    public string? PendingText { get; private set; }
    public uint PendingSeq { get; private set; }

    public void BeginTake(ulong takeToken)
    {
        if (takeToken == 0) throw new ArgumentOutOfRangeException(nameof(takeToken));
        ActiveToken = takeToken;
        LastSentSeq = 0;
        LastAckedSeq = 0;
        LeftoverReported = false;
        PendingText = null;
        PendingSeq = 0;
    }

    public uint NextSequence()
    {
        LastSentSeq++;
        return LastSentSeq;
    }

    /// Replaces any older unsent update so the channel never builds a backlog.
    public uint EnqueueUpdate(string text)
    {
        uint seq = NextSequence();
        PendingText = text;
        PendingSeq = seq;
        return seq;
    }

    public bool TryTakePending(out uint seq, out string text)
    {
        if (PendingText != null) {
            seq = PendingSeq;
            text = PendingText;
            PendingText = null;
            return true;
        }
        seq = 0;
        text = "";
        return false;
    }

    public bool AcceptAck(TextServiceAck ack)
    {
        if (ActiveToken == 0 || ack.TakeToken != ActiveToken) return false;
        if (ack.Sequence == 0 || ack.Sequence <= LastAckedSeq || ack.Sequence > LastSentSeq) return false;
        LastAckedSeq = ack.Sequence;
        if (ack.Leftover) LeftoverReported = true;
        return true;
    }

    public bool AcceptTerminated(TextServiceTerminated term)
    {
        if (ActiveToken == 0 || term.TakeToken != ActiveToken) return false;
        if (term.Leftover) LeftoverReported = true;
        return true;
    }

    public void EndTake()
    {
        ActiveToken = 0;
        PendingText = null;
        PendingSeq = 0;
    }
}

/// Pure registration/update check: enforces 64-bit ProgramFilesDir root, protocol version, and SHA-256.
public static class TextServiceInstallPolicy
{
    public const string Clsid = "{6B7E52C4-3D1A-4A8F-9C22-8F01B4D7A101}";
    public const string ClsidSubKey = @"SOFTWARE\Classes\CLSID\{6B7E52C4-3D1A-4A8F-9C22-8F01B4D7A101}";
    public const string InprocSubKey = ClsidSubKey + @"\InprocServer32";
    public const string CtfTipSubKey = @"SOFTWARE\Microsoft\CTF\TIP\{6B7E52C4-3D1A-4A8F-9C22-8F01B4D7A101}";
    public const string ShaValueName = "Sha256";
    public const string ProtocolVersionValueName = "ProtocolVersion";
    public const string SetupStubFileName = "pFlowTextServiceSetup.exe";
    public const string HelperFileName = "pFlowTextServiceHelper.exe";
    public const string RemovalKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\pFlowTextService";
    public static string RemovalCommand(string helper) => $"\"{helper}\" {HelperUnregisterArg}";
    public const string HelperUnregisterArg = "--unregister";

    public static bool IsValidProgramFilesPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string p = path.Trim();
        if (p.Length < 4 || p.Contains("..", StringComparison.Ordinal) || p.Contains('/', StringComparison.Ordinal))
            return false;
        char drive = p[0];
        bool asciiLetter = (drive >= 'A' && drive <= 'Z') || (drive >= 'a' && drive <= 'z');
        return asciiLetter && p[1] == ':' && p[2] == '\\';
    }

    public static string AppRoot(string programFilesDir) =>
        programFilesDir.TrimEnd('\\') + @"\pFlow";

    public static string MachineRoot(string programFilesDir) =>
        AppRoot(programFilesDir) + @"\TextService";

    public static string HelperPath(string programFilesDir) =>
        AppRoot(programFilesDir) + @"\" + HelperFileName;

    public static bool MatchesCompiledHash(string? actualSha256, string? expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(actualSha256) || string.IsNullOrWhiteSpace(expectedSha256)) return false;
        string a = actualSha256.Trim();
        string b = expectedSha256.Trim();
        return a.Length == 64 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnderTrustedRoot(string? dllPath, string? trustedRoot)
    {
        if (string.IsNullOrWhiteSpace(dllPath) || string.IsNullOrWhiteSpace(trustedRoot)) return false;
        if (dllPath.Contains("..", StringComparison.Ordinal)) return false;
        string normPath = dllPath.Replace('/', '\\').TrimEnd('\\');
        string normRoot = trustedRoot.Replace('/', '\\').TrimEnd('\\') + "\\";
        return normPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUsableRegistration(
        bool registered,
        string? registeredDllPath,
        bool registeredFileExists,
        string trustedRoot,
        uint registeredProtocolVersion) =>
        registered
        && registeredFileExists
        && registeredProtocolVersion == TextServiceProtocol.Version
        && IsUnderTrustedRoot(registeredDllPath, trustedRoot);

    public static bool NeedsRegistration(
        bool registered,
        string? registeredDllPath,
        bool registeredFileExists,
        string? registeredSha256,
        string expectedSha256,
        string trustedRoot,
        uint registeredProtocolVersion = TextServiceProtocol.Version,
        bool helperExists = true)
    {
        if (!IsUsableRegistration(registered, registeredDllPath, registeredFileExists, trustedRoot, registeredProtocolVersion))
            return true;
        if (!helperExists) return true;
        if (!MatchesCompiledHash(registeredSha256, expectedSha256)) return true;
        return false;
    }

    public static string VersionedFolderName(string sha256)
    {
        string clean = (sha256 ?? "").Trim().ToLowerInvariant();
        return clean.Length >= 12 ? clean[..12] : (clean.Length > 0 ? clean : "v1");
    }
}
