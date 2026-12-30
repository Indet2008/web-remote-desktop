using System.Diagnostics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace Remote;

internal sealed unsafe class VideoEncoder : IDisposable
{
    private static readonly object StartLock = new();
    private static bool _started;
    private static readonly Guid LowLatency = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid GopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid BFrames = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid QualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    private static readonly Guid CodecApi = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid MeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid RateMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid ForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid TextureId = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const int StreamChange = unchecked((int)0xC00D6D61);

    private IMFTransform _t;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastTime = -1;

    private static readonly Guid AsyncKey = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    private static readonly Guid AsyncUnlock = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    private const int NoEvents = unchecked((int)0xC00D3E80);

    private IMFMediaEventGenerator _events;
    private int _needInput;
    private readonly PreciseTimer _nap = new();
    private bool _produced;

    public int Pending { get; private set; }

    public bool Hevc { get; }
    public bool Hardware { get; private set; }
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    public int Bitrate { get; private set; }
    public bool Gpu => _manager != null;
    public bool ConstantRate { get; private set; }
    public bool KeyAsked { get; private set; }
    public string Name { get; private set; } = "";

    private readonly bool _allowHardware;
    private readonly IMFDXGIDeviceManager _manager;

    public VideoEncoder(bool hevc, bool allowHardware, int width, int height, int fps, int bitrate, IMFDXGIDeviceManager manager = null)
    {
        _manager = manager;
        Hevc = hevc;
        _allowHardware = allowHardware;
        Width = width;
        Height = height;
        Fps = fps;
        Bitrate = bitrate;
        Startup();
        try
        {
            _t = CreateTransform();
            Configure();
        }
        catch
        {
            if (_t == null)
                _nap.Dispose();
            Dispose();
            throw;
        }
    }

    public static void Startup()
    {
        lock (StartLock)
        {
            if (!_started)
            {
                MediaFactory.MFStartup(false).CheckError();
                _started = true;
            }
        }
    }

    private IMFTransform CreateTransform()
    {
        RegisterTypeInfo input = new() { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 };
        RegisterTypeInfo output = new() { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = Hevc ? VideoFormatGuids.Hevc : VideoFormatGuids.H264 };
        uint flags = _manager != null ? 0x4u | 0x40u : _allowHardware ? 0x1u | 0x2u | 0x4u | 0x10u | 0x40u : 0x1u | 0x10u | 0x40u;
        MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, flags, input, output, out IntPtr list, out uint count);
        if (list == IntPtr.Zero || count == 0)
            throw new InvalidOperationException(Hevc ? "이 PC 에 HEVC 인코더가 없습니다" : "H.264 인코더가 없습니다");
        IMFTransform result = null;
        try
        {
            for (int i = 0; i < count; i++)
            {
                using IMFActivate activate = new(Marshal.ReadIntPtr(list, i * IntPtr.Size));
                if (result != null)
                    continue;
                try
                {
                    try { Name = activate.FriendlyName ?? ""; } catch { }
                    result = activate.ActivateObject<IMFTransform>();
                    if (_manager != null)
                        Bind(result);
                }
                catch
                {
                    result?.Dispose();
                    result = null;
                }
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(list);
        }
        return result ?? throw new InvalidOperationException(Hevc ? "HEVC 인코더를 열 수 없습니다" : "H.264 인코더를 열 수 없습니다");
    }

    private void Bind(IMFTransform transform)
    {
        using (IMFAttributes attrs = transform.Attributes)
            if (attrs.GetUInt32(AsyncKey, out uint isAsync).Success && isAsync != 0)
                attrs.Set(AsyncUnlock, 1u).CheckError();
        transform.ProcessMessage(TMessageType.MessageSetD3DManager, (UIntPtr)(nuint)(nint)_manager.NativePointer);
    }

    public bool SetBitrate(int bitrate)
    {
        if (bitrate == Bitrate)
            return true;
        if (!SetCodec(MeanBitRate, (uint)bitrate))
            return false;
        Bitrate = bitrate;
        return true;
    }

    public bool ForceKey()
    {
        if (KeyAsked || !SetCodec(ForceKeyFrame, 1))
            return false;
        KeyAsked = true;
        return true;
    }

    private void Configure()
    {
        try
        {
            using IMFAttributes attrs = _t.Attributes;
            if (attrs.GetUInt32(AsyncKey, out uint isAsync).Success && isAsync != 0)
            {
                attrs.Set(AsyncUnlock, 1u).CheckError();
                _events = _t.QueryInterface<IMFMediaEventGenerator>();
                Hardware = true;
            }
        }
        catch (Exception e)
        {
            throw new InvalidOperationException("비동기 인코더 준비 실패: " + e.Message, e);
        }
        try
        {
            using IMFAttributes attrs = _t.Attributes;
            attrs.Set(LowLatency, 1u);
        }
        catch
        {
        }
        if (_manager != null)
        {
            ConstantRate = SetCodec(RateMode, 0);
            SetCodec(MeanBitRate, (uint)Bitrate);
        }
        SetCodec(LowLatency, 1);
        SetCodec(BFrames, 0);
        SetCodec(GopSize, (uint)Math.Max(Fps * 60, 600));
        SetCodec(QualityVsSpeed, Fps > 30 ? 10u : 40u);

        using (IMFMediaType output = MediaFactory.MFCreateMediaType())
        {
            output.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            output.Set(MediaTypeAttributeKeys.Subtype, Hevc ? VideoFormatGuids.Hevc : VideoFormatGuids.H264);
            output.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)Bitrate);
            output.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)(uint)Width << 32) | (uint)Height);
            output.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)(uint)Fps << 32) | 1u);
            output.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
            output.Set(MediaTypeAttributeKeys.Mpeg2Profile, Hevc ? 1u : 77u);
            SetColor(output);
            _t.SetOutputType(0, output, 0);
        }
        using (IMFMediaType input = MediaFactory.MFCreateMediaType())
        {
            input.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video);
            input.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12);
            input.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)(uint)Width << 32) | (uint)Height);
            input.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)(uint)Fps << 32) | 1u);
            input.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive);
            SetColor(input);
            _t.SetInputType(0, input, 0);
        }
        _t.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        _t.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
    }

    private static readonly Guid YuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid Transfer = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    private static readonly Guid Primaries = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    private static readonly Guid NominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");

    private static void SetColor(IMFMediaType type)
    {
        try
        {
            type.Set(YuvMatrix, 1u);
            type.Set(Transfer, 5u);
            type.Set(Primaries, 2u);
            type.Set(NominalRange, 2u);
        }
        catch
        {
        }
    }

    private bool SetCodec(Guid api, uint value)
    {
        IntPtr unk = IntPtr.Zero;
        try
        {
            if (_t.QueryInterface(CodecApi, out unk).Failure || unk == IntPtr.Zero)
                return false;
            byte* variant = stackalloc byte[24];
            new Span<byte>(variant, 24).Clear();
            *(ushort*)variant = 19;
            *(uint*)(variant + 8) = value;
            void** vtbl = *(void***)unk;
            var setValue = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, void*, int>)vtbl[9];
            return setValue(unk, &api, variant) >= 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (unk != IntPtr.Zero)
                Marshal.Release(unk);
        }
    }

    public List<(byte[] Data, bool Key)> Encode(ReadOnlySpan<byte> nv12, bool drain)
    {
        using IMFMediaBuffer buffer = MediaFactory.MFCreateMemoryBuffer(nv12.Length);
        buffer.Lock(out IntPtr ptr, out _, out _);
        try
        {
            nv12.CopyTo(new Span<byte>((void*)ptr, nv12.Length));
        }
        finally
        {
            buffer.Unlock();
        }
        buffer.CurrentLength = nv12.Length;
        return Run(buffer, drain ? 0 : 1, drain ? 80 : Math.Clamp(750 / Math.Max(1, Fps), 8, 40));
    }

    public List<(byte[] Data, bool Key)> Encode(ComObject texture)
    {
        using IMFMediaBuffer buffer = MediaFactory.MFCreateDXGISurfaceBuffer(TextureId, texture, 0, false);
        using (IMF2DBuffer plane = buffer.QueryInterfaceOrNull<IMF2DBuffer>())
            buffer.CurrentLength = plane?.ContiguousLength ?? Width * Height * 3 / 2;
        return Run(buffer, 0, Math.Clamp(1200 / Math.Max(1, Fps), 8, 40));
    }

    public List<(byte[] Data, bool Key)> Collect(int ms)
    {
        List<(byte[] Data, bool Key)> result = new();
        if (_events == null)
            return result;
        Stopwatch wait = Stopwatch.StartNew();
        while (Pending > 0)
        {
            Pump(result);
            if (Pending == 0 || wait.ElapsedMilliseconds >= ms)
                break;
            _nap.Wait(0.5);
        }
        return result;
    }

    private List<(byte[] Data, bool Key)> Run(IMFMediaBuffer buffer, int target, int budget)
    {
        long now = _clock.ElapsedTicks * 10_000_000 / Stopwatch.Frequency;
        if (now <= _lastTime)
            now = _lastTime + 1;
        long duration = _lastTime < 0 ? 10_000_000 / Fps : Math.Max(1, now - _lastTime);
        _lastTime = now;

        List<(byte[] Data, bool Key)> result = new();
        if (_events != null)
        {
            Stopwatch wait = Stopwatch.StartNew();
            while (_needInput == 0)
            {
                if (!Pump(result) && wait.ElapsedMilliseconds > 500)
                    throw new TimeoutException("하드웨어 인코더가 입력을 받지 않습니다");
                if (_needInput == 0)
                    _nap.Wait(0.5);
            }
        }

        using (IMFSample sample = MediaFactory.MFCreateSample())
        {
            sample.AddBuffer(buffer);
            sample.SampleTime = now;
            sample.SampleDuration = duration;
            _t.ProcessInput(0, sample, 0);
            Pending++;
            if (_events != null)
                _needInput--;
        }

        if (_events == null)
        {
            Drain(result);
        }
        else
        {
            Stopwatch wait = Stopwatch.StartNew();
            _produced = false;
            while (true)
            {
                Pump(result);
                if (_produced && Pending <= target)
                    break;
                if (wait.ElapsedMilliseconds >= (Pending >= 3 ? 80 : budget))
                    break;
                _nap.Wait(0.5);
            }
        }
        return result;
    }

    private bool Pump(List<(byte[] Data, bool Key)> result)
    {
        bool any = false;
        while (true)
        {
            IMFMediaEvent ev;
            try
            {
                ev = _events.GetEvent(1);
            }
            catch (Exception e) when (e.HResult == NoEvents)
            {
                return any;
            }
            using (ev)
            {
                any = true;
                MediaEventTypes type = ev.EventType;
                if (type == MediaEventTypes.TransformNeedInput)
                    _needInput++;
                else if (type == MediaEventTypes.TransformHaveOutput)
                    ReadOne(result);
            }
        }
    }

    private void Drain(List<(byte[] Data, bool Key)> result)
    {
        for (int guard = 0; guard < 16; guard++)
            if (!ReadOne(result))
                break;
    }

    private bool ReadOne(List<(byte[] Data, bool Key)> result)
    {
        OutputStreamInfo info = _t.GetOutputStreamInfo(0);
        bool provides = (info.Flags & (int)(OutputStreamInfoFlags.OutputStreamProvidesSamples | OutputStreamInfoFlags.OutputStreamCanProvideSamples)) != 0;
        IMFSample outSample = null;
        IMFMediaBuffer outBuffer = null;
        if (!provides)
        {
            outSample = MediaFactory.MFCreateSample();
            outBuffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(info.Size, Width * Height * 2));
            outSample.AddBuffer(outBuffer);
        }
        OutputDataBuffer db = new() { StreamID = 0, Sample = outSample };
        Result r = _t.ProcessOutput(ProcessOutputFlags.None, 1, ref db, out _);
        try
        {
            if (r.Code == NeedMoreInput)
                return false;
            if (r.Code == StreamChange)
            {
                using IMFMediaType type = _t.GetOutputAvailableType(0, 0);
                _t.SetOutputType(0, type, 0);
                return true;
            }
            r.CheckError();
            IMFSample got = db.Sample;
            if (got == null)
                return false;
            bool key = false;
            try
            {
                if (got.GetUInt32(SampleAttributeKeys.CleanPoint, out uint clean).Success && clean != 0)
                    key = true;
            }
            catch
            {
            }
            if (key)
                KeyAsked = false;
            Pending = Math.Max(0, Pending - 1);
            _produced = true;
            using IMFMediaBuffer contiguous = got.ConvertToContiguousBuffer();
            contiguous.Lock(out IntPtr data, out _, out int length);
            try
            {
                if (length > 0)
                    result.Add((new ReadOnlySpan<byte>((void*)data, length).ToArray(), key));
            }
            finally
            {
                contiguous.Unlock();
            }
            if (provides && !ReferenceEquals(got, outSample))
                got.Dispose();
            return true;
        }
        finally
        {
            db.Events?.Dispose();
            outBuffer?.Dispose();
            outSample?.Dispose();
        }
    }

    public void Dispose()
    {
        if (_t == null)
            return;
        try { _t.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
        try { _t.ProcessMessage(TMessageType.MessageCommandFlush, UIntPtr.Zero); } catch { }
        try
        {
            using IMFShutdown shutdown = _t.QueryInterfaceOrNull<IMFShutdown>();
            shutdown?.Shutdown();
        }
        catch
        {
        }
        _events?.Dispose();
        _events = null;
        _t.Dispose();
        _t = null;
        _nap.Dispose();
    }
}
