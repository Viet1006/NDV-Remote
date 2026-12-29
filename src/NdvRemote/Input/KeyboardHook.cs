using System.Runtime.InteropServices;
using NdvRemote.Net;
using static NdvRemote.Input.Native;

namespace NdvRemote.Input;

/// <summary>Bắt phím ở mức hệ thống khi cửa sổ điều khiển đang được chọn, nhờ vậy gửi được cả phím Windows và Alt+Tab.</summary>
internal sealed class KeyboardHook : IDisposable
{
    private const int VkTab = 0x09, VkReturn = 0x0D, VkEscape = 0x1B, VkPacket = 0xE7;
    private readonly HookProc _proc; // giữ tham chiếu để bộ dọn rác không thu hồi
    private readonly HashSet<ushort> _down = [];
    private readonly HashSet<ushort> _local = [];
    private IntPtr _hook;

    public KeyboardHook() => _proc = Callback;

    public bool CaptureSystemKeys { get; set; } = true;
    public bool Enabled => _hook != IntPtr.Zero;
    public event Action<ushort, ushort, KeyFlags>? KeyPressed;
    /// <summary>Ctrl+Alt+Enter: vào/ra toàn màn hình, xử lý tại máy này chứ không gửi đi.</summary>
    public event Action? ToggleFullScreen;

    public void Enable()
    {
        if (Enabled) return;
        _down.Clear();
        _local.Clear();
        _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandle(IntPtr.Zero), 0);
    }

    public void Disable()
    {
        if (!Enabled) return;
        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private bool IsDown(params ReadOnlySpan<ushort> keys)
    {
        foreach (var k in keys) if (_down.Contains(k)) return true;
        return false;
    }

    private bool Ctrl => IsDown(0x11, 0xA2, 0xA3);
    private bool Alt => IsDown(0x12, 0xA4, 0xA5);

    private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code == 0)
        {
            var e = Marshal.PtrToStructure<KbdHook>(lParam);
            if (e.Extra != InjectedTag && Process(e)) return 1;
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    /// <summary>Trả về true nếu phím đã được gửi sang máy kia và máy này phải bỏ qua.</summary>
    internal bool Process(KbdHook e)
    {
        bool up = (e.Flags & 0x80) != 0;
        var vk = (ushort)e.Vk;
        if (vk == VkPacket) // ký tự do bộ gõ (Unikey...) tạo ra
        {
            KeyPressed?.Invoke(vk, (ushort)e.Scan, KeyFlags.Unicode | (up ? KeyFlags.Up : 0));
            return true;
        }

        if (up)
        {
            // Phím được nhấn trước khi bắt đầu bắt phím (vd. Alt+Tab vào cửa sổ này) phải nhả ở máy này, nếu không sẽ bị kẹt.
            if (_local.Remove(vk) || !_down.Remove(vk)) return false;
        }
        else if (!CaptureSystemKeys && IsSystemKey(vk))
        {
            _local.Add(vk);
            return false;
        }
        else
        {
            bool first = _down.Add(vk);
            if (vk == VkReturn && Ctrl && Alt)
            {
                if (first) ToggleFullScreen?.Invoke();
                return true;
            }
        }

        // Shift phải bị Windows gắn nhầm cờ "mở rộng"; gửi kèm cờ này thì máy kia không nhận ra phím.
        bool extended = (e.Flags & 1) != 0 && vk != 0xA1;
        KeyPressed?.Invoke(vk, (ushort)(e.Scan & 0xFF), (extended ? KeyFlags.Extended : 0) | (up ? KeyFlags.Up : 0));
        return true;
    }

    private bool IsSystemKey(ushort vk) =>
        vk is 0x5B or 0x5C || (vk == VkTab && Alt) || (vk == VkEscape && (Alt || Ctrl));

    public void Dispose() => Disable();
}
