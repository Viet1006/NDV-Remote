using static NdvRemote.Service.ServiceNative;

namespace NdvRemote.Service;

/// <summary>
/// Windows đặt UAC và màn hình khóa ở một "desktop" riêng (Winlogon). Muốn chụp hay bấm được thì luồng đang chạy
/// phải chuyển sang đúng desktop đang hiện. Chỉ tiến trình chạy quyền hệ thống mới vào được Winlogon.
/// </summary>
internal static unsafe class InputDesktop
{
    [ThreadStatic] private static IntPtr _handle;
    [ThreadStatic] private static string? _name;
    [ThreadStatic] private static long _checkedAt;

    /// <summary>Chỉ bật trong tiến trình do service mở; app thường không vào được desktop bảo mật nên không cần.</summary>
    public static bool Enabled { get; set; }

    /// <summary>Tên desktop mà luồng này đang gắn vào, để ghi nhật ký.</summary>
    public static string? CurrentName => _name;

    /// <summary>Chuyển luồng hiện tại sang desktop đang hiện. Trả về true nếu vừa đổi.</summary>
    public static bool Sync()
    {
        if (!Enabled) return false;
        _checkedAt = Environment.TickCount64;
        var desktop = OpenInputDesktop(0, false, 0x02000000 /* MAXIMUM_ALLOWED */);
        if (desktop == IntPtr.Zero) return false;
        var name = GetName(desktop);
        if (name == _name || !SetThreadDesktop(desktop))
        {
            CloseDesktop(desktop);
            return false;
        }
        if (_handle != IntPtr.Zero) CloseDesktop(_handle);
        (_handle, _name) = (desktop, name);
        return true;
    }

    /// <summary>Như Sync nhưng chỉ kiểm tra lại sau mỗi khoảng ngắn, để gọi được trước từng sự kiện chuột.</summary>
    public static bool SyncIfStale(int maxAgeMs = 200) => Enabled && Environment.TickCount64 - _checkedAt >= maxAgeMs && Sync();

    private static string GetName(IntPtr desktop)
    {
        var buffer = stackalloc char[64];
        return GetUserObjectInformation(desktop, 2 /* UOI_NAME */, buffer, 128, out _) ? new string(buffer) : "";
    }
}
