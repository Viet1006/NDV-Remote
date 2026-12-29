using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using NdvRemote.Net;

namespace NdvRemote.Service;

/// <summary>Tên, đường dẫn và cấu hình của chế độ hệ thống.</summary>
internal static class ServiceInfo
{
    public const string Name = "NdvRemoteService";
    public const string PipeName = "NdvRemote.Agent";
    public const string PeerPipeName = "NdvRemote.Peer";
    private const string ConfigKey = @"SOFTWARE\NDV Remote\Service";

    /// <summary>Phải nằm trong Program Files: người dùng thường không sửa được file mà service chạy bằng quyền hệ thống.</summary>
    public static string Directory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NDV Remote");
    public static string ExePath => Path.Combine(Directory, "NdvRemote.exe");
    public static string LogPath => Path.Combine(Directory, "service.log");

    public static string ThisVersion => Application.ProductVersion.Split('+')[0];

    /// <summary>Bản đang được service dùng, null nếu không đọc được.</summary>
    public static string? InstalledVersion
    {
        get
        {
            try { return System.Diagnostics.FileVersionInfo.GetVersionInfo(ExePath).ProductVersion?.Split('+')[0]; }
            catch (FileNotFoundException) { return null; }
        }
    }

    /// <summary>Service đang dùng bản cũ hơn app này.</summary>
    public static bool IsOutdated => InstalledVersion is { } installed && Version.TryParse(installed, out var old) && Version.TryParse(ThisVersion, out var current) && old < current;

    public static bool IsInstalled
    {
        get
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Name);
            return key != null;
        }
    }

    /// <summary>Lưu tài khoản Tailscale được phép điều khiển và các máy của nó. Chỉ SYSTEM và Administrators đọc, sửa được.</summary>
    public static void SaveOwner(TailnetInfo info)
    {
        var security = new RegistrySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(sid, null), RegistryRights.FullControl,
                InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        using var key = Registry.LocalMachine.CreateSubKey(ConfigKey, RegistryKeyPermissionCheck.ReadWriteSubTree, security);
        key.SetAccessControl(security); // khóa có thể đã tồn tại từ lần cài trước
        key.SetValue("Owner", info.Owner, RegistryValueKind.QWord);
        key.SetValue("Devices", info.Devices.Select(d => d.ToString()).ToArray(), RegistryValueKind.MultiString);
        key.DeleteValue("Credential", throwOnMissingValue: false); // mật khẩu của bản 0.4.0 trở về trước
    }

    public static TailnetInfo? LoadOwner()
    {
        using var key = Registry.LocalMachine.OpenSubKey(ConfigKey);
        if (key?.GetValue("Owner") is not long owner) return null;
        var devices = key.GetValue("Devices") as string[] ?? [];
        return new TailnetInfo(owner, [.. devices.Select(d => IPAddress.TryParse(d, out var ip) ? ip : null).OfType<IPAddress>()]);
    }

    public static void DeleteConfig() => Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\NDV Remote", throwOnMissingSubKey: false);

    public static void Log(string message)
    {
        try
        {
            if (new FileInfo(LogPath) is { Exists: true, Length: > 512 * 1024 }) File.Delete(LogPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{Environment.ProcessId}] {message}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
