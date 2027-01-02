using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using NdvRemote.Net;
using static NdvRemote.Input.Native;

namespace NdvRemote.Input;

/// <summary>Theo dõi và đặt chữ, hình trong clipboard. Phải dùng trên luồng giao diện.</summary>
internal sealed class ClipboardSync : NativeWindow, IDisposable
{
    private const int WmClipboardUpdate = 0x031D;
    private const string Png = "PNG";
    /// <summary>Đánh dấu hình do máy kia gửi sang, để không gửi ngược lại.</summary>
    private const string FromPeer = "NdvRemote.FromPeer";

    // Một lần copy hình thường báo nhiều lần liên tiếp: đợi yên rồi mới đọc.
    private readonly System.Windows.Forms.Timer _settle = new() { Interval = 150 };
    private string? _last;
    private byte[]? _lastImage;
    private int _version;

    /// <summary>Người dùng máy này vừa copy đoạn chữ mới.</summary>
    public event Action<string>? TextCopied;
    /// <summary>Người dùng máy này vừa copy hình mới (PNG). Không ai nghe thì không đọc hình.</summary>
    public event Action<byte[]>? ImageCopied;

    public ClipboardSync()
    {
        CreateHandle(new CreateParams { Parent = -3 /* HWND_MESSAGE */ });
        AddClipboardFormatListener(Handle);
        _settle.Tick += async (_, _) => { _settle.Stop(); await CheckImage(); };
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != WmClipboardUpdate) return;
        _version++;
        _settle.Stop();
        if (Read() is not { } text)
        {
            if (ImageCopied != null) _settle.Start();
            return;
        }
        if (text == _last) return;
        (_last, _lastImage) = (text, null);
        TextCopied?.Invoke(text);
    }

    private async Task CheckImage()
    {
        int version = _version;
        var image = await ReadImage();
        if (image == null || version != _version || _lastImage is { } last && last.AsSpan().SequenceEqual(image)) return;
        (_last, _lastImage) = (null, image);
        ImageCopied?.Invoke(image);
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

    /// <summary>Hình đang copy ở máy này, null nếu không có hoặc là hình máy kia gửi sang. Nén PNG ở luồng nền.</summary>
    public static async Task<byte[]?> ReadImage()
    {
        Bitmap bitmap;
        try
        {
            if (Clipboard.GetDataObject() is not { } data || data.GetDataPresent(FromPeer) || data.GetDataPresent(DataFormats.FileDrop)) return null;
            // Trình duyệt và nhiều app đặt sẵn PNG, giữ được nền trong suốt.
            if (data.GetData(Png) is MemoryStream stream && stream.ToArray() is var png && ImageChannel.IsPng(png)) return png;
            if (Clipboard.GetImage() is not { } image) return null;
            using (image) bitmap = new Bitmap(image);
        }
        catch (Exception e) when (e is ExternalException or ArgumentException or OutOfMemoryException) { return null; }
        return await Task.Run(() =>
        {
            using (bitmap)
            using (var output = new MemoryStream())
            {
                try { bitmap.Save(output, ImageFormat.Png); }
                catch (ExternalException) { return null; }
                var result = output.ToArray();
                return ImageChannel.IsPng(result) ? result : null;
            }
        });
    }

    public void Set(string text)
    {
        if (text.Length == 0 || text == Read()) return;
        (_last, _lastImage) = (text, null); // tránh gửi ngược lại máy vừa gửi sang
        try { Clipboard.SetDataObject(text, true, 5, 40); }
        catch (ExternalException) { }
    }

    public async Task SetImage(byte[] png)
    {
        int version = _version;
        using var bitmap = await Task.Run(() => Flatten(png));
        if (bitmap == null || version != _version) return; // hình hỏng, hoặc máy này vừa copy thứ khác
        var data = new DataObject();
        data.SetData(Png, false, new MemoryStream(png));
        data.SetData(DataFormats.Bitmap, true, bitmap);
        data.SetData(FromPeer, false, new MemoryStream([1]));
        (_last, _lastImage) = (null, null);
        try { Clipboard.SetDataObject(data, true, 5, 40); }
        catch (ExternalException) { }
    }

    /// <summary>App không đọc được PNG sẽ lấy bản này; nền trong suốt đổi thành trắng, nếu không sẽ thành đen.</summary>
    private static Bitmap? Flatten(byte[] png)
    {
        try
        {
            using var image = Image.FromStream(new MemoryStream(png));
            var bitmap = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppRgb);
            using var g = Graphics.FromImage(bitmap);
            g.Clear(Color.White);
            g.DrawImage(image, new Rectangle(0, 0, image.Width, image.Height));
            return bitmap;
        }
        catch (Exception e) when (e is ArgumentException or ExternalException or OutOfMemoryException) { return null; }
    }

    public void Dispose()
    {
        _settle.Dispose();
        RemoveClipboardFormatListener(Handle);
        DestroyHandle();
    }
}
