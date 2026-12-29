using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using NdvRemote.Net;
using static NdvRemote.Input.Native;

namespace NdvRemote.Input;

/// <summary>Theo dõi hình con trỏ máy bị điều khiển. Máy điều khiển tự vẽ con trỏ nên di chuột không bị trễ theo mạng.</summary>
internal sealed class CursorTracker
{
    public const byte Hidden = 0, Standard = 1, Bitmap = 2;
    // Mũi tên, chữ I, chờ, chữ thập, mũi tên lên, các hướng kéo, cấm, bàn tay, đang chạy nền, trợ giúp.
    internal static readonly ushort[] StandardIds = [32512, 32513, 32514, 32515, 32516, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651];
    private static readonly Dictionary<IntPtr, ushort> StandardHandles =
        StandardIds.Select(id => (Handle: LoadCursor(IntPtr.Zero, id), Id: id)).Where(c => c.Handle != IntPtr.Zero)
            .GroupBy(c => c.Handle).ToDictionary(g => g.Key, g => g.First().Id);
    private IntPtr _last = -1;

    /// <summary>Trả về nội dung gói Cursor nếu con trỏ vừa đổi, ngược lại null.</summary>
    public byte[]? Poll()
    {
        var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info)) return null;
        // Cờ 2 = Windows tạm giấu con trỏ vì đang dùng cảm ứng; coi như vẫn hiện.
        var handle = info.Flags == 0 ? IntPtr.Zero : info.Cursor;
        if (handle == _last) return null;
        _last = handle;
        if (handle == IntPtr.Zero) return [Hidden];
        if (StandardHandles.TryGetValue(handle, out var id)) return new PacketWriter(3).U8(Standard).U16(id).ToArray();
        return Render(handle);
    }

    private static unsafe byte[]? Render(IntPtr cursor)
    {
        var copy = CopyIcon(cursor); // con trỏ gốc có thể bị chương trình kia hủy giữa chừng
        if (copy == IntPtr.Zero) return null;
        try
        {
            if (!GetIconInfo(copy, out var icon)) return null;
            int w, h;
            try
            {
                using var shape = System.Drawing.Image.FromHbitmap(icon.Color != IntPtr.Zero ? icon.Color : icon.Mask);
                (w, h) = (shape.Width, icon.Color != IntPtr.Zero ? shape.Height : shape.Height / 2);
            }
            finally
            {
                DeleteObject(icon.Mask);
                if (icon.Color != IntPtr.Zero) DeleteObject(icon.Color);
            }
            if (w is < 1 or > 256 || h is < 1 or > 256) return null;

            // Vẽ trên nền đen và nền trắng rồi so sánh để suy ra độ trong suốt, đúng với mọi loại con trỏ.
            var black = Draw(copy, w, h, Color.Black);
            var white = Draw(copy, w, h, Color.White);
            var pixels = new byte[w * h * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int diff = white[i + 1] - black[i + 1];
                if (diff < 0) // điểm đảo màu nền: thay bằng màu đen
                {
                    pixels[i + 3] = 255;
                    continue;
                }
                int alpha = 255 - diff;
                pixels[i + 3] = (byte)alpha;
                if (alpha == 0) continue;
                for (int c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Min(255, black[i + c] * 255 / alpha);
            }
            return new PacketWriter(pixels.Length + 9).U8(Bitmap).U16((ushort)w).U16((ushort)h)
                .U16((ushort)icon.HotX).U16((ushort)icon.HotY).Bytes(pixels).ToArray();
        }
        catch (Exception e) when (e is ExternalException or ArgumentException) { return null; }
        finally { DestroyIcon(copy); }
    }

    private static byte[] Draw(IntPtr cursor, int w, int h, Color background)
    {
        using var bitmap = new System.Drawing.Bitmap(w, h, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(background);
            var dc = g.GetHdc();
            try { DrawIconEx(dc, 0, 0, cursor, w, h, 0, IntPtr.Zero, 3 /* DI_NORMAL */); }
            finally { g.ReleaseHdc(dc); }
        }
        var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var bytes = new byte[w * h * 4];
            for (int y = 0; y < h; y++) Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * w * 4, w * 4);
            return bytes;
        }
        finally { bitmap.UnlockBits(data); }
    }

    /// <summary>Dựng con trỏ từ gói nhận được. Người gọi phải hủy <paramref name="ownedHandle"/> khi thôi dùng.</summary>
    public static Cursor? Parse(ReadOnlySpan<byte> packet, out IntPtr ownedHandle)
    {
        ownedHandle = IntPtr.Zero;
        var r = new PacketReader(packet);
        switch (r.U8())
        {
            case Hidden: return null;
            case Standard:
                var id = r.U16();
                return Array.IndexOf(StandardIds, id) >= 0 && LoadCursor(IntPtr.Zero, id) is var h && h != IntPtr.Zero ? new Cursor(h) : Cursors.Default;
        }
        int w = r.U16(), height = r.U16(), hotX = r.U16(), hotY = r.U16();
        if (w is < 1 or > 256 || height is < 1 or > 256) return Cursors.Default;
        var pixels = r.Bytes(w * height * 4).ToArray();
        using var color = new System.Drawing.Bitmap(w, height, PixelFormat.Format32bppArgb);
        var data = color.LockBits(new Rectangle(0, 0, w, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        for (int y = 0; y < height; y++) Marshal.Copy(pixels, y * w * 4, data.Scan0 + y * data.Stride, w * 4);
        color.UnlockBits(data);
        using var mask = new System.Drawing.Bitmap(w, height, PixelFormat.Format1bppIndexed);
        var icon = new IconInfo { IsIcon = 0, HotX = hotX, HotY = hotY, Color = color.GetHbitmap(Color.FromArgb(0)), Mask = mask.GetHbitmap() };
        ownedHandle = CreateIconIndirect(ref icon);
        DeleteObject(icon.Color);
        DeleteObject(icon.Mask);
        return ownedHandle == IntPtr.Zero ? Cursors.Default : new Cursor(ownedHandle);
    }
}
