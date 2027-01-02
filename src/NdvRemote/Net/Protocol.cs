using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace NdvRemote.Net;

/// <summary>Loại gói tin. Mỗi gói: 4 byte độ dài (gồm cả byte loại), 1 byte loại, rồi nội dung.</summary>
internal enum Msg : byte
{
    // Bắt tay
    Challenge = 1, Login, LoginResult,
    // Máy bị điều khiển -> máy điều khiển
    VideoConfig = 10, VideoFrame, Cursor, Status, Bye,
    // Máy điều khiển -> máy bị điều khiển
    FrameAck = 30, MouseMove, MouseButton, MouseWheel, Key, ReleaseAll, Quality,
    // Hai chiều
    Ping = 50, Pong, Clipboard,
    // Hai chiều: tin nhắn và chuyển file (từ bản 0.4.0, bản cũ hơn bỏ qua các gói này)
    PeerReady = 60, Chat, PickFiles,
    FileOffer, FileEntry, FileData, FileDone, FileAbort, // bên gửi -> bên nhận
    FileAccept, FileAck, FileSaved, FileStop,            // bên nhận -> bên gửi
    ImageStart, ImageData, ImageAck,                     // hình trong clipboard (từ bản 0.6.0)
    // Chỉ dùng nội bộ giữa service và app của người dùng
    RelayPeer = 90,
}

internal enum LoginStatus : byte { Ok, WrongPassword, Locked, WrongVersion, NotOwnDevice }

internal enum HostStatus : byte { Normal, ScreenUnavailable }

internal enum ByeReason : byte { Kicked, Replaced, Stopped }

internal enum MouseBtn : byte { Left, Right, Middle, X1, X2 }

[Flags]
internal enum KeyFlags : byte { None = 0, Extended = 1, Up = 2, Unicode = 4 }

internal sealed record QualityPreset(string Name, int MaxHeight, int Fps, int Bitrate)
{
    // Hai máy trao đổi mức chất lượng bằng số thứ tự: chỉ thêm vào cuối, đừng chèn giữa hay đổi thứ tự,
    // nếu không hai phiên bản khác nhau sẽ hiểu nhầm mức của nhau.
    public static readonly QualityPreset[] All =
    [
        new("Tiết kiệm mạng (720p)", 720, 30, 2_000_000),
        new("Cân bằng (1080p)", 1080, 30, 6_000_000),
        new("Mượt (1080p, 60 hình/giây)", 1080, 60, 12_000_000),
        new("Nét nhất (độ phân giải gốc)", 4096, 30, 20_000_000),
        new("Mượt, nhẹ mạng (720p, 60 hình/giây)", 720, 60, 5_000_000),
    ];
    public const int Default = 1;
    public static QualityPreset Get(int index) => All[(uint)index < (uint)All.Length ? index : Default];
}

internal static class Protocol
{
    public const int Port = 47820;
    public const byte Version = 1;
    public const int MaxFrame = 32 * 1024 * 1024;
    public const int MaxHandshakeFrame = 1024;
    public const int MaxClipboardChars = 1_000_000;
    /// <summary>
    /// Từ bản 0.5.0 không còn mật khẩu: bước bắt tay cũ dùng chuỗi cố định này, còn việc chặn máy lạ do OwnDevices lo.
    /// Giữ nguyên bước bắt tay để bản cũ vẫn kết nối được, chỉ cần gõ chuỗi này vào ô mật khẩu.
    /// </summary>
    public const string OpenPassword = "ndvremote";
    public const int NonceSize = 16, SaltSize = 16, ProofSize = 32;

    public static bool IsPeer(Msg type) => type is >= Msg.PeerReady and <= Msg.ImageAck;

    /// <summary>Dữ liệu file và hình: chỉ gửi khi không còn gì khác đang chờ, để hình và chuột luôn đi trước.</summary>
    public static bool IsBulk(Msg type) => type is Msg.FileEntry or Msg.FileData or Msg.FileDone or Msg.FileAbort or Msg.ImageData;

    public static byte[] DeriveKey(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize()), salt, 200_000, HashAlgorithmName.SHA256, 32);

    /// <summary>Bằng chứng biết mật khẩu mà không gửi mật khẩu; mỗi phía dùng một nhãn riêng để không phát lại được.</summary>
    public static byte[] Proof(byte[] key, string role, ReadOnlySpan<byte> hostNonce, ReadOnlySpan<byte> viewerNonce) =>
        HMACSHA256.HashData(key, (byte[])[.. Encoding.ASCII.GetBytes("NDV-" + role), .. hostNonce, .. viewerNonce]);
}

/// <summary>Đọc lần lượt các trường trong một gói; dữ liệu thiếu thì ném InvalidDataException.</summary>
internal ref struct PacketReader(ReadOnlySpan<byte> data)
{
    private ReadOnlySpan<byte> _rest = data;

    public ReadOnlySpan<byte> Bytes(int count)
    {
        if (count < 0 || count > _rest.Length) throw new InvalidDataException("Gói tin bị thiếu dữ liệu.");
        var result = _rest[..count];
        _rest = _rest[count..];
        return result;
    }

    public ReadOnlySpan<byte> Rest() => Bytes(_rest.Length);
    public byte U8() => Bytes(1)[0];
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(2));
    public short I16() => BinaryPrimitives.ReadInt16LittleEndian(Bytes(2));
    public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));
    public long I64() => BinaryPrimitives.ReadInt64LittleEndian(Bytes(8));
    public string Text() => Encoding.UTF8.GetString(Bytes(I32()));
}

internal sealed class PacketWriter(int capacity = 32)
{
    private readonly MemoryStream _stream = new(capacity);

    public PacketWriter U8(byte v) { _stream.WriteByte(v); return this; }
    public PacketWriter U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); _stream.Write(b); return this; }
    public PacketWriter I16(short v) => U16((ushort)v);
    public PacketWriter I32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); _stream.Write(b); return this; }
    public PacketWriter I64(long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, v); _stream.Write(b); return this; }
    public PacketWriter Bytes(ReadOnlySpan<byte> v) { _stream.Write(v); return this; }
    public PacketWriter Text(string v) { var b = Encoding.UTF8.GetBytes(v); return I32(b.Length).Bytes(b); }
    public byte[] ToArray() => _stream.ToArray();
}
