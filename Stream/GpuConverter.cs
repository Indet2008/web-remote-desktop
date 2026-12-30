using SharpGen.Runtime;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Remote;

internal sealed class GpuConverter : IDisposable
{
    private const int PoolSize = 8;

    private readonly ID3D11VideoDevice _device;
    private readonly ID3D11VideoContext _context;
    private readonly ID3D11VideoProcessorEnumerator _enumerator;
    private readonly ID3D11VideoProcessor _processor;
    private readonly ID3D11VideoProcessorInputView _input;
    private readonly ID3D11Texture2D[] _pool = new ID3D11Texture2D[PoolSize];
    private readonly ID3D11VideoProcessorOutputView[] _views = new ID3D11VideoProcessorOutputView[PoolSize];
    private readonly int _w, _h, _ew, _eh;
    private int _next;

    public GpuConverter(ID3D11Device device, ID3D11DeviceContext context, ID3D11Texture2D source, int w, int h, int ew, int eh)
    {
        (_w, _h, _ew, _eh) = (w, h, ew, eh);
        try
        {
            _device = device.QueryInterface<ID3D11VideoDevice>();
            _context = context.QueryInterface<ID3D11VideoContext>();
            Texture2DDescription from = source.Description;
            _enumerator = _device.CreateVideoProcessorEnumerator(new VideoProcessorContentDescription
            {
                InputFrameFormat = VideoFrameFormat.Progressive,
                InputFrameRate = new Rational(60, 1),
                InputWidth = from.Width,
                InputHeight = from.Height,
                OutputFrameRate = new Rational(60, 1),
                OutputWidth = (uint)ew,
                OutputHeight = (uint)eh,
                Usage = VideoUsage.OptimalSpeed,
            });
            _processor = _device.CreateVideoProcessor(_enumerator, 0);
            _input = _device.CreateVideoProcessorInputView(source, _enumerator, new VideoProcessorInputViewDescription { ViewDimension = VideoProcessorInputViewDimension.Texture2D });
            CreatePool(device);
            _context.VideoProcessorSetStreamFrameFormat(_processor, 0, VideoFrameFormat.Progressive);
            _context.VideoProcessorSetStreamAutoProcessingMode(_processor, 0, false);
            _context.VideoProcessorSetStreamSourceRect(_processor, 0, true, new RawRect(0, 0, (int)from.Width, (int)from.Height));
            _context.VideoProcessorSetStreamDestRect(_processor, 0, true, new RawRect(0, 0, w, h));
            _context.VideoProcessorSetOutputTargetRect(_processor, true, new RawRect(0, 0, ew, eh));
            SetColor();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreatePool(ID3D11Device device)
    {
        BindFlags bind = BindFlags.RenderTarget | BindFlags.VideoEncoder;
        for (int i = 0; i < PoolSize; i++)
        {
            Texture2DDescription target = new()
            {
                Width = (uint)_ew,
                Height = (uint)_eh,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.NV12,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = bind,
            };
            try
            {
                _pool[i] = device.CreateTexture2D(target);
            }
            catch (SharpGenException) when (i == 0 && bind != BindFlags.RenderTarget)
            {
                bind = target.BindFlags = BindFlags.RenderTarget;
                _pool[i] = device.CreateTexture2D(target);
            }
            _views[i] = _device.CreateVideoProcessorOutputView(_pool[i], _enumerator, new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
        }
    }

    private void SetColor()
    {
        using ID3D11VideoContext1 modern = _context.QueryInterfaceOrNull<ID3D11VideoContext1>();
        if (modern != null)
        {
            modern.VideoProcessorSetStreamColorSpace1(_processor, 0, ColorSpaceType.RgbFullG22NoneP709);
            modern.VideoProcessorSetOutputColorSpace1(_processor, ColorSpaceType.YcbcrStudioG22LeftP709);
            return;
        }
        _context.VideoProcessorSetStreamColorSpace(_processor, 0, new VideoProcessorColorSpace());
        _context.VideoProcessorSetOutputColorSpace(_processor, new VideoProcessorColorSpace { YCbCr_Matrix = 1, Nominal_Range = 1 });
    }

    public bool Fits(int w, int h, int ew, int eh) => _w == w && _h == h && _ew == ew && _eh == eh;

    public ID3D11Texture2D Convert()
    {
        int slot = _next;
        _next = (_next + 1) % PoolSize;
        _context.VideoProcessorBlt(_processor, _views[slot], 0, 1, new[] { new VideoProcessorStream { Enable = true, InputSurface = _input } });
        return _pool[slot];
    }

    public void Dispose()
    {
        foreach (ID3D11VideoProcessorOutputView view in _views)
            view?.Dispose();
        foreach (ID3D11Texture2D texture in _pool)
            texture?.Dispose();
        _input?.Dispose();
        _processor?.Dispose();
        _enumerator?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}
