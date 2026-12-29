using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using NdvRemote.Net;

namespace NdvRemote.Service;

/// <summary>
/// Ở chế độ hệ thống, tin nhắn và file được chuyển tiếp sang app của người đang đăng nhập. Tiến trình quyền hệ thống
/// không tự đọc hay ghi file nào: file luôn được mở bằng đúng quyền của người dùng và nằm trong Downloads của họ.
/// </summary>
internal sealed class PeerRelayServer : IDisposable
{
    private readonly object _lock = new();
    private readonly HostServer _host;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();
    private Connection? _app;
    private string? _viewer;
    private byte[]? _viewerReady;

    public PeerRelayServer(HostServer host, string pipeName)
    {
        (_host, _pipeName) = (host, pipeName);
        host.PeerConnected += OnViewer;
        host.PeerDisconnected += () => OnViewer(null);
        host.PeerReceived += OnMessage;
    }

    public void Start() => new Thread(Run) { IsBackground = true, Name = "NDV chuyển tiếp" }.Start();

    private void OnViewer(string? name)
    {
        lock (_lock)
        {
            (_viewer, _viewerReady) = (name, null);
            if (_app != null) SendViewer(_app);
            else if (name != null) _host.SendPeer(Msg.PeerReady, [0]);
        }
    }

    private void OnMessage(Msg type, byte[] data)
    {
        lock (_lock)
        {
            if (type == Msg.PeerReady) _viewerReady = data;
            _app?.Send(type, data);
        }
    }

    private void SendViewer(Connection app)
    {
        app.Send(Msg.RelayPeer, new PacketWriter(32).Text(_viewer ?? "").ToArray());
        if (_viewerReady != null) app.Send(Msg.PeerReady, _viewerReady);
    }

    private void Run()
    {
        while (!_stop.IsCancellationRequested)
        {
            Connection? app = null;
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 256 * 1024, 256 * 1024, AgentPipeServer.CreateSecurity());
                pipe.WaitForConnectionAsync(_stop.Token).GetAwaiter().GetResult();
                // Chỉ nhận app của người đang ngồi ở phiên này, không nhận tài khoản khác đang đăng nhập song song.
                if (!ServiceNative.GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session) || session != OwnSessionId) continue;
                app = new Connection(pipe);
                app.StartWriter();
                lock (_lock)
                {
                    _app = app;
                    if (_viewer != null) SendViewer(app);
                }
                while (true)
                {
                    var type = app.Read(out var data);
                    if (Protocol.IsPeer(type)) _host.SendPeer(type, data.ToArray()); // không cho gửi loại gói nào khác
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ObjectDisposedException or InvalidOperationException)
            {
                if (app == null) _stop.Token.WaitHandle.WaitOne(500);
            }
            finally
            {
                app?.Close();
                lock (_lock)
                    if (app != null && ReferenceEquals(_app, app))
                    {
                        _app = null;
                        if (_viewer != null) _host.SendPeer(Msg.PeerReady, [0]);
                    }
            }
        }
    }

    internal static readonly uint OwnSessionId = (uint)System.Diagnostics.Process.GetCurrentProcess().SessionId;

    public void Dispose()
    {
        _stop.Cancel();
        lock (_lock) _app?.Close();
    }
}

/// <summary>Phía app của người dùng: nối vào tiến trình hệ thống và tự nối lại khi nó khởi động lại.</summary>
internal sealed class PeerRelayClient(string pipeName) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private volatile Connection? _connection;

    public event Action<string>? ViewerConnected;
    public event Action? ViewerDisconnected;
    public event Action<Msg, byte[]>? Received;

    public void Start() => new Thread(Run) { IsBackground = true, Name = "NDV nối chế độ hệ thống" }.Start();
    public void Send(Msg type, byte[] data) => _connection?.Send(type, data);

    private void Run()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                pipe.ConnectAsync(3000, _stop.Token).GetAwaiter().GetResult();
                if (!ServiceNative.GetNamedPipeServerSessionId(pipe.SafePipeHandle, out uint session) || session != PeerRelayServer.OwnSessionId)
                    throw new IOException("Kênh nội bộ thuộc phiên khác.");
                using var connection = new Connection(pipe);
                connection.StartWriter();
                _connection = connection;
                if (_stop.IsCancellationRequested) return;
                while (true)
                {
                    var type = connection.Read(out var data);
                    if (type == Msg.RelayPeer)
                    {
                        var name = new PacketReader(data).Text();
                        if (name.Length > 0) ViewerConnected?.Invoke(name); else ViewerDisconnected?.Invoke();
                    }
                    else if (Protocol.IsPeer(type)) Received?.Invoke(type, data.ToArray());
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException or InvalidDataException or ObjectDisposedException or InvalidOperationException) { }
            finally
            {
                if (_connection != null)
                {
                    _connection = null;
                    ViewerDisconnected?.Invoke();
                }
            }
            _stop.Token.WaitHandle.WaitOne(1000);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _connection?.Close();
    }
}
