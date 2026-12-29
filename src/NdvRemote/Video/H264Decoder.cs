using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace NdvRemote.Video;

/// <summary>
/// Một khung NV12 vừa giải nén, chỉ hợp lệ trong lúc gọi hàm nhận. Nằm trong RAM (Data) hoặc trên card đồ họa (Texture).
/// Kích thước mã hóa có thể lớn hơn hình thật vì H.264 làm tròn lên bội số 16.
/// </summary>
internal readonly unsafe struct DecodedFrame
{
    public byte* Data { get; init; }
    public ID3D11Texture2D* Texture { get; init; }
    public uint Slice { get; init; }
    public int CodedWidth { get; init; }
    public int CodedHeight { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
}

internal delegate void FrameHandler(in DecodedFrame frame);

/// <summary>Giải nén H.264 bằng bộ giải nén có sẵn của Windows, chế độ trễ thấp.</summary>
internal sealed unsafe class H264Decoder : IDisposable
{
    private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    /// <summary>Bật khi giải nén bằng card đồ họa từng lỗi, để lần sau dùng CPU.</summary>
    public static volatile bool GpuDisabled;

    private readonly FrameHandler _onFrame;
    private readonly int _width, _height;
    private ComPtr<IMFTransform> _mft;
    private ComPtr<IMFSample> _output;
    private int _stride, _codedHeight;
    private bool _providesSamples;
    private long _time;

    public H264Decoder(int width, int height, FrameHandler onFrame, GpuDevice? gpu = null)
    {
        Com.EnsureMediaFoundation();
        (_width, _height, _onFrame) = (width, height, onFrame);
        lock (GpuDevice.LifetimeLock) Open(gpu);
    }

    private void Open(GpuDevice? gpu)
    {
        fixed (Guid* clsid = &CLSID.CLSID_MSH264DecoderMFT)
        fixed (ComPtr<IMFTransform>* p = &_mft)
            Com.Check(CoCreateInstance(clsid, null, 1, __uuidof<IMFTransform>(), (void**)p->GetAddressOf()), "H264 decoder");
        try
        {
            using (ComPtr<IMFAttributes> attrs = default)
                if (_mft.Get()->GetAttributes(attrs.GetAddressOf()).Value >= 0) Com.SetU32(attrs.Get(), MF.MF_LOW_LATENCY, 1);
            Com.SetCodecBool(_mft.Get(), LowLatency, true);

            UsesGpu = gpu != null && !GpuDisabled && gpu.TryAttach(_mft.Get());

            using ComPtr<IMFMediaType> input = default;
            Com.Check(MFCreateMediaType(input.GetAddressOf()), "MFCreateMediaType");
            Com.SetGuid(input.Get(), MF.MF_MT_MAJOR_TYPE, MFMediaType_Video);
            Com.SetGuid(input.Get(), MF.MF_MT_SUBTYPE, MFVideoFormat.MFVideoFormat_H264);
            Com.SetPair(input.Get(), MF.MF_MT_FRAME_SIZE, (uint)_width, (uint)_height);
            Com.SetU32(input.Get(), MF.MF_MT_INTERLACE_MODE, 2);
            Com.Check(_mft.Get()->SetInputType(0, input.Get(), 0), "SetInputType");
            SelectNv12();
            Com.Check(_mft.Get()->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "BEGIN_STREAMING");
            Com.Check(_mft.Get()->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "START_OF_STREAM");
        }
        catch { Dispose(); throw; }
    }

    public bool UsesGpu { get; private set; }

    private void SelectNv12()
    {
        for (uint i = 0; ; i++)
        {
            using ComPtr<IMFMediaType> type = default;
            Com.Check(_mft.Get()->GetOutputAvailableType(0, i, type.GetAddressOf()), "GetOutputAvailableType");
            if (Com.GetGuid(type.Get(), MF.MF_MT_SUBTYPE) != MFVideoFormat.MFVideoFormat_NV12) continue;
            Com.Check(_mft.Get()->SetOutputType(0, type.Get(), 0), "SetOutputType");
            ulong size;
            fixed (Guid* key = &MF.MF_MT_FRAME_SIZE) Com.Check(type.Get()->GetUINT64(key, &size), "FRAME_SIZE");
            uint stride;
            fixed (Guid* key = &MF.MF_MT_DEFAULT_STRIDE)
                if (type.Get()->GetUINT32(key, &stride).Value < 0) stride = (uint)(size >> 32);
            _stride = (int)stride;
            _codedHeight = (int)(uint)size;
            MFT_OUTPUT_STREAM_INFO info;
            Com.Check(_mft.Get()->GetOutputStreamInfo(0, &info), "GetOutputStreamInfo");
            _output.Dispose();
            _output = default;
            _providesSamples = (info.dwFlags & 0x100) != 0;
            if (!_providesSamples) _output = Com.CreateSample(Math.Max(info.cbSize, (uint)(_stride * _codedHeight * 3 / 2)));
            return;
        }
    }

    public void Decode(ReadOnlySpan<byte> packet)
    {
        using (var sample = Com.CreateSample((uint)packet.Length))
        {
            using ComPtr<IMFMediaBuffer> buffer = default;
            Com.Check(sample.Get()->GetBufferByIndex(0, buffer.GetAddressOf()), "GetBufferByIndex");
            byte* data;
            Com.Check(buffer.Get()->Lock(&data, null, null), "Lock");
            packet.CopyTo(new Span<byte>(data, packet.Length));
            buffer.Get()->Unlock();
            buffer.Get()->SetCurrentLength((uint)packet.Length);
            sample.Get()->SetSampleTime(_time += 166_667);
            var hr = _mft.Get()->ProcessInput(0, sample.Get(), 0);
            if (hr.Value == MF.MF_E_NOTACCEPTING)
            {
                Drain();
                hr = _mft.Get()->ProcessInput(0, sample.Get(), 0);
            }
            Com.Check(hr, "ProcessInput");
        }
        Drain();
    }

    private void Drain()
    {
        while (true)
        {
            MFT_OUTPUT_DATA_BUFFER output = default;
            if (!_providesSamples)
            {
                using ComPtr<IMFMediaBuffer> reused = default;
                Com.Check(_output.Get()->GetBufferByIndex(0, reused.GetAddressOf()), "GetBufferByIndex");
                reused.Get()->SetCurrentLength(0);
                output.pSample = _output.Get();
            }
            bool owned = _providesSamples;
            uint status;
            var hr = _mft.Get()->ProcessOutput(0, 1, &output, &status);
            if (output.pEvents != null) output.pEvents->Release();
            try
            {
                if (hr.Value == MF.MF_E_TRANSFORM_NEED_MORE_INPUT) return;
                if (hr.Value == MF.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    SelectNv12();
                    continue;
                }
                Com.Check(hr, "ProcessOutput");
                if (output.pSample != null) Deliver(output.pSample);
            }
            finally { if (owned && output.pSample != null) output.pSample->Release(); }
        }
    }

    private void Deliver(IMFSample* sample)
    {
        using ComPtr<IMFMediaBuffer> buffer = default;
        Com.Check(sample->GetBufferByIndex(0, buffer.GetAddressOf()), "GetBufferByIndex");
        using ComPtr<IMFDXGIBuffer> dxgi = default;
        if (buffer.Get()->QueryInterface(__uuidof<IMFDXGIBuffer>(), (void**)dxgi.GetAddressOf()).Value >= 0)
        {
            using ComPtr<ID3D11Texture2D> texture = default;
            uint slice;
            Com.Check(dxgi.Get()->GetResource(__uuidof<ID3D11Texture2D>(), (void**)texture.GetAddressOf()), "GetResource");
            Com.Check(dxgi.Get()->GetSubresourceIndex(&slice), "GetSubresourceIndex");
            D3D11_TEXTURE2D_DESC desc;
            texture.Get()->GetDesc(&desc);
            _onFrame(new DecodedFrame { Texture = texture.Get(), Slice = slice, CodedWidth = (int)desc.Width, CodedHeight = (int)desc.Height, Width = _width, Height = _height });
            return;
        }
        byte* data;
        Com.Check(buffer.Get()->Lock(&data, null, null), "Lock");
        try { _onFrame(new DecodedFrame { Data = data, CodedWidth = _stride, CodedHeight = _codedHeight, Width = _width, Height = _height }); }
        finally { buffer.Get()->Unlock(); }
    }

    public void Dispose()
    {
        lock (GpuDevice.LifetimeLock) Close();
    }

    private void Close()
    {
        if (_mft.Get() != null)
        {
            _mft.Get()->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, 0);
            _mft.Get()->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            if (UsesGpu) _mft.Get()->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, 0);
        }
        _output.Dispose();
        _output = default;
        _mft.Dispose();
        _mft = default;
    }
}
