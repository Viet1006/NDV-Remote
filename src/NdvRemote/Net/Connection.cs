using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;

namespace NdvRemote.Net;

/// <summary>Một kết nối (TCP hoặc kênh nội bộ) gửi/nhận theo gói. Gửi qua hàng đợi riêng nên không bao giờ chặn luồng giao diện.</summary>
internal sealed class Connection : IDisposable
{
    private readonly Socket? _socket;
    private readonly Stream _stream;
    private readonly ConcurrentQueue<(Msg Type, byte[] Data)> _queue = new(), _bulk = new();
    private readonly SemaphoreSlim _pending = new(0);
    private readonly byte[] _header = new byte[4];
    private Thread? _writer;
    private byte[] _buffer = new byte[64 * 1024];
    private byte[] _sendBuffer = new byte[64 * 1024];
    private long _pendingMove;
    private int _moveQueued, _closed;

    public Connection(Socket socket)
    {
        _socket = socket;
        socket.NoDelay = true;
        socket.SendTimeout = socket.ReceiveTimeout = 10_000;
        _stream = new NetworkStream(socket, ownsSocket: true);
    }

    public Connection(Stream stream) => _stream = stream;

    public int MaxFrame { get; set; } = Protocol.MaxHandshakeFrame;
    public long BytesReceived { get; private set; }
    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Bật luồng gửi và nhịp ping sau khi bắt tay xong.</summary>
    public void StartWriter()
    {
        MaxFrame = Protocol.MaxFrame;
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "NDV gửi" };
        _writer.Start();
    }

    public void Send(Msg type, byte[] data)
    {
        if (IsClosed) return;
        (Protocol.IsBulk(type) ? _bulk : _queue).Enqueue((type, data));
        _pending.Release();
    }

    /// <summary>Gửi vị trí chuột; nếu mạng chậm thì chỉ vị trí mới nhất được gửi đi.</summary>
    public void SendMouseMove(ushort x, ushort y)
    {
        Interlocked.Exchange(ref _pendingMove, ((long)x << 16) | y);
        if (Interlocked.Exchange(ref _moveQueued, 1) == 0) Send(Msg.MouseMove, []);
    }

    private void WriteLoop()
    {
        try
        {
            long lastPing = 0;
            while (!IsClosed)
            {
                if (_pending.Wait(500) && (_queue.TryDequeue(out var item) || _bulk.TryDequeue(out item)))
                {
                    if (item.Type == Msg.MouseMove)
                    {
                        Interlocked.Exchange(ref _moveQueued, 0);
                        long move = Interlocked.Read(ref _pendingMove);
                        item.Data = new PacketWriter(4).U16((ushort)(move >> 16)).U16((ushort)move).ToArray();
                    }
                    WriteNow(item.Type, item.Data);
                }
                if (Environment.TickCount64 - lastPing >= 1000)
                {
                    lastPing = Environment.TickCount64;
                    WriteNow(Msg.Ping, new PacketWriter(8).I64(Stopwatch.GetTimestamp()).ToArray());
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or SocketException)
        {
            Close();
        }
    }

    /// <summary>Gửi thẳng, chỉ dùng khi bắt tay hoặc trong luồng gửi.</summary>
    public void WriteNow(Msg type, byte[] data)
    {
        int length = 5 + data.Length;
        if (_sendBuffer.Length < length) _sendBuffer = new byte[Math.Max(length, _sendBuffer.Length * 2)];
        BinaryPrimitives.WriteInt32LittleEndian(_sendBuffer, data.Length + 1);
        _sendBuffer[4] = (byte)type;
        data.CopyTo(_sendBuffer, 5);
        _stream.Write(_sendBuffer, 0, length);
    }

    /// <summary>Đọc một gói. Dữ liệu trả về chỉ dùng được đến lần đọc kế tiếp.</summary>
    public Msg Read(out ReadOnlySpan<byte> data)
    {
        _stream.ReadExactly(_header);
        int length = BinaryPrimitives.ReadInt32LittleEndian(_header);
        if (length < 1 || length > MaxFrame) throw new InvalidDataException("Gói tin không hợp lệ.");
        if (_buffer.Length < length) _buffer = new byte[Math.Max(length, _buffer.Length * 2)];
        _stream.ReadExactly(_buffer, 0, length);
        BytesReceived += length + 4;
        data = _buffer.AsSpan(1, length - 1);
        return (Msg)_buffer[0];
    }

    /// <summary>Đợi hàng gửi trống rồi đóng, để gói báo lý do ngắt kịp tới nơi.</summary>
    public void CloseAfterFlush(int timeoutMs = 500)
    {
        var wait = Stopwatch.StartNew();
        while (!_queue.IsEmpty && !IsClosed && wait.ElapsedMilliseconds < timeoutMs) Thread.Sleep(5);
        Thread.Sleep(20);
        Close();
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _pending.Release();
        try { _socket?.Shutdown(SocketShutdown.Both); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        _stream.Dispose();
    }

    public void Dispose() => Close();
}
