using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;
using Rectangle = System.Drawing.Rectangle;

namespace NdvRemote.Video;

/// <summary>
/// Hàm phụ trợ dùng chung khi gọi Direct3D / Media Foundation.
/// Chú ý: ComPtr nằm trong field của class phải được ghim bằng "fixed" trước khi đưa địa chỉ cho hàm native. Gọi thẳng
/// _field.GetAddressOf() là sai: bộ dọn rác có thể dời đối tượng giữa chừng, driver sẽ ghi đè lên bộ nhớ của thứ khác.
/// </summary>
internal static unsafe class Com
{
    private static readonly Lazy<bool> MfStarted = new(() =>
    {
        Check(MFStartup((uint)MF.MF_VERSION, 1 /* MFSTARTUP_LITE */), "MFStartup");
        return true;
    });

    public static void EnsureMediaFoundation() => _ = MfStarted.Value;

    public static void Check(HRESULT hr, string what)
    {
        if (hr.Value < 0) throw new COMException($"{what} lỗi 0x{hr.Value:X8}", hr.Value);
    }

    /// <summary>Vài driver báo thành công nhưng trả về con trỏ rỗng khi đang bận; coi đó là lỗi thường để còn thử cách khác.</summary>
    public static void CheckNotNull(void* pointer, string what)
    {
        if (pointer == null) throw new COMException($"{what} trả về rỗng.", unchecked((int)0x80004003));
    }

    public static void SetU32(void* attributes, in Guid key, uint value)
    {
        fixed (Guid* k = &key) Check(((IMFAttributes*)attributes)->SetUINT32(k, value), "SetUINT32");
    }

    public static void SetGuid(void* attributes, in Guid key, in Guid value)
    {
        fixed (Guid* k = &key) fixed (Guid* v = &value) Check(((IMFAttributes*)attributes)->SetGUID(k, v), "SetGUID");
    }

    public static void SetPair(void* attributes, in Guid key, uint high, uint low)
    {
        fixed (Guid* k = &key) Check(((IMFAttributes*)attributes)->SetUINT64(k, ((ulong)high << 32) | low), "SetUINT64");
    }

    public static Guid GetGuid(void* attributes, in Guid key)
    {
        Guid value;
        fixed (Guid* k = &key) return ((IMFAttributes*)attributes)->GetGUID(k, &value).Value >= 0 ? value : Guid.Empty;
    }

    /// <summary>Đặt thuộc tính codec. Trả về false nếu codec không hỗ trợ, vì hầu hết thuộc tính là tùy chọn.</summary>
    public static bool SetCodecU32(IMFTransform* mft, Guid key, uint value) => SetCodec(mft, key, 19 /* VT_UI4 */, value);

    public static bool SetCodecBool(IMFTransform* mft, Guid key, bool value) => SetCodec(mft, key, 11 /* VT_BOOL */, value ? 0xFFFFu : 0u);

    private static bool SetCodec(IMFTransform* mft, Guid key, ushort vt, uint value)
    {
        using ComPtr<ICodecAPI> api = default;
        if (mft->QueryInterface(__uuidof<ICodecAPI>(), (void**)api.GetAddressOf()).Value < 0) return false;
        VARIANT v = default;
        *(ushort*)&v = vt;
        *(uint*)((byte*)&v + 8) = value;
        return api.Get()->SetValue(&key, &v).Value >= 0;
    }

    public static ComPtr<IMFSample> CreateSample(uint bytes)
    {
        ComPtr<IMFSample> sample = default;
        using ComPtr<IMFMediaBuffer> buffer = default;
        Check(MFCreateSample(sample.GetAddressOf()), "MFCreateSample");
        Check(MFCreateMemoryBuffer(bytes, buffer.GetAddressOf()), "MFCreateMemoryBuffer");
        Check(sample.Get()->AddBuffer(buffer.Get()), "AddBuffer");
        return sample;
    }

    public static ComPtr<ID3D11Device> CreateDevice(IDXGIAdapter* adapter, out ComPtr<ID3D11DeviceContext> context)
    {
        ComPtr<ID3D11Device> device = default;
        ComPtr<ID3D11DeviceContext> ctx = default;
        var type = adapter == null ? D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE : D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_UNKNOWN;
        const uint flags = 0x20 /* BGRA_SUPPORT */ | 0x800 /* VIDEO_SUPPORT */;
        Check(D3D11CreateDevice(adapter, type, HMODULE.NULL, flags, null, 0, 7 /* D3D11_SDK_VERSION */,
            device.GetAddressOf(), null, ctx.GetAddressOf()), "D3D11CreateDevice");
        context = ctx;
        return device;
    }

    public static bool TryCreateTexture(ID3D11Device* device, uint width, uint height, DXGI_FORMAT format,
        D3D11_USAGE usage, uint bind, uint cpuAccess, ref ComPtr<ID3D11Texture2D> texture)
    {
        D3D11_TEXTURE2D_DESC d = default;
        d.Width = width;
        d.Height = height;
        d.MipLevels = 1;
        d.ArraySize = 1;
        d.Format = format;
        d.SampleDesc.Count = 1;
        d.Usage = usage;
        d.BindFlags = bind;
        d.CPUAccessFlags = cpuAccess;
        fixed (ComPtr<ID3D11Texture2D>* p = &texture) return device->CreateTexture2D(&d, null, p->ReleaseAndGetAddressOf()).Value >= 0;
    }
}

/// <summary>Đổi màu (RGB &lt;-&gt; NV12) và co giãn khung hình ngay trên GPU.</summary>
internal sealed unsafe class VideoConverter : IDisposable
{
    // Các bit của D3D11_VIDEO_PROCESSOR_COLOR_SPACE.
    private const uint RgbFull = 2u << 4;
    private const uint Yuv709Limited = (1u << 2) | (1u << 4);

    private ComPtr<ID3D11VideoDevice> _device;
    private ComPtr<ID3D11VideoContext> _context;
    private ComPtr<ID3D11VideoProcessorEnumerator> _enumerator;
    private ComPtr<ID3D11VideoProcessor> _processor;

    public VideoConverter(ID3D11Device* device, ID3D11DeviceContext* context, int inW, int inH, int outW, int outH, bool toYuv)
    {
        fixed (ComPtr<ID3D11VideoDevice>* p = &_device) Com.Check(device->QueryInterface(__uuidof<ID3D11VideoDevice>(), (void**)p->GetAddressOf()), "ID3D11VideoDevice");
        fixed (ComPtr<ID3D11VideoContext>* p = &_context) Com.Check(context->QueryInterface(__uuidof<ID3D11VideoContext>(), (void**)p->GetAddressOf()), "ID3D11VideoContext");

        D3D11_VIDEO_PROCESSOR_CONTENT_DESC d = default;
        d.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        d.InputFrameRate.Numerator = d.OutputFrameRate.Numerator = 60;
        d.InputFrameRate.Denominator = d.OutputFrameRate.Denominator = 1;
        d.InputWidth = (uint)inW;
        d.InputHeight = (uint)inH;
        d.OutputWidth = (uint)outW;
        d.OutputHeight = (uint)outH;
        d.Usage = D3D11_VIDEO_USAGE.D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
        fixed (ComPtr<ID3D11VideoProcessorEnumerator>* p = &_enumerator) Com.Check(_device.Get()->CreateVideoProcessorEnumerator(&d, p->GetAddressOf()), "CreateVideoProcessorEnumerator");
        fixed (ComPtr<ID3D11VideoProcessor>* p = &_processor) Com.Check(_device.Get()->CreateVideoProcessor(_enumerator.Get(), 0, p->GetAddressOf()), "CreateVideoProcessor");

        D3D11_VIDEO_PROCESSOR_COLOR_SPACE input = default, output = default;
        input._bitfield = toYuv ? RgbFull : Yuv709Limited;
        output._bitfield = toYuv ? Yuv709Limited : RgbFull;
        var ctx = _context.Get();
        ctx->VideoProcessorSetStreamColorSpace(_processor.Get(), 0, &input);
        ctx->VideoProcessorSetOutputColorSpace(_processor.Get(), &output);
        ctx->VideoProcessorSetStreamAutoProcessingMode(_processor.Get(), 0, false);
        ctx->VideoProcessorSetStreamFrameFormat(_processor.Get(), 0, D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        D3D11_VIDEO_COLOR black = default;
        ((float*)&black)[3] = 1f;
        if (!toYuv) ctx->VideoProcessorSetOutputBackgroundColor(_processor.Get(), false, &black);
    }

    public void Convert(ID3D11Texture2D* input, Rectangle source, ID3D11Texture2D* output, Rectangle target, Rectangle dest)
    {
        using ComPtr<ID3D11VideoProcessorInputView> inView = default;
        using ComPtr<ID3D11VideoProcessorOutputView> outView = default;
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv = default;
        iv.ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D;
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov = default;
        ov.ViewDimension = D3D11_VPOV_DIMENSION.D3D11_VPOV_DIMENSION_TEXTURE2D;
        Com.Check(_device.Get()->CreateVideoProcessorInputView((ID3D11Resource*)input, _enumerator.Get(), &iv, inView.GetAddressOf()), "CreateVideoProcessorInputView");
        Com.Check(_device.Get()->CreateVideoProcessorOutputView((ID3D11Resource*)output, _enumerator.Get(), &ov, outView.GetAddressOf()), "CreateVideoProcessorOutputView");

        RECT s = ToRect(source), t = ToRect(target), d = ToRect(dest);
        var ctx = _context.Get();
        ctx->VideoProcessorSetStreamSourceRect(_processor.Get(), 0, true, &s);
        ctx->VideoProcessorSetStreamDestRect(_processor.Get(), 0, true, &d);
        ctx->VideoProcessorSetOutputTargetRect(_processor.Get(), true, &t);
        D3D11_VIDEO_PROCESSOR_STREAM stream = default;
        stream.Enable = true;
        stream.pInputSurface = inView.Get();
        Com.Check(ctx->VideoProcessorBlt(_processor.Get(), outView.Get(), 0, 1, &stream), "VideoProcessorBlt");
    }

    private static RECT ToRect(Rectangle r) => new() { left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom };

    public void Dispose()
    {
        _processor.Dispose();
        _enumerator.Dispose();
        _context.Dispose();
        _device.Dispose();
    }
}
