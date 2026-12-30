using System.Diagnostics;
using System.Drawing;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace Remote;

internal sealed unsafe class DesktopDuplicator : IDisposable
{
    private static readonly double RetryMs = 5000;

    private ID3D11Device _device;
    private ID3D11DeviceContext _context;
    private IDXGIOutputDuplication _dup;
    private ID3D11Texture2D _staging;
    private ID3D11Texture2D _latest;
    private bool _latestIsNewest;
    private readonly PreciseTimer _nap = new();
    private GpuConverter _converter;
    private IMFDXGIDeviceManager _manager;
    private Rectangle _region;
    private bool _hasFrame;
    private long _failedAt = long.MinValue;
    private int[] _xs;
    private int[] _xf;
    private int _mapW, _mapSrcW;

    public bool Gpu { get; set; }

    public Action BeforeClose { get; set; }

    public int Generation { get; private set; }

    public Rectangle Region => _region;

    public double WaitedMs { get; set; }

    public int DesktopFrames { get; set; }

    public string Error { get; private set; }

    public bool Capture(Rectangle region, IntPtr target, int w, int h, bool mustCopy, uint wait, out bool copied)
    {
        copied = false;
        try
        {
            if (_dup != null && (_region != region || _changes != DisplayModes.Changes))
                Close();
            if (_dup == null)
            {
                if (_failedAt != long.MinValue && Stopwatch.GetElapsedTime(_failedAt).TotalMilliseconds < RetryMs)
                    return false;
                if (!Open(region))
                {
                    _failedAt = Stopwatch.GetTimestamp();
                    return false;
                }
            }
            bool fresh = Acquire(_hasFrame ? wait : 100u);
            if (!_hasFrame)
                throw new InvalidOperationException("첫 화면을 받지 못했습니다");
            if (!fresh && !mustCopy)
                return true;
            CopyOut(target, w, h);
            copied = true;
            return true;
        }
        catch (Exception e)
        {
            Error = e.Message;
            _failedAt = _hasFrame ? long.MinValue : Stopwatch.GetTimestamp();
            Close();
            return false;
        }
    }

    public bool Next(Rectangle region, uint wait, out bool fresh)
    {
        fresh = false;
        try
        {
            if (_dup != null && (_region != region || _changes != DisplayModes.Changes))
                Close();
            if (_dup == null && !Open(region))
                return false;
            fresh = Acquire(_hasFrame ? wait : 100u);
            if (!_hasFrame)
                throw new InvalidOperationException("첫 화면을 받지 못했습니다");
            return true;
        }
        catch (Exception e)
        {
            Error = e.Message;
            Close();
            return false;
        }
    }

    public ID3D11Texture2D Convert(int w, int h, int ew, int eh)
    {
        if (!_latestIsNewest)
        {
            _latest ??= CreateLatest(_staging.Description);
            _context.CopyResource(_latest, _staging);
            _latestIsNewest = true;
        }
        if (_converter?.Fits(w, h, ew, eh) != true)
        {
            BeforeClose?.Invoke();
            _converter?.Dispose();
            _converter = null;
            _converter = new GpuConverter(_device, _context, _latest, w, h, ew, eh);
        }
        return _converter.Convert();
    }

    public IMFDXGIDeviceManager Manager()
    {
        if (_manager == null)
        {
            VideoEncoder.Startup();
            IMFDXGIDeviceManager manager = MediaFactory.MFCreateDXGIDeviceManager();
            try
            {
                manager.ResetDevice(_device).CheckError();
            }
            catch
            {
                manager.Dispose();
                throw;
            }
            _manager = manager;
        }
        return _manager;
    }

    public void ReadBack(IntPtr target, int w, int h) => CopyOut(target, w, h);

    private ID3D11Texture2D CreateLatest(Texture2DDescription d) => _device.CreateTexture2D(new Texture2DDescription
    {
        Width = d.Width,
        Height = d.Height,
        MipLevels = 1,
        ArraySize = 1,
        Format = d.Format,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default,
        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        CPUAccessFlags = CpuAccessFlags.None,
        MiscFlags = ResourceOptionFlags.None,
    });

    private void CreateStaging(Texture2DDescription d) => _staging ??= _device.CreateTexture2D(new Texture2DDescription
    {
        Width = d.Width,
        Height = d.Height,
        MipLevels = 1,
        ArraySize = 1,
        Format = d.Format,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Staging,
        BindFlags = BindFlags.None,
        CPUAccessFlags = CpuAccessFlags.Read,
        MiscFlags = ResourceOptionFlags.None,
    });

    private void CreateDevice(IDXGIAdapter1 adapter)
    {
        if (D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport, null, out _device, out _context).Failure)
            D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, null, out _device, out _context).CheckError();
        using ID3D11Multithread threads = _device.QueryInterfaceOrNull<ID3D11Multithread>();
        threads?.SetMultithreadProtected(true);
        Generation++;
    }

    private int _changes;

    private bool Open(Rectangle region)
    {
        _changes = DisplayModes.Changes;
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1 adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput output).Success; o++)
                {
                    using (output)
                    {
                        OutputDescription d = output.Description;
                        Rectangle r = Rectangle.FromLTRB(d.DesktopCoordinates.Left, d.DesktopCoordinates.Top, d.DesktopCoordinates.Right, d.DesktopCoordinates.Bottom);
                        if (!d.AttachedToDesktop || r != region)
                            continue;
                        if (d.Rotation != ModeRotation.Identity && d.Rotation != ModeRotation.Unspecified)
                        {
                            Error = "회전된 모니터";
                            return false;
                        }
                        CreateDevice(adapter);
                        using IDXGIOutput1 output1 = output.QueryInterface<IDXGIOutput1>();
                        _dup = output1.DuplicateOutput(_device);
                        _region = region;
                        _hasFrame = false;
                        Error = null;
                        return true;
                    }
                }
            }
        }
        Error = "맞는 모니터가 없습니다";
        return false;
    }

    private bool Acquire(uint timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            bool poll = Gpu && _hasFrame;
            uint left = poll ? 0 : _hasFrame ? (uint)Math.Max(0, timeout - sw.ElapsedMilliseconds) : timeout;
            long started = Stopwatch.GetTimestamp();
            Result r = _dup.AcquireNextFrame(left, out OutduplFrameInfo info, out IDXGIResource resource);
            bool empty = r.Code == Vortice.DXGI.ResultCode.WaitTimeout.Code;
            bool again = empty && poll && sw.ElapsedMilliseconds < timeout;
            if (again)
                _nap.Wait(timeout > 50 ? 4 : 0.5);
            if (_hasFrame)
                WaitedMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (again)
                continue;
            if (empty)
                return false;
            r.CheckError();
            bool image = info.LastPresentTime != 0;
            DesktopFrames += (int)info.AccumulatedFrames;
            try
            {
                using (resource)
                {
                    if (image)
                    {
                        using ID3D11Texture2D texture = resource.QueryInterface<ID3D11Texture2D>();
                        Texture2DDescription d = texture.Description;
                        if (d.Format != Format.B8G8R8A8_UNorm || d.Width != _region.Width || d.Height != _region.Height)
                            throw new InvalidOperationException($"지원하지 않는 화면 형식 {d.Format} {d.Width}x{d.Height}");
                        if (Gpu)
                        {
                            _latest ??= CreateLatest(d);
                            _context.CopyResource(_latest, texture);
                        }
                        else
                        {
                            CreateStaging(d);
                            _context.CopyResource(_staging, texture);
                        }
                        _latestIsNewest = Gpu;
                        _hasFrame = true;
                    }
                }
            }
            finally
            {
                _dup.ReleaseFrame();
            }
            if (image)
                return true;
            if (sw.ElapsedMilliseconds > (_hasFrame ? timeout + 5 : 200))
                return false;
        }
    }

    private void CopyOut(IntPtr target, int w, int h)
    {
        if (_latestIsNewest)
        {
            CreateStaging(_latest.Description);
            _context.CopyResource(_staging, _latest);
            _latestIsNewest = false;
        }
        MappedSubresource map = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            if (w == _region.Width && h == _region.Height)
            {
                for (int y = 0; y < h; y++)
                    Buffer.MemoryCopy((byte*)map.DataPointer + y * (long)map.RowPitch, (byte*)target + y * (long)w * 4, w * 4L, w * 4L);
                return;
            }
            if (_mapW != w || _mapSrcW != _region.Width)
            {
                (_xs, _xf) = FrameScaler.Axis(_region.Width, w);
                _mapW = w;
                _mapSrcW = _region.Width;
            }
            FrameScaler.Scale((byte*)map.DataPointer, (int)map.RowPitch, _region.Height, (byte*)target, w, h, _xs, _xf);
        }
        finally
        {
            _context.Unmap(_staging, 0);
        }
    }

    private void Close()
    {
        if (_converter != null || _manager != null)
            BeforeClose?.Invoke();
        _converter?.Dispose();
        _converter = null;
        _manager?.Dispose();
        _manager = null;
        _latest?.Dispose();
        _latest = null;
        _latestIsNewest = false;
        _dup?.Dispose();
        _dup = null;
        _staging?.Dispose();
        _staging = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _hasFrame = false;
    }

    public void Dispose()
    {
        Close();
        _nap.Dispose();
    }
}
