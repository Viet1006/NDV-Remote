using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NdvRemote.App;

internal sealed class SavedDevice
{
    public string Address { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Chỉ có khi máy đó chạy bản 0.4.0 trở về trước, còn đặt mật khẩu.</summary>
    public string? Password { get; set; }
}

/// <summary>Cài đặt lưu trong %APPDATA%. Mật khẩu được mã hóa bằng DPAPI, chỉ tài khoản Windows này giải mã được.</summary>
internal sealed class Settings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private string _path = "";

    public bool Sharing { get; set; } = true;
    /// <summary>Tự cài chế độ hệ thống khi mở app. Tắt khi người dùng đã gỡ nó, để không cài lại ngoài ý muốn.</summary>
    public bool AutoSystemMode { get; set; } = true;
    public string LastAddress { get; set; } = "";
    public int Quality { get; set; } = Net.QualityPreset.Default;
    public bool CaptureSystemKeys { get; set; } = true;
    /// <summary>Nơi lưu file nhận được; để trống thì dùng thư mục Downloads.</summary>
    public string? ReceiveFolder { get; set; }
    public List<SavedDevice> Devices { get; set; } = [];

    public static Settings Load(string directory)
    {
        var path = Path.Combine(directory, "settings.json");
        Settings? s = null;
        try { if (File.Exists(path)) s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        s ??= new Settings();
        s._path = path;
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(this, Options));
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static string Protect(string text) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));

    public static string? Unprotect(string? data)
    {
        if (string.IsNullOrEmpty(data)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(data), null, DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }

    public string GetReceiveFolder() => string.IsNullOrWhiteSpace(ReceiveFolder) ? Net.FileNames.Downloads : ReceiveFolder;

    public string? GetDevicePassword(string address) => Unprotect(Devices.Find(d => d.Address == address)?.Password);

    public void RememberDevice(string address, string name, string? password)
    {
        Devices.RemoveAll(d => d.Address == address);
        Devices.Insert(0, new SavedDevice { Address = address, Name = name, Password = password == null ? null : Protect(password) });
        if (Devices.Count > 20) Devices.RemoveRange(20, Devices.Count - 20);
        LastAddress = address;
        Save();
    }
}
