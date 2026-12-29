using System.Diagnostics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace NdvRemote.Video;

/// <summary>Nén NV12 thành H.264. Ưu tiên bộ nén của card đồ họa, không được thì dùng bộ nén phần mềm của Windows.</summary>
internal sealed unsafe class H264Encoder : IDisposable
{
    private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid RateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid BFrameCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid SequenceHeader = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    private const uint NeedInput = 601, HaveOutput = 602;

    /// <summary>Bật khi bộ nén phần cứng từng lỗi lúc chạy, để lần sau dùng phần mềm luôn.</summary>
    public static volatile bool HardwareDisabled;
    /// <summary>Bật khi việc đưa hình thẳng từ card đồ họa vào bộ nén từng lỗi, để lần sau đi qua RAM.</summary>
    public static volatile bool GpuInputDisabled;

    private readonly int _width, _height, _fps;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<byte[]> _packets = [];
    private ComPtr<IMFTransform> _mft;
    private ComPtr<IMFMediaEventGenerator> _events;
    private int _inputCredits, _outputsReady, _inputsWithoutOutput, _pending;
    private long _lastTime = -1;
    private bool _firstPacket = true;

    public string Name { get; private set; } = "";
    public bool IsHardware { get; private set; }
    /// <summary>true thì phải gọi Encode với texture, false thì gọi với mảng byte.</summary>
    public bool UsesGpuInput { get; private set; }

    public H264Encoder(int width, int height, int fps, int bitrate, bool preferHardware = true, GpuDevice? gpu = null)
    {
        Com.EnsureMediaFoundation();
        (_width, _height, _fps) = (width, height, fps);
        if (preferHardware && !HardwareDisabled)
        {
            // Phiên trước vừa đóng thì driver có thể chưa kịp nhả bộ nén, nên thử lại một lần trước khi chịu dùng CPU.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) Thread.Sleep(150);
                if (gpu != null && !GpuInputDisabled && TryOpenHardware(bitrate, gpu)) return;
                if (TryOpenHardware(bitrate, null)) return;
            }
        }
        OpenSoftware(bitrate);
    }

    private bool TryOpenHardware(int bitrate, GpuDevice? gpu)
    {
        lock (GpuDevice.LifetimeLock) return OpenHardware(bitrate, gpu);
    }

    private bool OpenHardware(int bitrate, GpuDevice? gpu)
    {
        MFT_REGISTER_TYPE_INFO input, output;
        input.guidMajorType = output.guidMajorType = MFMediaType_Video;
        input.guidSubtype = MFVideoFormat.MFVideoFormat_NV12;
        output.guidSubtype = MFVideoFormat.MFVideoFormat_H264;
        IMFActivate** list = null;
        uint count = 0;
        const uint flags = 0x4 /* HARDWARE */ | 0x40 /* SORTANDFILTER */;
        if (MFTEnumEx(MFT.MFT_CATEGORY_VIDEO_ENCODER, flags, &input, &output, &list, &count).Value < 0) return false;
        bool opened = false;
        for (uint i = 0; i < count; i++)
        {
            if (!opened)
            {
                try
                {
                    fixed (ComPtr<IMFTransform>* p = &_mft) Com.Check(list[i]->ActivateObject(__uuidof<IMFTransform>(), (void**)p->ReleaseAndGetAddressOf()), "ActivateObject");
                    Com.CheckNotNull(_mft.Get(), "ActivateObject");
                    using ComPtr<IMFAttributes> attrs = default;
                    Com.Check(_mft.Get()->GetAttributes(attrs.GetAddressOf()), "GetAttributes");
                    Com.CheckNotNull(attrs.Get(), "GetAttributes");
                    Com.SetU32(attrs.Get(), MF.MF_TRANSFORM_ASYNC_UNLOCK, 1);
                    fixed (ComPtr<IMFMediaEventGenerator>* p = &_events) Com.Check(_mft.Get()->QueryInterface(__uuidof<IMFMediaEventGenerator>(), (void**)p->ReleaseAndGetAddressOf()), "IMFMediaEventGenerator");
                    Com.CheckNotNull(_events.Get(), "IMFMediaEventGenerator");
                    UsesGpuInput = gpu != null && gpu.TryAttach(_mft.Get());
                    if (gpu != null && !UsesGpuInput) throw new COMException("Bộ nén không dùng chung được card đồ họa.");
                    Configure(bitrate);
                    Name = FriendlyName(list[i]);
                    IsHardware = opened = true;
                }
                catch (COMException)
                {
                    CloseHardware();
                    UsesGpuInput = false;
                }
            }
            list[i]->Release();
        }
        CoTaskMemFree(list);
        return opened;
    }

    private static string FriendlyName(IMFActivate* activate)
    {
        char* name = null;
        uint length;
        fixed (Guid* key = &MFT.MFT_FRIENDLY_NAME_Attribute)
            if (activate->GetAllocatedString(key, &name, &length).Value < 0) return "Phần cứng";
        var result = new string(name);
        CoTaskMemFree(name);
        return result;
    }

    private void OpenSoftware(int bitrate)
    {
        fixed (Guid* clsid = &CLSID.CLSID_MSH264EncoderMFT)
        fixed (ComPtr<IMFTransform>* p = &_mft)
            Com.Check(CoCreateInstance(clsid, null, 1, __uuidof<IMFTransform>(), (void**)p->GetAddressOf()), "H264 encoder");
        try { Configure(bitrate); }
        catch { Dispose(); throw; }
        Name = "Phần mềm (CPU)";
    }

    private void Configure(int bitrate)
    {
        var mft = _mft.Get();
        Com.SetCodecU32(mft, RateControlMode, 0 /* CBR */);
        Com.SetCodecU32(mft, MeanBitRate, (uint)bitrate);
        Com.SetCodecBool(mft, LowLatency, true);
        Com.SetCodecU32(mft, BFrameCount, 0);
        // TCP không mất gói nên không cần ảnh khóa định kỳ; mỗi kết nối tạo bộ nén mới là có ảnh khóa đầu tiên.
        Com.SetCodecU32(mft, GopSize, (uint)(_fps * 60));

        using ComPtr<IMFMediaType> output = default;
        Com.Check(MFCreateMediaType(output.GetAddressOf()), "MFCreateMediaType");
        SetCommon(output.Get(), MFVideoFormat.MFVideoFormat_H264);
        Com.SetU32(output.Get(), MF.MF_MT_AVG_BITRATE, (uint)bitrate);
        Com.SetU32(output.Get(), MF.MF_MT_MPEG2_PROFILE, 77 /* Main */);
        Com.Check(mft->SetOutputType(0, output.Get(), 0), "SetOutputType");

        using ComPtr<IMFMediaType> input = default;
        Com.Check(MFCreateMediaType(input.GetAddressOf()), "MFCreateMediaType");
        SetCommon(input.Get(), MFVideoFormat.MFVideoFormat_NV12);
        if (!UsesGpuInput) Com.SetU32(input.Get(), MF.MF_MT_DEFAULT_STRIDE, (uint)_width);
        Com.Check(mft->SetInputType(0, input.Get(), 0), "SetInputType");

        Com.Check(mft->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "BEGIN_STREAMING");
        Com.Check(mft->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "START_OF_STREAM");
    }

    private void SetCommon(IMFMediaType* type, in Guid subtype)
    {
        Com.SetGuid(type, MF.MF_MT_MAJOR_TYPE, MFMediaType_Video);
        Com.SetGuid(type, MF.MF_MT_SUBTYPE, subtype);
        Com.SetPair(type, MF.MF_MT_FRAME_SIZE, (uint)_width, (uint)_height);
        Com.SetPair(type, MF.MF_MT_FRAME_RATE, (uint)_fps, 1);
        Com.SetPair(type, MF.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
        Com.SetU32(type, MF.MF_MT_INTERLACE_MODE, 2 /* Progressive */);
    }

    public bool SetBitrate(int bitrate) => Com.SetCodecU32(_mft.Get(), MeanBitRate, (uint)bitrate);

    /// <summary>Nén một khung. Thường trả về đúng một gói; bộ nén phần cứng có thể trễ sang lần gọi sau.</summary>
    public IReadOnlyList<byte[]> Encode(byte[] nv12)
    {
        _packets.Clear();
        using var sample = CreateSample(nv12);
        if (IsHardware) EncodeAsync(sample.Get());
        else
        {
            Submit(sample.Get());
            while (ReadOutput()) { }
        }
        return _packets;
    }

    /// <summary>Nén một khung đang nằm trên card đồ họa. Không được ghi lên texture này cho tới khi nén xong.</summary>
    public IReadOnlyList<byte[]> Encode(ID3D11Texture2D* nv12)
    {
        _packets.Clear();
        using ComPtr<IMFSample> sample = default;
        using ComPtr<IMFMediaBuffer> buffer = default;
        Com.Check(MFCreateSample(sample.GetAddressOf()), "MFCreateSample");
        Com.Check(MFCreateDXGISurfaceBuffer(__uuidof<ID3D11Texture2D>(), (IUnknown*)nv12, 0, false, buffer.GetAddressOf()), "MFCreateDXGISurfaceBuffer");
        uint length;
        Com.Check(buffer.Get()->GetMaxLength(&length), "GetMaxLength");
        buffer.Get()->SetCurrentLength(length);
        Com.Check(sample.Get()->AddBuffer(buffer.Get()), "AddBuffer");
        EncodeAsync(sample.Get());
        return _packets;
    }

    private void EncodeAsync(IMFSample* sample)
    {
        var wait = Stopwatch.StartNew();
        PumpEvents();
        while (_inputCredits == 0)
        {
            DrainReady();
            if (wait.ElapsedMilliseconds > 1000) throw new COMException("Bộ nén phần cứng không phản hồi.");
            Thread.Sleep(1);
            PumpEvents();
        }
        _inputCredits--;
        Submit(sample);

        // Chờ tới khi ra gói của chính khung này; dừng ở gói của khung trước thì hình sẽ trễ một khung mãi mãi.
        _pending++;
        wait.Restart();
        while (true)
        {
            PumpEvents();
            DrainReady();
            if (_pending <= 0 || wait.ElapsedMilliseconds >= 25) break;
            Thread.Sleep(1);
        }

        _inputsWithoutOutput = _packets.Count > 0 ? 0 : _inputsWithoutOutput + 1;
        if (_inputsWithoutOutput > 60) throw new COMException("Bộ nén phần cứng không trả về dữ liệu.");
    }

    private void PumpEvents()
    {
        while (true)
        {
            using ComPtr<IMFMediaEvent> e = default;
            var hr = _events.Get()->GetEvent(1 /* NO_WAIT */, e.GetAddressOf());
            if (hr.Value == MF.MF_E_NO_EVENTS_AVAILABLE) return;
            Com.Check(hr, "GetEvent");
            uint type;
            Com.Check(e.Get()->GetType(&type), "GetType");
            if (type == NeedInput) _inputCredits++;
            else if (type == HaveOutput) _outputsReady++;
        }
    }

    private void DrainReady()
    {
        while (_outputsReady > 0)
        {
            _outputsReady--;
            ReadOutput();
        }
    }

    private ComPtr<IMFSample> CreateSample(byte[] nv12)
    {
        uint size = (uint)(_width * _height * 3 / 2);
        var sample = Com.CreateSample(size);
        using ComPtr<IMFMediaBuffer> buffer = default;
        Com.Check(sample.Get()->GetBufferByIndex(0, buffer.GetAddressOf()), "GetBufferByIndex");
        byte* data;
        Com.Check(buffer.Get()->Lock(&data, null, null), "Lock");
        nv12.AsSpan(0, (int)size).CopyTo(new Span<byte>(data, (int)size));
        buffer.Get()->Unlock();
        buffer.Get()->SetCurrentLength(size);
        return sample;
    }

    private void Submit(IMFSample* sample)
    {
        long time = Math.Max(_lastTime + 1, _clock.ElapsedTicks * 10_000_000 / Stopwatch.Frequency);
        _lastTime = time;
        sample->SetSampleTime(time);
        sample->SetSampleDuration(10_000_000 / _fps);
        Com.Check(_mft.Get()->ProcessInput(0, sample, 0), "ProcessInput");
    }

    private bool ReadOutput()
    {
        MFT_OUTPUT_STREAM_INFO info;
        Com.Check(_mft.Get()->GetOutputStreamInfo(0, &info), "GetOutputStreamInfo");
        bool provides = (info.dwFlags & 0x300) != 0; // PROVIDES_SAMPLES | CAN_PROVIDE_SAMPLES
        MFT_OUTPUT_DATA_BUFFER output = default;
        if (!provides) output.pSample = Com.CreateSample(Math.Max(info.cbSize, (uint)(_width * _height * 3 / 2))).Get();
        uint status;
        var hr = _mft.Get()->ProcessOutput(0, 1, &output, &status);
        try
        {
            if (hr.Value == MF.MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
            if (hr.Value == MF.MF_E_TRANSFORM_STREAM_CHANGE)
            {
                using ComPtr<IMFMediaType> type = default;
                Com.Check(_mft.Get()->GetOutputAvailableType(0, 0, type.GetAddressOf()), "GetOutputAvailableType");
                Com.Check(_mft.Get()->SetOutputType(0, type.Get(), 0), "SetOutputType");
                return true;
            }
            Com.Check(hr, "ProcessOutput");
            if (output.pSample == null) return false;
            using ComPtr<IMFMediaBuffer> buffer = default;
            Com.Check(output.pSample->ConvertToContiguousBuffer(buffer.GetAddressOf()), "ConvertToContiguousBuffer");
            byte* data;
            uint length;
            Com.Check(buffer.Get()->Lock(&data, null, &length), "Lock");
            var packet = new ReadOnlySpan<byte>(data, (int)length).ToArray();
            buffer.Get()->Unlock();
            if (packet.Length == 0) return true;
            if (_firstPacket)
            {
                _firstPacket = false;
                if (!ContainsNal(packet, 7)) packet = [.. GetSequenceHeader(), .. packet];
            }
            _packets.Add(packet);
            _pending--;
            return true;
        }
        finally
        {
            if (output.pSample != null) output.pSample->Release();
            if (output.pEvents != null) output.pEvents->Release();
        }
    }

    internal static bool ContainsNal(ReadOnlySpan<byte> data, int type)
    {
        for (int i = 0; i + 3 < data.Length; i++)
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 && (data[i + 3] & 0x1F) == type) return true;
        return false;
    }

    /// <summary>Vài bộ nén để SPS/PPS trong media type thay vì trong luồng, mà bên nhận thì bắt buộc phải có.</summary>
    private byte[] GetSequenceHeader()
    {
        using ComPtr<IMFMediaType> type = default;
        if (_mft.Get()->GetOutputCurrentType(0, type.GetAddressOf()).Value < 0) return [];
        fixed (Guid* key = &SequenceHeader)
        {
            uint size;
            if (type.Get()->GetBlobSize(key, &size).Value < 0) return [];
            var blob = new byte[size];
            fixed (byte* b = blob) return type.Get()->GetBlob(key, b, size, null).Value < 0 ? [] : blob;
        }
    }

    /// <summary>
    /// Bộ nén phần cứng chạy ở luồng riêng của driver: phải bỏ các khung còn dở, tắt hẳn rồi tách khỏi card đồ họa,
    /// nếu không nó còn đụng vào card sau khi card đã bị hủy.
    /// </summary>
    private void CloseHardware()
    {
        var mft = _mft.Get();
        if (mft != null)
        {
            mft->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, 0);
            mft->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            if (UsesGpuInput) mft->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, 0);
            using ComPtr<IMFShutdown> shutdown = default;
            if (mft->QueryInterface(__uuidof<IMFShutdown>(), (void**)shutdown.GetAddressOf()).Value >= 0 && shutdown.Get() != null) shutdown.Get()->Shutdown();
        }
        _events.Dispose();
        _events = default;
        _mft.Dispose();
        _mft = default;
    }

    public void Dispose()
    {
        if (IsHardware)
        {
            lock (GpuDevice.LifetimeLock) CloseHardware();
            return;
        }
        if (_mft.Get() != null) _mft.Get()->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        _mft.Dispose();
        _mft = default;
    }
}
