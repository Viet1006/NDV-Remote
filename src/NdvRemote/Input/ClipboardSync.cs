using System.Runtime.InteropServices;
using NdvRemote.Net;
using static NdvRemote.Input.Native;

namespace NdvRemote.Input;

/// <summary>Theo dõi và đặt chữ trong clipboard. Phải dùng trên luồng giao diện.</summary>
internal sealed class ClipboardSync : NativeWindow, IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private string? _last;

    /// <summary>Người dùng máy này vừa copy đoạn chữ mới.</summary>
    public event Action<string>? TextCopied;

    public ClipboardSync()
    {
        CreateHandle(new CreateParams { Parent = -3 /* HWND_MESSAGE */ });
        AddClipboardFormatListener(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != WmClipboardUpdate || Read() is not { } text || text == _last) return;
        _last = text;
        TextCopied?.Invoke(text);
    }

    public static string? Read()
    {
        try
        {
            if (!Clipboard.ContainsText()) return null;
            var text = Clipboard.GetText();
            return text.Length is > 0 and <= Protocol.MaxClipboardChars ? text : null;
        }
        catch (ExternalException) { return null; } // chương trình khác đang giữ clipboard
    }

    public void Set(string text)
    {
        if (text.Length == 0 || text == Read()) return;
        _last = text; // tránh gửi ngược lại máy vừa gửi sang
        try { Clipboard.SetDataObject(text, true, 5, 40); }
        catch (ExternalException) { }
    }

    public void Dispose()
    {
        RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}
