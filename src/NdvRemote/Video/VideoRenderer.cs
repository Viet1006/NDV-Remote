using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;
using Rectangle = System.Drawing.Rectangle;

namespace NdvRemote.Video;

/// <summary>Vẽ khung NV12 lên một cửa sổ, giữ tỉ lệ và chèn viền đen. Gọi được từ nhiều luồng.</summary>
internal sealed unsafe class VideoRenderer : IDisposable
{
    private readonly object _lock = new();
    private readonly GpuDevice _gpu;
    private ComPtr<IDXGISwapChain1> _swapChain;
    private ComPtr<ID3D11Texture2D> _frame;
    private VideoConverter? _converter;
    private int _targetW, _targetH, _codedW, _codedH, _videoW, _videoH;
    private bool _hasFrame, _disposed;

    public VideoRenderer(IntPtr window, int width, int height)
    {
        (_targetW, _targetH) = (Math.Max(1, width), Math.Max(1, height));
        _gpu = new GpuDevice(null);
        try
        {
            using ComPtr<IDXGIDevice1> dxgi = default;
            Com.Check(_gpu.Device->QueryInterface(__uuidof<IDXGIDevice1>(), (void**)dxgi.GetAddressOf()), "IDXGIDevice1");
            dxgi.Get()->SetMaximumFrameLatency(1);
            using ComPtr<IDXGIAdapter> adapter = default;
            Com.Check(dxgi.Get()->GetAdapter(adapter.GetAddressOf()), "GetAdapter");
            using ComPtr<IDXGIFactory2> factory = default;
            Com.Check(adapter.Get()->GetParent(__uuidof<IDXGIFactory2>(), (void**)factory.GetAddressOf()), "IDXGIFactory2");
            DXGI_SWAP_CHAIN_DESC1 d = default;
            d.Width = (uint)_targetW;
            d.Height = (uint)_targetH;
            d.Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM;
            d.SampleDesc.Count = 1;
            d.BufferUsage = 0x20; // RENDER_TARGET_OUTPUT
            d.BufferCount = 2;
            d.Scaling = DXGI_SCALING.DXGI_SCALING_NONE;
            d.SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_DISCARD;
            d.AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_IGNORE;
            var hwnd = (HWND)window;
            fixed (ComPtr<IDXGISwapChain1>* p = &_swapChain) Com.Check(factory.Get()->CreateSwapChainForHwnd((IUnknown*)_gpu.Device, hwnd, &d, null, null, p->GetAddressOf()), "CreateSwapChainForHwnd");
            factory.Get()->MakeWindowAssociation(hwnd, 2 /* NO_ALT_ENTER */);
        }
        catch { Dispose(); throw; }
    }

    /// <summary>Bộ giải nén dùng chung thiết bị này để đưa thẳng khung hình sang phần vẽ.</summary>
    public GpuDevice Gpu => _gpu;

    /// <summary>Vùng chứa hình trong khung vẽ, dùng cho cả vẽ lẫn quy đổi tọa độ chuột.</summary>
    public static Rectangle Fit(int videoW, int videoH, int targetW, int targetH)
    {
        if (videoW <= 0 || videoH <= 0 || targetW <= 0 || targetH <= 0) return Rectangle.Empty;
        double scale = Math.Min(targetW / (double)videoW, targetH / (double)videoH);
        int w = Math.Clamp((int)Math.Round(videoW * scale), 1, targetW), h = Math.Clamp((int)Math.Round(videoH * scale), 1, targetH);
        return new Rectangle((targetW - w) / 2, (targetH - h) / 2, w, h);
    }

    public void Resize(int width, int height)
    {
        lock (_lock)
        {
            if (_disposed || width <= 0 || height <= 0 || (width == _targetW && height == _targetH)) return;
            (_targetW, _targetH) = (width, height);
            _converter?.Dispose();
            _converter = null;
            _gpu.Context->ClearState();
            _gpu.Context->Flush();
            Com.Check(_swapChain.Get()->ResizeBuffers(0, (uint)width, (uint)height, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0), "ResizeBuffers");
            Draw();
        }
    }

    public void Show(in DecodedFrame frame)
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (frame.CodedWidth != _codedW || frame.CodedHeight != _codedH)
            {
                (_codedW, _codedH) = (frame.CodedWidth, frame.CodedHeight);
                CreateFrameTexture();
                _converter?.Dispose();
                _converter = null;
            }
            (_videoW, _videoH) = (frame.Width, frame.Height);
            var target = (ID3D11Resource*)_frame.Get();
            // Chép ra texture riêng để còn vẽ lại khi đổi cỡ cửa sổ mà không giữ mất khung của bộ giải nén.
            if (frame.Texture != null) _gpu.Context->CopySubresourceRegion(target, 0, 0, 0, 0, (ID3D11Resource*)frame.Texture, frame.Slice, null);
            else _gpu.Context->UpdateSubresource(target, 0, null, frame.Data, (uint)frame.CodedWidth, 0);
            _hasFrame = true;
            Draw();
        }
    }

    private void CreateFrameTexture()
    {
        // Mỗi hãng card chấp nhận cờ khác nhau cho texture NV12 dùng làm đầu vào.
        foreach (uint bind in (ReadOnlySpan<uint>)[0x200 /* DECODER */, 0x20 /* RENDER_TARGET */, 0x8 /* SHADER_RESOURCE */, 0])
            if (Com.TryCreateTexture(_gpu.Device, (uint)_codedW, (uint)_codedH, DXGI_FORMAT.DXGI_FORMAT_NV12,
                    D3D11_USAGE.D3D11_USAGE_DEFAULT, bind, 0, ref _frame)) return;
        throw new InvalidOperationException("Card đồ họa không hỗ trợ NV12.");
    }

    public void Redraw()
    {
        lock (_lock)
            if (!_disposed) Draw();
    }

    private void Draw()
    {
        if (!_hasFrame) return;
        _converter ??= new VideoConverter(_gpu.Device, _gpu.Context, _codedW, _codedH, _targetW, _targetH, toYuv: false);
        using (ComPtr<ID3D11Texture2D> back = default)
        {
            Com.Check(_swapChain.Get()->GetBuffer(0, __uuidof<ID3D11Texture2D>(), (void**)back.GetAddressOf()), "GetBuffer");
            _converter.Convert(_frame.Get(), new Rectangle(0, 0, _videoW, _videoH), back.Get(),
                new Rectangle(0, 0, _targetW, _targetH), Fit(_videoW, _videoH, _targetW, _targetH));
        }
        Com.Check(_swapChain.Get()->Present(0, 0), "Present");
    }

    public void Dispose()
    {
        lock (GpuDevice.LifetimeLock)
        lock (_lock)
        {
            _disposed = true;
            _converter?.Dispose();
            _converter = null;
            _frame.Dispose();
            _frame = default;
            _swapChain.Dispose();
            _swapChain = default;
            _gpu.Dispose();
        }
    }
}
