using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace NdvRemote.Video;

/// <summary>Một thiết bị Direct3D dùng chung cho chụp/vẽ và bộ nén/giải nén, nhờ vậy hình không phải đi vòng qua RAM.</summary>
internal sealed unsafe class GpuDevice : IDisposable
{
    /// <summary>
    /// Khóa chung cho mọi việc tạo/hủy thiết bị đồ họa và bộ nén/giải nén trong app. Driver Intel crash nếu một luồng
    /// đang hủy trong khi luồng khác đang tạo, ví dụ lúc phiên cũ đóng còn phiên mới vừa nối lại.
    /// Luôn lấy khóa này trước các khóa khác.
    /// </summary>
    public static readonly object LifetimeLock = new();

    private readonly object _lock = new();
    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;
    private ComPtr<IMFDXGIDeviceManager> _manager;

    /// <param name="adapter">Card đồ họa cần dùng, null là card mặc định.</param>
    public GpuDevice(IDXGIAdapter* adapter)
    {
        lock (LifetimeLock) Open(adapter);
    }

    private void Open(IDXGIAdapter* adapter)
    {
        Com.EnsureMediaFoundation();
        _device = Com.CreateDevice(adapter, out _context);
        // Bộ nén/giải nén dùng thiết bị này từ luồng riêng của nó, nên bắt buộc phải bật khóa đa luồng.
        using ComPtr<ID3D11Multithread> threads = default;
        if (_context.Get()->QueryInterface(__uuidof<ID3D11Multithread>(), (void**)threads.GetAddressOf()).Value < 0) return;
        threads.Get()->SetMultithreadProtected(true);
        uint token;
        fixed (ComPtr<IMFDXGIDeviceManager>* p = &_manager)
            if (MFCreateDXGIDeviceManager(&token, p->GetAddressOf()).Value < 0) return;
        if (_manager.Get()->ResetDevice((IUnknown*)_device.Get(), token).Value >= 0) return;
        _manager.Dispose();
        _manager = default;
    }

    public ID3D11Device* Device => _device.Get();
    public ID3D11DeviceContext* Context => _context.Get();
    /// <summary>Card vừa bị khởi động lại hoặc rút ra; lỗi lúc này không phải do bộ nén.</summary>
    public bool IsLost
    {
        get { lock (_lock) return _device.Get() == null || _device.Get()->GetDeviceRemovedReason().Value < 0; }
    }

    /// <summary>Cho bộ nén/giải nén dùng chung thiết bị. Trả về false nếu nó không hỗ trợ.</summary>
    public bool TryAttach(IMFTransform* mft)
    {
        lock (_lock)
        {
            if (_manager.Get() == null) return false;
            using ComPtr<IMFAttributes> attrs = default;
            if (mft->GetAttributes(attrs.GetAddressOf()).Value < 0 || attrs.Get() == null) return false;
            uint aware;
            fixed (Guid* key = &MF.MF_SA_D3D11_AWARE)
                if (attrs.Get()->GetUINT32(key, &aware).Value < 0 || aware == 0) return false;
            return mft->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)_manager.Get()).Value >= 0;
        }
    }

    public void Dispose()
    {
        lock (LifetimeLock)
        lock (_lock)
        {
            if (_context.Get() != null)
            {
                _context.Get()->ClearState();
                _context.Get()->Flush();
            }
            _manager.Dispose();
            _manager = default;
            _context.Dispose();
            _context = default;
            _device.Dispose();
            _device = default;
        }
    }
}
