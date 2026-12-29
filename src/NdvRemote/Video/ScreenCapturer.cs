using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;
using Rectangle = System.Drawing.Rectangle;

namespace NdvRemote.Video;

internal enum CaptureResult { NewFrame, NoChange, Lost }

/// <summary>
/// Chụp màn hình chính bằng Desktop Duplication, trả về NV12 đã co về kích thước cần gửi.
/// Khi Windows thu hồi quyền chụp (UAC, khóa máy, đổi độ phân giải) thì trả về Lost và phải tạo lại đối tượng.
/// </summary>
internal sealed unsafe class ScreenCapturer : IDisposable
{
    /// <summary>Số khung GPU xoay vòng: khung chờ, khung đang nén, khung mới nhất và phần dự trữ cho bộ nén giữ lại.</summary>
    public const int GpuSlots = 6;

    private readonly ComPtr<ID3D11Texture2D>[] _slots = new ComPtr<ID3D11Texture2D>[GpuSlots];
    private GpuDevice? _gpu;
    private ComPtr<IDXGIOutputDuplication> _duplication;
    private ComPtr<ID3D11Texture2D> _desktop;
    private ComPtr<ID3D11Texture2D> _nv12;
    private ComPtr<ID3D11Texture2D> _staging;
    private VideoConverter? _converter;

    public GpuDevice Gpu => _gpu!;
    public int ScreenWidth { get; private set; }
    public int ScreenHeight { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public ScreenCapturer()
    {
        try { lock (GpuDevice.LifetimeLock) Open(); }
        catch { Dispose(); throw; }
    }

    private void Open()
    {
        using ComPtr<IDXGIFactory1> factory = default;
        Com.Check(CreateDXGIFactory1(__uuidof<IDXGIFactory1>(), (void**)factory.GetAddressOf()), "CreateDXGIFactory1");
        for (uint a = 0; ; a++)
        {
            using ComPtr<IDXGIAdapter1> adapter = default;
            if (factory.Get()->EnumAdapters1(a, adapter.GetAddressOf()).Value < 0) break;
            for (uint o = 0; ; o++)
            {
                using ComPtr<IDXGIOutput> output = default;
                if (adapter.Get()->EnumOutputs(o, output.GetAddressOf()).Value < 0) break;
                DXGI_OUTPUT_DESC desc;
                Com.Check(output.Get()->GetDesc(&desc), "IDXGIOutput.GetDesc");
                // Màn hình chính luôn có góc trên trái ở (0, 0).
                if (!desc.AttachedToDesktop || desc.DesktopCoordinates.left != 0 || desc.DesktopCoordinates.top != 0) continue;

                _gpu = new GpuDevice((IDXGIAdapter*)adapter.Get());
                using ComPtr<IDXGIOutput1> output1 = default;
                Com.Check(output.Get()->QueryInterface(__uuidof<IDXGIOutput1>(), (void**)output1.GetAddressOf()), "IDXGIOutput1");
                fixed (ComPtr<IDXGIOutputDuplication>* p = &_duplication) Com.Check(output1.Get()->DuplicateOutput((IUnknown*)_gpu!.Device, p->GetAddressOf()), "DuplicateOutput");
                ScreenWidth = desc.DesktopCoordinates.right;
                ScreenHeight = desc.DesktopCoordinates.bottom;
                if (!Com.TryCreateTexture(_gpu!.Device, (uint)ScreenWidth, (uint)ScreenHeight, DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                        D3D11_USAGE.D3D11_USAGE_DEFAULT, 0x20 /* RENDER_TARGET */, 0, ref _desktop))
                    throw new InvalidOperationException("Không tạo được texture màn hình.");
                return;
            }
        }
        throw new InvalidOperationException("Không tìm thấy màn hình chính.");
    }

    /// <summary>Chọn kích thước khung gửi đi; giữ tỉ lệ và luôn là số chẵn vì H.264 yêu cầu vậy.</summary>
    public void SetOutputSize(int maxHeight)
    {
        double scale = Math.Min(1.0, maxHeight / (double)ScreenHeight);
        scale = Math.Min(scale, 4096.0 / Math.Max(ScreenWidth, ScreenHeight));
        Width = Math.Max(2, (int)Math.Round(ScreenWidth * scale) & ~1);
        Height = Math.Max(2, (int)Math.Round(ScreenHeight * scale) & ~1);

        _converter?.Dispose();
        _converter = null;
        _converter = new VideoConverter(_gpu!.Device, _gpu!.Context, ScreenWidth, ScreenHeight, Width, Height, toYuv: true);
        if (!Com.TryCreateTexture(_gpu!.Device, (uint)Width, (uint)Height, DXGI_FORMAT.DXGI_FORMAT_NV12,
                D3D11_USAGE.D3D11_USAGE_DEFAULT, 0x20, 0, ref _nv12) ||
            !Com.TryCreateTexture(_gpu!.Device, (uint)Width, (uint)Height, DXGI_FORMAT.DXGI_FORMAT_NV12,
                D3D11_USAGE.D3D11_USAGE_STAGING, 0, 0x20000 /* CPU_ACCESS_READ */, ref _staging))
            throw new InvalidOperationException("Card đồ họa không hỗ trợ NV12.");
        foreach (ref var slot in _slots.AsSpan())
        {
            slot.Dispose();
            slot = default;
        }
    }

    /// <summary>Đổi ảnh vừa chụp sang NV12 và để nguyên trên card đồ họa cho bộ nén dùng thẳng.</summary>
    public ID3D11Texture2D* RenderNv12(int slot)
    {
        ref var texture = ref _slots[slot];
        const uint renderTarget = 0x20, videoEncoder = 0x400;
        if (texture.Get() == null &&
            !Com.TryCreateTexture(_gpu!.Device, (uint)Width, (uint)Height, DXGI_FORMAT.DXGI_FORMAT_NV12, D3D11_USAGE.D3D11_USAGE_DEFAULT, renderTarget | videoEncoder, 0, ref texture) &&
            !Com.TryCreateTexture(_gpu!.Device, (uint)Width, (uint)Height, DXGI_FORMAT.DXGI_FORMAT_NV12, D3D11_USAGE.D3D11_USAGE_DEFAULT, renderTarget, 0, ref texture))
            throw new InvalidOperationException("Card đồ họa không hỗ trợ NV12.");
        var target = new Rectangle(0, 0, Width, Height);
        _converter!.Convert(_desktop.Get(), new Rectangle(0, 0, ScreenWidth, ScreenHeight), texture.Get(), target, target);
        return texture.Get();
    }

    public ID3D11Texture2D* GetSlot(int slot) => _slots[slot].Get();

    public CaptureResult Capture(int timeoutMs)
    {
        DXGI_OUTDUPL_FRAME_INFO info;
        using ComPtr<IDXGIResource> resource = default;
        var hr = _duplication.Get()->AcquireNextFrame((uint)timeoutMs, &info, resource.GetAddressOf());
        if (hr.Value == DXGI.DXGI_ERROR_WAIT_TIMEOUT) return CaptureResult.NoChange;
        if (hr.Value < 0) return CaptureResult.Lost;
        try
        {
            if (info.LastPresentTime.QuadPart == 0) return CaptureResult.NoChange; // chỉ có con trỏ di chuyển
            using ComPtr<ID3D11Texture2D> frame = default;
            Com.Check(resource.Get()->QueryInterface(__uuidof<ID3D11Texture2D>(), (void**)frame.GetAddressOf()), "ID3D11Texture2D");
            _gpu!.Context->CopyResource((ID3D11Resource*)_desktop.Get(), (ID3D11Resource*)frame.Get());
            return CaptureResult.NewFrame;
        }
        finally { _duplication.Get()->ReleaseFrame(); }
    }

    /// <summary>Đổi ảnh vừa chụp sang NV12 và chép vào bộ nhớ thường, các dòng sát nhau.</summary>
    public void ReadNv12(byte[] destination)
    {
        var target = new Rectangle(0, 0, Width, Height);
        _converter!.Convert(_desktop.Get(), new Rectangle(0, 0, ScreenWidth, ScreenHeight), _nv12.Get(), target, target);
        _gpu!.Context->CopyResource((ID3D11Resource*)_staging.Get(), (ID3D11Resource*)_nv12.Get());
        D3D11_MAPPED_SUBRESOURCE map;
        Com.Check(_gpu!.Context->Map((ID3D11Resource*)_staging.Get(), 0, D3D11_MAP.D3D11_MAP_READ, 0, &map), "Map");
        try
        {
            int rows = Height * 3 / 2;
            for (int y = 0; y < rows; y++)
                new ReadOnlySpan<byte>((byte*)map.pData + (long)y * map.RowPitch, Width).CopyTo(destination.AsSpan(y * Width, Width));
        }
        finally { _gpu!.Context->Unmap((ID3D11Resource*)_staging.Get(), 0); }
    }

    public void Dispose()
    {
        lock (GpuDevice.LifetimeLock) Close();
    }

    private void Close()
    {
        _converter?.Dispose();
        _converter = null;
        _staging.Dispose();
        _nv12.Dispose();
        _desktop.Dispose();
        _duplication.Dispose();
        foreach (ref var slot in _slots.AsSpan())
        {
            slot.Dispose();
            slot = default;
        }
        _gpu?.Dispose();
    }
}
