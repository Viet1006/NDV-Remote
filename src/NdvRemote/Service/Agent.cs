using NdvRemote.Input;
using NdvRemote.Net;

namespace NdvRemote.Service;

/// <summary>Tiến trình chạy quyền hệ thống trong phiên màn hình đang dùng; service mở nó và mở lại khi cần.</summary>
internal static class Agent
{
    public static int Run()
    {
        if (ServiceInfo.LoadOwner() is not { } owner)
        {
            ServiceInfo.Log("Chưa có tài khoản Tailscale được phép nên không nhận kết nối.");
            return 2;
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ServiceInfo.Log("Lỗi: " + e.ExceptionObject);
        ServiceInfo.Log($"Bắt đầu trong phiên {System.Diagnostics.Process.GetCurrentProcess().SessionId}, bản {Application.ProductVersion}.");
        InputDesktop.Enabled = true;
        using var context = new ApplicationContext();
        // Tạo cửa sổ clipboard trước tiên để luồng này gắn với desktop thường.
        using var clipboard = new ClipboardSync();
        using var dispatcher = new Control();
        _ = dispatcher.Handle;
        var devices = new OwnDevices(owner, Tailscale.GetInfo);
        devices.Log += ServiceInfo.Log;
        devices.Updated += ServiceInfo.SaveOwner;
        using var host = new HostServer(Protocol.OpenPassword) { RejectLocal = true, Allowed = devices };
        using var pipe = new AgentPipeServer(host, ServiceInfo.PipeName);
        using var relay = new PeerRelayServer(host, ServiceInfo.PeerPipeName);
        clipboard.TextCopied += text => host.Session?.SendClipboard(text);
        host.ClipboardReceived += text => dispatcher.BeginInvoke(() => clipboard.Set(text));
        host.ViewerConnected += name => ServiceInfo.Log($"{name} kết nối.");
        host.Log += ServiceInfo.Log;
        string? last = null;
        host.Changed += () =>
        {
            var state = host.Error ?? (host.Address != null ? $"Chờ kết nối ở {host.Address}." : "Tailscale chưa có địa chỉ.");
            if (Interlocked.Exchange(ref last, state) != state) ServiceInfo.Log(state);
        };
        host.Start();
        pipe.Start();
        relay.Start();
        Application.Run(context);
        return 0;
    }
}
