using System.Buffers.Binary;

namespace NdvRemote.Net;

/// <summary>
/// Gửi hình vừa copy sang máy kia, dạng PNG. Chia nhỏ và chỉ gửi trước một ít rồi chờ máy kia báo đã nhận,
/// để hình màn hình và chuột không bị khựng. Copy thứ khác thì bỏ hình đang gửi dở. Dùng được từ luồng bất kỳ.
/// </summary>
internal sealed class ImageChannel(Action<Msg, byte[]> send)
{
    public const int MaxBytes = 30 * 1024 * 1024;
    internal const int Chunk = 32 * 1024, Window = 4 * Chunk;
    private const long MaxPixels = 100_000_000;

    private readonly object _lock = new();
    private byte[]? _out;
    private int _outId, _sent, _acked;
    private MemoryStream? _in;
    private int _inId, _inTotal;

    /// <summary>Đã nhận đủ một hình.</summary>
    public event Action<byte[]>? Received;

    public void Send(byte[] png)
    {
        if (!IsPng(png)) return;
        lock (_lock)
        {
            _in = null; // vừa copy thứ mới hơn ở máy này
            (_out, _sent, _acked) = (png, 0, 0);
            send(Msg.ImageStart, new PacketWriter(8).I32(++_outId).I32(png.Length).ToArray());
            Pump();
        }
    }

    /// <summary>Bỏ hình đang gửi và đang nhận dở: mất kết nối, hoặc người dùng vừa copy chữ.</summary>
    public void Cancel()
    {
        lock (_lock) (_out, _in) = (null, null);
    }

    public void Handle(Msg type, byte[] data)
    {
        byte[]? done = null;
        lock (_lock)
        {
            var r = new PacketReader(data);
            switch (type)
            {
                case Msg.ImageStart:
                    (_inId, _inTotal) = (r.I32(), r.I32());
                    _in = _inTotal is > 0 and <= MaxBytes ? new MemoryStream() : null;
                    _out = null; // máy kia vừa copy thứ mới hơn
                    break;
                case Msg.ImageData:
                    int id = r.I32();
                    var part = r.Rest();
                    if (_in == null || id != _inId) break;
                    if (_in.Length + part.Length > _inTotal) { _in = null; break; }
                    _in.Write(part);
                    send(Msg.ImageAck, new PacketWriter(8).I32(id).I32((int)_in.Length).ToArray());
                    if (_in.Length == _inTotal) (done, _in) = (_in.ToArray(), null);
                    break;
                case Msg.ImageAck:
                    int ackId = r.I32(), acked = r.I32();
                    if (_out == null || ackId != _outId || acked <= _acked || acked > _sent) break;
                    _acked = acked;
                    if (_acked == _out.Length) _out = null; else Pump();
                    break;
            }
        }
        if (done != null && IsPng(done)) Received?.Invoke(done);
    }

    private void Pump()
    {
        while (_out != null && _sent < _out.Length && _sent - _acked < Window)
        {
            int count = Math.Min(Chunk, _out.Length - _sent);
            send(Msg.ImageData, new PacketWriter(count + 4).I32(_outId).Bytes(_out.AsSpan(_sent, count)).ToArray());
            _sent += count;
        }
    }

    /// <summary>Xem phần đầu file trước khi giải nén, để hình giả khai kích thước khổng lồ không ngốn hết RAM.</summary>
    internal static bool IsPng(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 33 or > MaxBytes || !data.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]) || !data[12..16].SequenceEqual("IHDR"u8)) return false;
        uint width = BinaryPrimitives.ReadUInt32BigEndian(data[16..]), height = BinaryPrimitives.ReadUInt32BigEndian(data[20..]);
        return width is > 0 and <= 32_000 && height is > 0 and <= 32_000 && (long)width * height <= MaxPixels;
    }
}
