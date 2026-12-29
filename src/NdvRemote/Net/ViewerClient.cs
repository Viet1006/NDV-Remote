using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NdvRemote.Video;

namespace NdvRemote.Net;

internal sealed record ViewerStats(double PingMs, double Fps, double Mbps);

internal enum ViewerState { Connecting, Connected, Reconnecting, Failed }

/// <summary>Phía điều khiển: kết nối, giải nén hình và tự nối lại khi rớt mạng. Sự kiện phát từ luồng nền.</summary>
internal sealed class ViewerClient : IDisposable
{
    private sealed class LoginFailedException(string message) : Exception(message);

    private readonly string _host, _password;
    private readonly bool _loopback;
    private readonly int _port;
    private readonly ManualResetEventSlim _stop = new();
    private volatile Connection? _connection;
    private volatile byte _quality;
    private Thread? _thread;
    private H264Decoder? _decoder;
    private int _videoW, _videoH;
    private double _ping;
    private int _frames;
    private long _statsAt, _statsBytes;

    public ViewerClient(string host, string password, int quality, bool loopback = false, int port = Protocol.Port)
    {
        (_host, _password, _quality, _loopback, _port) = (host.Trim(), password, (byte)quality, loopback, port);
    }

    public string HostName { get; private set; } = "";
    public string EncoderName { get; private set; } = "";

    public event Action<ViewerState, string>? StateChanged;
    public event Action<HostStatus>? HostStatusChanged;
    public event Action<byte[]>? CursorChanged;
    public event Action<string>? ClipboardReceived;
    public event Action<ViewerStats>? StatsUpdated;
    public event Action<Msg, byte[]>? PeerReceived;
    /// <summary>Kích thước hình nhận được, để quy đổi tọa độ chuột.</summary>
    public event Action<Size>? VideoSizeChanged;
    /// <summary>Khung vừa giải nén, chỉ hợp lệ trong lúc gọi.</summary>
    public event FrameHandler? FrameDecoded;

    /// <summary>Card đồ họa đang dùng để vẽ; null thì giải nén bằng CPU.</summary>
    public Func<GpuDevice?>? GpuProvider { get; set; }
    public bool DecodesOnGpu => _decoder?.UsesGpu == true;

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "NDV nhận" };
        _thread.Start();
    }

    private void Run()
    {
        bool everConnected = false;
        StateChanged?.Invoke(ViewerState.Connecting, "Đang kết nối...");
        while (!_stop.IsSet)
        {
            string error;
            try
            {
                using var connection = Connect();
                _connection = connection;
                if (_stop.IsSet) return;
                connection.StartWriter();
                everConnected = true;
                StateChanged?.Invoke(ViewerState.Connected, $"Đã kết nối tới {HostName}");
                if (ReceiveLoop(connection) is { } bye)
                {
                    StateChanged?.Invoke(ViewerState.Failed, bye);
                    return;
                }
                error = "Mất kết nối.";
            }
            catch (LoginFailedException e)
            {
                StateChanged?.Invoke(ViewerState.Failed, e.Message);
                return;
            }
            catch (Exception e) when (e is IOException or SocketException or InvalidDataException or ObjectDisposedException
                                          or COMException or InvalidOperationException or OperationCanceledException)
            {
                error = everConnected ? "Mất kết nối." : e switch
                {
                    OperationCanceledException or SocketException { SocketErrorCode: SocketError.TimedOut } =>
                        "Máy kia không trả lời. Kiểm tra máy đó đã bật Tailscale và NDV Remote chưa.",
                    SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
                        "Máy kia chưa bật chế độ cho điều khiển trong NDV Remote.",
                    SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData } =>
                        "Không tìm thấy máy này trong mạng Tailscale.",
                    COMException => "Không giải nén được hình ảnh: " + e.Message,
                    _ => "Không kết nối được: " + e.Message,
                };
            }
            finally
            {
                _connection = null;
                _decoder?.Dispose();
                _decoder = null;
            }
            if (_stop.IsSet) return;
            if (!everConnected)
            {
                StateChanged?.Invoke(ViewerState.Failed, error);
                return;
            }
            StateChanged?.Invoke(ViewerState.Reconnecting, error + " Đang thử lại...");
            _stop.Wait(2000);
        }
    }

    private Connection Connect()
    {
        using var timeout = new CancellationTokenSource(8000);
        if (!IPAddress.TryParse(_host, out var address))
            address = Dns.GetHostAddressesAsync(_host, AddressFamily.InterNetwork, timeout.Token).GetAwaiter().GetResult().FirstOrDefault()
                ?? throw new SocketException((int)SocketError.HostNotFound);
        if (!(_loopback ? IPAddress.IsLoopback(address) : Tailscale.IsTailnetAddress(address)))
            throw new LoginFailedException("Địa chỉ này không thuộc mạng Tailscale (IP Tailscale có dạng 100.x.y.z).");

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { socket.ConnectAsync(new IPEndPoint(address, _port), timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch { socket.Dispose(); throw; }
        var connection = new Connection(socket);
        try
        {
            Login(connection);
            return connection;
        }
        catch { connection.Close(); throw; }
    }

    /// <summary>Máy kia chạy bản cũ còn đặt mật khẩu, và mật khẩu vừa thử không đúng.</summary>
    public bool WrongPassword { get; private set; }

    private void Login(Connection connection)
    {
        if (connection.Read(out var data) != Msg.Challenge) throw new InvalidDataException("Máy kia không chạy NDV Remote.");
        var r = new PacketReader(data);
        if (r.U8() != Protocol.Version) throw new LoginFailedException("Hai máy đang chạy hai phiên bản NDV Remote khác nhau.");
        var salt = r.Bytes(Protocol.SaltSize).ToArray();
        var hostNonce = r.Bytes(Protocol.NonceSize).ToArray();
        var viewerNonce = RandomNumberGenerator.GetBytes(Protocol.NonceSize);
        var key = Protocol.DeriveKey(_password, salt);
        connection.WriteNow(Msg.Login, new PacketWriter(128).U8(Protocol.Version).Bytes(viewerNonce)
            .Bytes(Protocol.Proof(key, "viewer", hostNonce, viewerNonce)).U8(_quality).Text(Environment.MachineName).ToArray());

        if (connection.Read(out data) != Msg.LoginResult) throw new InvalidDataException("Phản hồi đăng nhập không hợp lệ.");
        r = new PacketReader(data);
        switch ((LoginStatus)r.U8())
        {
            case LoginStatus.Ok: break;
            case LoginStatus.WrongPassword:
                WrongPassword = true;
                throw new LoginFailedException("Sai mật khẩu.");
            case LoginStatus.NotOwnDevice: throw new LoginFailedException("Máy kia chỉ nhận máy đăng nhập cùng tài khoản Tailscale với nó.");
            case LoginStatus.Locked: throw new LoginFailedException("Nhập sai quá nhiều lần. Đợi 1 phút rồi thử lại.");
            default: throw new LoginFailedException("Hai máy đang chạy hai phiên bản NDV Remote khác nhau.");
        }
        // Máy kia cũng phải chứng minh biết mật khẩu, tránh kết nối nhầm vào máy giả mạo.
        if (!CryptographicOperations.FixedTimeEquals(r.Bytes(Protocol.ProofSize), Protocol.Proof(key, "host", hostNonce, viewerNonce)))
            throw new LoginFailedException("Không xác thực được máy kia.");
        HostName = HostServer.CleanName(r.Text());
    }

    /// <summary>Trả về lý do nếu máy kia chủ động ngắt; mất mạng thì ném ngoại lệ.</summary>
    private string? ReceiveLoop(Connection connection)
    {
        _statsAt = Stopwatch.GetTimestamp();
        (_statsBytes, _frames) = (connection.BytesReceived, 0);
        while (true)
        {
            var type = connection.Read(out var data);
            var r = new PacketReader(data);
            switch (type)
            {
                case Msg.VideoConfig:
                    (_videoW, _videoH) = (r.I32(), r.I32());
                    if (_videoW is < 2 or > 8192 || _videoH is < 2 or > 8192) throw new InvalidDataException("Kích thước hình không hợp lệ.");
                    r.Bytes(8);
                    EncoderName = r.Text();
                    _decoder?.Dispose();
                    _decoder = null;
                    _decoder = new H264Decoder(_videoW, _videoH, OnFrame, GpuProvider?.Invoke());
                    VideoSizeChanged?.Invoke(new Size(_videoW, _videoH));
                    break;
                case Msg.VideoFrame:
                    int seq = r.I32();
                    try { _decoder?.Decode(r.Rest()); }
                    catch (COMException) when (_decoder!.UsesGpu)
                    {
                        // Kết nối lại sẽ bắt đầu bằng ảnh khóa mới, lần này giải nén bằng CPU nếu lỗi không phải do card vừa khởi động lại.
                        if (GpuProvider?.Invoke() is { IsLost: false }) H264Decoder.GpuDisabled = true;
                        throw;
                    }
                    connection.Send(Msg.FrameAck, new PacketWriter(4).I32(seq).ToArray());
                    break;
                case Msg.Cursor: CursorChanged?.Invoke(data.ToArray()); break;
                case Msg.Status: HostStatusChanged?.Invoke((HostStatus)r.U8()); break;
                case Msg.Clipboard:
                    var text = r.Text();
                    if (text.Length <= Protocol.MaxClipboardChars) ClipboardReceived?.Invoke(text);
                    break;
                case Msg.Ping: connection.Send(Msg.Pong, data.ToArray()); break;
                case Msg.Pong: _ping = Stopwatch.GetElapsedTime(r.I64()).TotalMilliseconds; break;
                case Msg.Bye:
                    return (ByeReason)r.U8() switch
                    {
                        ByeReason.Replaced => "Một máy khác vừa kết nối thay thế phiên này.",
                        ByeReason.Stopped => "Máy kia đã tắt chế độ cho điều khiển.",
                        _ => "Máy kia đã ngắt kết nối.",
                    };
                default:
                    if (Protocol.IsPeer(type)) PeerReceived?.Invoke(type, data.ToArray());
                    break;
            }
            var elapsed = Stopwatch.GetElapsedTime(_statsAt).TotalSeconds;
            if (elapsed >= 1)
            {
                StatsUpdated?.Invoke(new ViewerStats(_ping, _frames / elapsed, (connection.BytesReceived - _statsBytes) * 8 / elapsed / 1e6));
                _statsAt = Stopwatch.GetTimestamp();
                (_statsBytes, _frames) = (connection.BytesReceived, 0);
            }
        }
    }

    private void OnFrame(in DecodedFrame frame)
    {
        _frames++;
        FrameDecoded?.Invoke(frame);
    }

    /// <summary>Ngắt để vòng lặp tự nối lại, dùng khi phần vẽ vừa phải tạo lại trên thiết bị mới.</summary>
    public void Reconnect() => _connection?.Close();

    public void SendMouseMove(ushort x, ushort y) => _connection?.SendMouseMove(x, y);
    public void SendMouseButton(MouseBtn button, bool down, ushort x, ushort y) =>
        _connection?.Send(Msg.MouseButton, new PacketWriter(6).U8((byte)button).U8(down ? (byte)1 : (byte)0).U16(x).U16(y).ToArray());
    public void SendWheel(short delta, bool horizontal) =>
        _connection?.Send(Msg.MouseWheel, new PacketWriter(3).I16(delta).U8(horizontal ? (byte)1 : (byte)0).ToArray());
    public void SendKey(ushort vk, ushort scan, KeyFlags flags) =>
        _connection?.Send(Msg.Key, new PacketWriter(5).U16(vk).U16(scan).U8((byte)flags).ToArray());
    public void SendPeer(Msg type, byte[] data) => _connection?.Send(type, data);
    public void SendReleaseAll() => _connection?.Send(Msg.ReleaseAll, []);
    public void SendClipboard(string text) => _connection?.Send(Msg.Clipboard, new PacketWriter(text.Length + 4).Text(text).ToArray());

    public void SetQuality(int quality)
    {
        _quality = (byte)quality;
        _connection?.Send(Msg.Quality, [(byte)quality]);
    }

    public void Dispose()
    {
        _stop.Set();
        if (_connection is not { } connection) return;
        connection.Close();
        // Đợi khung đang giải nén xong rồi mới trả về, vì ngay sau đó người gọi sẽ hủy thiết bị đồ họa dùng chung.
        if (_thread != Thread.CurrentThread) _thread?.Join(2000);
    }
}
