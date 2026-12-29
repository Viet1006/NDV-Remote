using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using NdvRemote.Net;

namespace NdvRemote.Service;

internal sealed record AgentStatus(string? Address, string? Viewer, string? Error);

/// <summary>
/// Kênh để cửa sổ của người dùng hỏi trạng thái và ngắt kết nối. Cố ý không cho đọc hay đổi mật khẩu:
/// nếu không, chương trình quyền thường có thể tự điều khiển máy này để bấm Yes ở UAC.
/// </summary>
internal sealed class AgentPipeServer(HostServer host, string pipeName) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();

    public void Start() => _ = Task.Run(Loop);

    /// <summary>Người đang đăng nhập dùng được, truy cập qua mạng thì không.</summary>
    internal static PipeSecurity CreateSecurity()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    private async Task Loop()
    {
        var security = CreateSecurity();
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 256, 1024, security);
                await pipe.WaitForConnectionAsync(_stop.Token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(2000);
                var command = new byte[1];
                if (await pipe.ReadAsync(command, timeout.Token) == 1)
                {
                    if (command[0] == (byte)'k') host.Kick();
                    var status = new AgentStatus(host.Address?.ToString(), host.Session?.ViewerName, host.Error);
                    await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(status), timeout.Token);
                    pipe.WaitForPipeDrain();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(500); }
        }
    }

    public void Dispose() => _stop.Cancel();
}

internal static class AgentPipeClient
{
    public static Task<AgentStatus?> GetStatusAsync(string pipeName = ServiceInfo.PipeName) => SendAsync('s', pipeName);
    public static Task<AgentStatus?> KickAsync(string pipeName = ServiceInfo.PipeName) => SendAsync('k', pipeName);

    /// <summary>Trả về null nếu service chưa chạy.</summary>
    private static async Task<AgentStatus?> SendAsync(char command, string pipeName)
    {
        try
        {
            using var timeout = new CancellationTokenSource(1500);
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(timeout.Token);
            await pipe.WriteAsync(new[] { (byte)command }, timeout.Token);
            using var reply = new MemoryStream();
            await pipe.CopyToAsync(reply, timeout.Token);
            return JsonSerializer.Deserialize<AgentStatus>(reply.ToArray());
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or JsonException or UnauthorizedAccessException) { return null; }
    }
}
