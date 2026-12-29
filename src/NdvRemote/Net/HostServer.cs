using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace NdvRemote.Net;

/// <summary>Khóa suy ra từ mật khẩu cùng muối của nó; đủ để kiểm tra đăng nhập mà không cần biết mật khẩu.</summary>
internal sealed record HostCredential(byte[] Salt, byte[] Key)
{
    public static HostCredential FromPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(Protocol.SaltSize);
        return new HostCredential(salt, Protocol.DeriveKey(password, salt));
    }
}

/// <summary>Phía cho điều khiển: chờ kết nối trên IP Tailscale, kiểm tra máy kia rồi mở phiên.</summary>
internal sealed class HostServer : IDisposable
{
    private const int MaxFailures = 5;
    private static readonly TimeSpan LockTime = TimeSpan.FromMinutes(1);

    private readonly object _lock = new();
    private readonly bool _loopback;
    private readonly int _port;
    private readonly Dictionary<IPAddress, (int Count, DateTime Until)> _failures = [];
    private readonly ManualResetEventSlim _stop = new();
    private readonly HostCredential _credential;
    private TcpListener? _listener;
    private HostSession? _session;
    private int _handshakes;

    /// <param name="loopback">Chỉ dùng để thử nghiệm: nghe trên 127.0.0.1 thay vì mạng Tailscale.</param>
    public HostServer(string password, bool loopback = false, int port = Protocol.Port)
        : this(HostCredential.FromPassword(password), loopback, port) { }

    public HostServer(HostCredential credential, bool loopback = false, int port = Protocol.Port) =>
        (_credential, _loopback, _port) = (credential, loopback, port);

    /// <summary>
    /// Từ chối kết nối đến từ chính máy này. Bắt buộc ở chế độ hệ thống, để chương trình quyền thường
    /// không thể nối vào đây rồi tự bấm Yes ở UAC.
    /// </summary>
    public bool RejectLocal { get; init; }

    /// <summary>Máy nào được vào. Null thì không kiểm tra, chỉ dùng khi thử nghiệm trên một máy.</summary>
    public OwnDevices? Allowed { get; init; }

    public IPAddress? Address { get; private set; }
    public string? Error { get; private set; }
    public HostSession? Session { get { lock (_lock) return _session; } }

    /// <summary>Báo khi trạng thái đổi. Có thể gọi từ luồng bất kỳ.</summary>
    public event Action? Changed;
    public event Action<string>? ViewerConnected;
    public event Action<string>? ClipboardReceived;
    public event Action<string>? Log;
    /// <summary>Có máy vừa vào điều khiển (kể cả khi thay phiên cũ), để bắt đầu lại phần tin nhắn và file.</summary>
    public event Action<string>? PeerConnected;
    public event Action? PeerDisconnected;
    public event Action<Msg, byte[]>? PeerReceived;

    public void Start() => new Thread(WatchAddress) { IsBackground = true, Name = "NDV chờ kết nối" }.Start();

    // Tailscale có thể bật/tắt hoặc đổi IP lúc app đang chạy, nên định kỳ xem lại và mở lại cổng nghe.
    private void WatchAddress()
    {
        do
        {
            IPAddress? address = null;
            try { address = _loopback ? IPAddress.Loopback : Tailscale.GetLocalAddress(); }
            catch (System.Net.NetworkInformation.NetworkInformationException) { }
            if (_listener == null || !Equals(address, Address)) Rebind(address);
        } while (!_stop.Wait(3000));
    }

    private void Rebind(IPAddress? address)
    {
        TcpListener? started = null;
        string? error = null;
        if (address != null)
        {
            try
            {
                started = new TcpListener(address, _port) { ExclusiveAddressUse = true };
                started.Start(4);
            }
            catch (SocketException e)
            {
                started = null;
                error = e.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? $"Cổng {_port} đang bị chương trình khác dùng." : e.Message;
            }
        }
        bool changed;
        lock (_lock)
        {
            if (_stop.IsSet) { started?.Stop(); return; }
            changed = !Equals(Address, started == null ? null : address) || Error != error;
            _listener?.Stop();
            _listener = started;
            Address = started == null ? null : address;
            Error = error;
        }
        if (started != null) _ = AcceptLoop(started);
        if (changed) Changed?.Invoke();
    }

    private async Task AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            Socket socket;
            try { socket = await listener.AcceptSocketAsync(); }
            catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException) { return; }
            catch (SocketException) when (_stop.IsSet || !ReferenceEquals(_listener, listener)) { return; }
            catch (SocketException) { await Task.Delay(200); continue; }

            var remote = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            bool allowed = _loopback ? IPAddress.IsLoopback(remote) : Tailscale.IsTailnetAddress(remote);
            if (RejectLocal && remote.Equals(((IPEndPoint)socket.LocalEndPoint!).Address)) allowed = false;
            if (!allowed || Interlocked.Increment(ref _handshakes) > 8)
            {
                if (allowed) Interlocked.Decrement(ref _handshakes);
                socket.Dispose();
                continue;
            }
            new Thread(() => Serve(socket, remote)) { IsBackground = true, Name = "NDV phiên" }.Start();
        }
    }

    private void Serve(Socket socket, IPAddress remote)
    {
        var connection = new Connection(socket);
        HostSession? session = null;
        try
        {
            string? viewer;
            byte quality;
            // Đóng cưỡng bức nếu phía kia giữ kết nối mà không đăng nhập.
            using (var deadline = new System.Threading.Timer(_ => connection.Close(), null, 15_000, Timeout.Infinite))
            {
                try { viewer = Handshake(connection, remote, out quality); }
                finally { Interlocked.Decrement(ref _handshakes); }
            }
            if (viewer == null) return;

            session = new HostSession(connection, viewer, quality);
            session.ClipboardReceived += t => ClipboardReceived?.Invoke(t);
            session.Log += m => Log?.Invoke(m);
            var current = session;
            session.PeerReceived += (type, data) => { if (ReferenceEquals(Session, current)) PeerReceived?.Invoke(type, data); };
            HostSession? previous;
            lock (_lock)
            {
                if (_stop.IsSet) return;
                previous = _session;
                _session = session;
            }
            // Máy của cùng một người: phiên mới thay phiên cũ, tránh kẹt khi phiên cũ rớt mạng mà chưa bị phát hiện.
            previous?.End(ByeReason.Replaced);
            ViewerConnected?.Invoke(viewer);
            PeerConnected?.Invoke(viewer);
            Changed?.Invoke();
            session.Run();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ObjectDisposedException or SocketException or InvalidOperationException) { }
        finally
        {
            session?.Dispose();
            connection.Close();
            bool ended = false;
            lock (_lock)
                if (session != null && ReferenceEquals(_session, session)) { _session = null; ended = true; }
            if (ended) { PeerDisconnected?.Invoke(); Changed?.Invoke(); }
        }
    }

    private string? Handshake(Connection connection, IPAddress remote, out byte quality)
    {
        quality = QualityPreset.Default;
        var (salt, key) = _credential;
        var hostNonce = RandomNumberGenerator.GetBytes(Protocol.NonceSize);
        connection.WriteNow(Msg.Challenge, new PacketWriter(64).U8(Protocol.Version).Bytes(salt).Bytes(hostNonce).ToArray());

        if (connection.Read(out var data) != Msg.Login) return null;
        var r = new PacketReader(data);
        if (r.U8() != Protocol.Version) return Reject(connection, LoginStatus.WrongVersion);
        var viewerNonce = r.Bytes(Protocol.NonceSize).ToArray();
        var proof = r.Bytes(Protocol.ProofSize).ToArray();
        quality = r.U8();
        string name = CleanName(r.Text());

        if (!_loopback && Allowed?.Contains(remote) != true)
        {
            Log?.Invoke($"Từ chối {remote}: không cùng tài khoản Tailscale.");
            return Reject(connection, LoginStatus.NotOwnDevice);
        }

        // Đếm lượt sai và kiểm tra trong cùng một khóa để không thử song song vượt giới hạn được.
        lock (_lock)
        {
            _failures.TryGetValue(remote, out var f);
            if (f.Count >= MaxFailures)
            {
                if (DateTime.UtcNow < f.Until) return Reject(connection, LoginStatus.Locked);
                f = default;
            }
            if (!CryptographicOperations.FixedTimeEquals(proof, Protocol.Proof(key, "viewer", hostNonce, viewerNonce)))
            {
                _failures[remote] = (f.Count + 1, DateTime.UtcNow + LockTime);
                Log?.Invoke($"Sai mật khẩu từ {remote}.");
                return Reject(connection, LoginStatus.WrongPassword);
            }
            _failures.Remove(remote);
        }
        connection.WriteNow(Msg.LoginResult, new PacketWriter(128).U8((byte)LoginStatus.Ok)
            .Bytes(Protocol.Proof(key, "host", hostNonce, viewerNonce)).Text(Environment.MachineName).ToArray());
        return name;
    }

    private static string? Reject(Connection connection, LoginStatus status)
    {
        connection.WriteNow(Msg.LoginResult, [(byte)status]);
        return null;
    }

    internal static string CleanName(string name)
    {
        var clean = new string([.. name.Where(c => !char.IsControl(c)).Take(64)]).Trim();
        return clean.Length > 0 ? clean : "Không rõ";
    }

    public void SendPeer(Msg type, byte[] data) => Session?.SendPeer(type, data);

    public void Kick() => Session?.End(ByeReason.Kicked);

    public void Dispose()
    {
        _stop.Set();
        HostSession? session;
        lock (_lock)
        {
            _listener?.Stop();
            session = _session;
        }
        session?.End(ByeReason.Stopped);
    }
}
