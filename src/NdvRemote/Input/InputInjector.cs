using NdvRemote.Net;
using NdvRemote.Service;
using static NdvRemote.Input.Native;

namespace NdvRemote.Input;

/// <summary>Giả lập chuột và bàn phím trên máy bị điều khiển, nhớ phím đang giữ để nhả ra khi rớt mạng.</summary>
internal sealed unsafe class InputInjector
{
    private const uint MoveFlag = 0x0001, Absolute = 0x8000, WheelFlag = 0x0800, HWheelFlag = 0x1000;
    private const uint KeyExtended = 1, KeyUp = 2, KeyUnicode = 4, KeyScan = 8;
    private readonly object _lock = new();
    private readonly Dictionary<(ushort Vk, ushort Scan, KeyFlags Flags), bool> _keys = [];
    private readonly HashSet<MouseBtn> _buttons = [];

    // Tọa độ 0..65535 tính trên màn hình chính, đúng với quy ước của SendInput khi không dùng VIRTUALDESK.
    public void Move(ushort x, ushort y) => Mouse(MoveFlag | Absolute, x, y, 0);

    public void Button(MouseBtn button, bool down, ushort x, ushort y)
    {
        Move(x, y);
        lock (_lock)
        {
            if (down) _buttons.Add(button);
            else if (!_buttons.Remove(button)) return;
        }
        SendButton(button, down);
    }

    private static void SendButton(MouseBtn button, bool down)
    {
        var (flag, data) = button switch
        {
            MouseBtn.Left => (0x0002u, 0),
            MouseBtn.Right => (0x0008u, 0),
            MouseBtn.Middle => (0x0020u, 0),
            MouseBtn.X1 => (0x0080u, 1),
            MouseBtn.X2 => (0x0080u, 2),
            _ => (0u, 0),
        };
        if (flag != 0) Mouse(down ? flag : flag << 1, 0, 0, data);
    }

    public void Wheel(short delta, bool horizontal) => Mouse(horizontal ? HWheelFlag : WheelFlag, 0, 0, delta);

    /// <summary>Nhích chuột qua lại để màn hình đang tắt sáng lên.</summary>
    public void WakeDisplay()
    {
        Mouse(MoveFlag, 1, 0, 0);
        Mouse(MoveFlag, -1, 0, 0);
    }

    public void Key(ushort vk, ushort scan, KeyFlags flags)
    {
        var id = (vk, scan, flags & ~KeyFlags.Up);
        bool up = (flags & KeyFlags.Up) != 0;
        lock (_lock)
        {
            if (up) { if (!_keys.Remove(id)) return; }
            else _keys[id] = true;
        }
        SendKey(vk, scan, flags);
    }

    private static void SendKey(ushort vk, ushort scan, KeyFlags flags)
    {
        InputEvent e = default;
        e.Type = 1;
        e.U.Key.Extra = InjectedTag;
        if ((flags & KeyFlags.Up) != 0) e.U.Key.Flags |= KeyUp;
        if ((flags & KeyFlags.Unicode) != 0)
        {
            e.U.Key.Scan = scan;
            e.U.Key.Flags |= KeyUnicode;
        }
        else
        {
            if ((flags & KeyFlags.Extended) != 0) e.U.Key.Flags |= KeyExtended;
            e.U.Key.Vk = vk;
            e.U.Key.Scan = scan;
            // Pause, PrintScreen, NumLock và phím media không có mã quét đơn nên phải gửi theo mã phím ảo.
            if (scan != 0 && vk is not (0x13 or 0x2C or 0x90) && vk is < 0xA6 or > 0xB7) e.U.Key.Flags |= KeyScan;
        }
        Send(&e);
    }

    public void ReleaseAll()
    {
        (ushort Vk, ushort Scan, KeyFlags Flags)[] keys;
        MouseBtn[] buttons;
        lock (_lock)
        {
            keys = [.. _keys.Keys];
            buttons = [.. _buttons];
            _keys.Clear();
            _buttons.Clear();
        }
        foreach (var k in keys) SendKey(k.Vk, k.Scan, k.Flags | KeyFlags.Up);
        foreach (var b in buttons) SendButton(b, false);
    }

    private static void Send(InputEvent* e)
    {
        InputDesktop.SyncIfStale();
        if (SendInput(1, e, sizeof(InputEvent)) == 0 && InputDesktop.Sync()) SendInput(1, e, sizeof(InputEvent));
    }

    private static void Mouse(uint flags, int x, int y, int data)
    {
        InputEvent e = default;
        e.U.Mouse = new MouseInput { X = x, Y = y, Data = data, Flags = flags, Extra = InjectedTag };
        Send(&e);
    }
}
