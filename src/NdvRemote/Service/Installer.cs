using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;
using NdvRemote.Net;
using static NdvRemote.Service.ServiceNative;

namespace NdvRemote.Service;

/// <summary>Cài, cập nhật và gỡ chế độ hệ thống. Mọi hàm ở đây cần quyền admin.</summary>
internal static class Installer
{
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NDV Remote";
    private const string AppName = "NDV Remote";

    public static bool IsAdmin()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Máy có gắn với công ty/trường học (domain hoặc Entra ID) không, để nhắc người dùng hỏi IT trước.</summary>
    public static bool IsManagedDevice()
    {
        if (IPGlobalProperties.GetIPGlobalProperties().DomainName.Length > 0) return true;
        using var join = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo");
        return join?.SubKeyCount > 0;
    }

    /// <summary>Cài mới hoặc cập nhật. Chỉ các máy cùng tài khoản Tailscale đang đăng nhập lúc này mới điều khiển được.</summary>
    public static void Install()
    {
        var owner = Tailscale.GetInfo() ?? throw new InvalidOperationException("Tailscale chưa đăng nhập. Mở Tailscale, đăng nhập rồi mở lại NDV Remote.");
        StopService();
        Directory.CreateDirectory(ServiceInfo.Directory);
        CopyExe();
        ServiceInfo.SaveOwner(owner);
        if (!ServiceInfo.IsInstalled) CreateService();
        using (var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceInfo.Name, writable: true)!)
        {
            key.SetValue("Description", "Cho phép điều khiển máy này từ xa qua Tailscale, kể cả màn hình khóa và hộp thoại UAC.");
            // .NET giải nén thư viện ra thư mục tạm; phải trỏ về nơi người dùng thường không ghi được để không bị cài file giả.
            key.SetValue("Environment", new[] { "DOTNET_BUNDLE_EXTRACT_BASE_DIR=" + Path.Combine(ServiceInfo.Directory, "runtime") }, RegistryValueKind.MultiString);
        }
        RunSc($"failure {ServiceInfo.Name} reset= 86400 actions= restart/5000/restart/5000/restart/30000");
        // Biểu tượng ở khay luôn hiện để người ngồi trước máy biết khi nào đang bị điều khiển.
        using (var run = Registry.LocalMachine.CreateSubKey(RunKey)) run.SetValue(AppName, $"\"{ServiceInfo.ExePath}\" --tray");
        using (var uninstall = Registry.LocalMachine.CreateSubKey(UninstallKey))
        {
            uninstall.SetValue("DisplayName", AppName);
            uninstall.SetValue("DisplayIcon", ServiceInfo.ExePath);
            uninstall.SetValue("DisplayVersion", ServiceInfo.ThisVersion);
            uninstall.SetValue("UninstallString", $"\"{ServiceInfo.ExePath}\" --uninstall-service");
            uninstall.SetValue("NoModify", 1);
            uninstall.SetValue("NoRepair", 1);
        }
        StartService();
    }

    public static void Uninstall()
    {
        StopService();
        var manager = OpenSCManager(IntPtr.Zero, IntPtr.Zero, 1 /* CONNECT */);
        if (manager == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var service = OpenService(manager, ServiceInfo.Name, 0x10000 /* DELETE */);
            if (service != IntPtr.Zero)
            {
                bool deleted = DeleteService(service);
                var error = new Win32Exception();
                CloseServiceHandle(service);
                if (!deleted && error.NativeErrorCode != 1072 /* đã đánh dấu xóa */) throw error;
            }
        }
        finally { CloseServiceHandle(manager); }
        ServiceInfo.DeleteConfig();
        using (var run = Registry.LocalMachine.OpenSubKey(RunKey, writable: true)) run?.DeleteValue(AppName, throwOnMissingValue: false);
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        DeleteFiles();
    }

    private static void CopyExe()
    {
        var source = Environment.ProcessPath!;
        if (string.Equals(source, ServiceInfo.ExePath, StringComparison.OrdinalIgnoreCase)) return;
        foreach (var old in Directory.GetFiles(ServiceInfo.Directory, "*.old"))
            try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // Cửa sổ bản cũ có thể đang mở và giữ file: Windows cho đổi tên file đang chạy, chỉ không cho ghi đè.
        if (File.Exists(ServiceInfo.ExePath)) File.Move(ServiceInfo.ExePath, $"{ServiceInfo.ExePath}.{DateTime.Now:yyyyMMddHHmmss}.old");
        File.Copy(source, ServiceInfo.ExePath);
    }

    private static void DeleteFiles()
    {
        if (!Directory.Exists(ServiceInfo.Directory)) return;
        const uint atReboot = 4;
        foreach (var file in Directory.GetFiles(ServiceInfo.Directory, "*", SearchOption.AllDirectories))
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MoveFileEx(file, null, atReboot); }
        foreach (var dir in Directory.GetDirectories(ServiceInfo.Directory, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).Append(ServiceInfo.Directory))
            try { Directory.Delete(dir); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { MoveFileEx(dir, null, atReboot); }
    }

    private static void CreateService()
    {
        var manager = OpenSCManager(IntPtr.Zero, IntPtr.Zero, 3 /* CONNECT | CREATE_SERVICE */);
        if (manager == IntPtr.Zero) throw new Win32Exception();
        try
        {
            var service = ServiceNative.CreateService(manager, ServiceInfo.Name, AppName, 0xF01FF, 0x10 /* WIN32_OWN_PROCESS */, 2 /* AUTO_START */, 1,
                $"\"{ServiceInfo.ExePath}\" --service", IntPtr.Zero, IntPtr.Zero, "Tcpip\0", IntPtr.Zero, IntPtr.Zero);
            if (service == IntPtr.Zero) throw new Win32Exception();
            CloseServiceHandle(service);
        }
        finally { CloseServiceHandle(manager); }
    }

    private static void StopService()
    {
        if (!ServiceInfo.IsInstalled) return;
        using var service = new ServiceController(ServiceInfo.Name);
        if (service.Status == ServiceControllerStatus.Stopped) return;
        if (service.Status != ServiceControllerStatus.StopPending) service.Stop();
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
    }

    private static void StartService()
    {
        using var service = new ServiceController(ServiceInfo.Name);
        service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    }

    private static void RunSc(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe"), arguments) { UseShellExecute = false, CreateNoWindow = true });
        process?.WaitForExit(5000);
    }
}
