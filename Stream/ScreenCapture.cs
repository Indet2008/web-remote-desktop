using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Remote;

internal sealed partial class ScreenCapture : IDisposable
{
    private static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
    private readonly EncoderParameters _params = new(1);
    private readonly MemoryStream _buffer = new();
    private Bitmap _full;
    private Bitmap _scaled;
    private int _quality = -1;

    public ScreenCapture() => _duplicator = new DesktopDuplicator { BeforeClose = WaitEncoder };

    public static Rectangle VirtualBounds => new(
        Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN),
        Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN),
        Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN),
        Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));

    public static List<Rectangle> Monitors()
    {
        List<(Rectangle Rect, bool Primary)> list = new();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, ref Native.RECT r, IntPtr data) =>
        {
            Native.MONITORINFO mi = new() { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfo(h, ref mi))
                list.Add((Rectangle.FromLTRB(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom), (mi.dwFlags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        return list.OrderByDescending(m => m.Primary).ThenBy(m => m.Rect.X).ThenBy(m => m.Rect.Y).Select(m => m.Rect).ToList();
    }

    private readonly FrameDiff _diff = new();
    private Bitmap _last;

    public void ForceFull() => _diff.Reset();

    public byte[] CaptureFrame(Rectangle region, int maxWidth, int quality)
    {
        SetQuality(quality);
        LeaveGpu();
        Bitmap output = Grab(region, maxWidth);
        _last = output;

        Rectangle all = new(0, 0, output.Width, output.Height);
        BitmapData data = output.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        int stride = Math.Abs(data.Stride);
        try
        {
            Marshal.Copy(data.Scan0, _diff.Buffer(stride, output.Height), 0, stride * output.Height);
        }
        finally
        {
            output.UnlockBits(data);
        }

        List<Rectangle> rects = _diff.Compare(output.Width, output.Height, stride, out _);
        return rects.Count == 0 ? null : Pack(output, rects);
    }

    private VideoEncoder _enc;
    private byte[] _nv12;
    private int _vw, _vh;
    private int _pendingEncodes;

    public sealed class VideoException(string message, Exception inner) : Exception(message, inner);

    private bool _h264HwFailed;

    public string HardwareFailed { get; set; }

    private VideoEncoder OpenEncoder(bool hevc, int ew, int eh, int fps, int bitrate)
    {
        if (hevc)
            return new VideoEncoder(true, true, ew, eh, fps, bitrate);
        if (!_h264HwFailed)
        {
            try
            {
                return new VideoEncoder(false, true, ew, eh, fps, bitrate);
            }
            catch (Exception e)
            {
                _h264HwFailed = true;
                HardwareFailed = "H.264 하드웨어 인코더를 쓸 수 없어 소프트웨어 인코더를 씁니다: " + e.Message;
            }
        }
        return new VideoEncoder(false, false, ew, eh, fps, bitrate);
    }

    public string EncoderName
    {
        get
        {
            VideoEncoder enc = _enc;
            if (enc == null)
                return "";
            return $"{(string.IsNullOrWhiteSpace(enc.Name) ? (enc.Hevc ? "HEVC" : "H.264") : enc.Name)}{(enc.Hardware ? " 하드웨어" : " 소프트웨어")}";
        }
    }

    private byte[] _nv12Spare;

    public Task Running { get; set; } = Task.CompletedTask;

    private void WaitEncoder() => Task.WhenAny(Running).Wait();

    public byte[] CaptureVideo(bool hevc, Rectangle region, int maxWidth, int fps, int bitrate, bool forceKey, int tileQuality, out Func<List<byte[]>> job)
    {
        job = null;
        LeaveGpu();
        Bitmap output = Grab(region, maxWidth);
        _last = output;
        int w = output.Width, h = output.Height;
        Rectangle all = new(0, 0, w, h);
        BitmapData data = output.LockBits(all, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        int stride = Math.Abs(data.Stride);
        try
        {
            Marshal.Copy(data.Scan0, _diff.Buffer(stride, h), 0, stride * h);
        }
        finally
        {
            output.UnlockBits(data);
        }
        List<Rectangle> rects = _diff.Compare(w, h, stride, out bool full);
        bool changed = rects.Count > 0 || full;
        bool large = full;
        if (!large)
        {
            long area = 0;
            foreach (Rectangle r in rects)
                area += (long)r.Width * r.Height;
            large = area * 10 >= (long)w * h;
        }
        if (!large)
            WaitEncoder();
        if (!changed && !forceKey && _pendingEncodes == 0 && _enc != null)
            return null;
        if (changed && !large && !forceKey && _enc != null && _enc.Hevc == hevc && _enc.Pending == 0)
        {
            _pendingEncodes = 0;
            SetQuality(tileQuality);
            return Pack(output, rects);
        }

        int align = hevc ? 31 : 15;
        int ew = (w + align) & ~align, eh = (h + align) & ~align;
        if (changed || _nv12 == null || _vw != w || _vh != h)
        {
            (_nv12, _nv12Spare) = (_nv12Spare, _nv12);
            ToNv12(_diff.Latest, w, h, stride, ew, eh);
        }
        byte[] picture = _nv12;
        job = () => EncodeVideo(picture, hevc, w, h, ew, eh, fps, bitrate, forceKey, changed);
        return null;
    }

    private List<byte[]> EncodeVideo(byte[] picture, bool hevc, int w, int h, int ew, int eh, int fps, int bitrate, bool forceKey, bool changed)
    {
        try
        {
            if (changed)
                _pendingEncodes = 0;
            if (_enc == null || _enc.Hevc != hevc || _enc.Width != ew || _enc.Height != eh || _enc.Fps != fps || _enc.Gpu || forceKey || Math.Abs(_enc.Bitrate - bitrate) > bitrate / 4)
            {
                _enc?.Dispose();
                _enc = null;
                _enc = OpenEncoder(hevc, ew, eh, fps, bitrate);
            }
            List<(byte[] Data, bool Key)> encoded;
            try
            {
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                encoded = _enc.Encode(picture, !changed);
                EncodeMs += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            catch (Exception) when (_enc.Hardware && !hevc)
            {
                HardwareFailed = "H.264 하드웨어 인코더 오류로 소프트웨어 인코더로 바꿉니다";
                _h264HwFailed = true;
                _enc.Dispose();
                _enc = new VideoEncoder(false, false, ew, eh, fps, bitrate);
                encoded = _enc.Encode(picture, !changed);
            }
            if (encoded.Count == 0)
            {
                _pendingEncodes = changed ? 4 : Math.Max(0, _pendingEncodes - 1);
                return null;
            }
            if (!changed && _pendingEncodes > 0)
                _pendingEncodes = _enc.Pending == 0 ? 0 : _pendingEncodes - 1;
            else if (changed && _enc.Pending > 0)
                _pendingEncodes = 1;
            return Packets(encoded, hevc, w, h, ew, eh);
        }
        catch (Exception e)
        {
            _enc?.Dispose();
            _enc = null;
            throw new VideoException(e.Message, e);
        }
    }

    private static List<byte[]> Packets(List<(byte[] Data, bool Key)> encoded, bool hevc, int w, int h, int ew, int eh) =>
        encoded.ConvertAll(part => VideoPacket(part.Key && !hevc ? H264Latency.Patch(part.Data) : part.Data, part.Key, hevc, w, h, ew, eh));

    private static byte[] VideoPacket(byte[] encoded, bool key, bool hevc, int w, int h, int ew, int eh)
    {
        byte[] packet = new byte[10 + encoded.Length];
        packet[0] = (byte)(hevc ? 4 : 3);
        packet[1] = (byte)(key ? 1 : 0);
        BitConverter.TryWriteBytes(packet.AsSpan(2), (ushort)w);
        BitConverter.TryWriteBytes(packet.AsSpan(4), (ushort)h);
        BitConverter.TryWriteBytes(packet.AsSpan(6), (ushort)ew);
        BitConverter.TryWriteBytes(packet.AsSpan(8), (ushort)eh);
        encoded.CopyTo(packet, 10);
        return packet;
    }

    private void ToNv12(byte[] bgra, int w, int h, int stride, int ew, int eh)
    {
        int size = ew * eh * 3 / 2;
        if (_nv12 == null || _nv12.Length != size)
            _nv12 = new byte[size];
        _vw = w;
        _vh = h;
        Span<byte> yPlane = _nv12.AsSpan(0, ew * eh);
        Span<byte> uv = _nv12.AsSpan(ew * eh);
        yPlane.Fill(16);
        uv.Fill(128);
        byte[] nv12 = _nv12;
        int bands = Math.Clamp(Math.Min(Environment.ProcessorCount / 2, h / 128), 1, 4);
        if (bands == 1)
            ConvertRows(bgra, nv12, w, h, stride, ew, eh, 0, h);
        else
            Parallel.For(0, bands, i =>
            {
                int from = (int)((long)h * i / bands) & ~1;
                int to = i == bands - 1 ? h : (int)((long)h * (i + 1) / bands) & ~1;
                ConvertRows(bgra, nv12, w, h, stride, ew, eh, from, to);
            });
    }

    private static void ConvertRows(byte[] bgra, byte[] nv12, int w, int h, int stride, int ew, int eh, int from, int to)
    {
        Span<byte> yPlane = nv12.AsSpan(0, ew * eh);
        Span<byte> uv = nv12.AsSpan(ew * eh);
        for (int y = from; y < to; y++)
        {
            ReadOnlySpan<byte> row = bgra.AsSpan(y * stride, w * 4);
            Span<byte> yRow = yPlane.Slice(y * ew, w);
            for (int x = 0, i = 0; x < w; x++, i += 4)
                yRow[x] = (byte)((47 * row[i + 2] + 157 * row[i + 1] + 16 * row[i] + 4096 + 128) >> 8);
        }
        int cw = w / 2, ch = Math.Min(h, to) / 2;
        for (int cy = from / 2; cy < ch; cy++)
        {
            ReadOnlySpan<byte> r0 = bgra.AsSpan(cy * 2 * stride, w * 4);
            ReadOnlySpan<byte> r1 = bgra.AsSpan((cy * 2 + 1) * stride, w * 4);
            Span<byte> uvRow = uv.Slice(cy * ew, cw * 2);
            for (int cx = 0; cx < cw; cx++)
            {
                int i = cx * 8;
                int b = r0[i] + r0[i + 4] + r1[i] + r1[i + 4];
                int g = r0[i + 1] + r0[i + 5] + r1[i + 1] + r1[i + 5];
                int r = r0[i + 2] + r0[i + 6] + r1[i + 2] + r1[i + 6];
                uvRow[cx * 2] = (byte)Math.Clamp((-26 * r - 87 * g + 112 * b + 4 * 32768 + 512) >> 10, 0, 255);
                uvRow[cx * 2 + 1] = (byte)Math.Clamp((112 * r - 102 * g - 10 * b + 4 * 32768 + 512) >> 10, 0, 255);
            }
        }
    }

    public void ResetVideo()
    {
        _enc?.Dispose();
        _enc = null;
    }

    public byte[] RefineFull(int quality)
    {
        if (_last == null)
            return null;
        SetQuality(quality);
        return Pack(_last, new List<Rectangle> { new(0, 0, _last.Width, _last.Height) });
    }

    private void SetQuality(int quality)
    {
        if (quality == _quality)
            return;
        _params.Param[0]?.Dispose();
        _params.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
        _quality = quality;
    }

    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _oldObj;
    private Bitmap _view;
    private bool _gdiFailed;

    private readonly DesktopDuplicator _duplicator;
    private IntPtr _bits;
    private (IntPtr Handle, Point At, bool Drawn) _cursorDrawn;
    private bool _viewFromDuplicator;

    public bool FastCapture { get; set; } = true;

    public string CaptureName => GpuActive ? "DXGI → GPU" : _secure != null ? "보안 화면" : _viewFromDuplicator ? "DXGI" : "GDI" + (_duplicator.Error == null ? "" : $" ({_duplicator.Error})");

    public double GrabMs { get; set; }

    public double EncodeMs { get; set; }

    public double IdleMs { get; set; }

    public int TakeDesktopFrames()
    {
        int n = _viewFromDuplicator || GpuActive ? _duplicator.DesktopFrames : -1;
        _duplicator.DesktopFrames = 0;
        return n;
    }

    public uint FrameWait { get; set; }

    private Bitmap Grab(Rectangle region, int maxWidth)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        Bitmap result = GrabCore(region, maxWidth);
        GrabMs += System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds - _duplicator.WaitedMs;
        IdleMs += _duplicator.WaitedMs;
        _duplicator.WaitedMs = 0;
        return result;
    }

    private bool GrabDuplicator(Rectangle region, int w, int h)
    {
        Bitmap before = _view;
        EnsureDib(w, h);
        var cursor = CursorState(region);
        bool must = !_viewFromDuplicator || before != _view || cursor != _cursorDrawn;
        Native.GdiFlush();
        if (!_duplicator.Capture(region, _bits, w, h, must, cursor == _cursorDrawn ? FrameWait : 0, out bool copied))
        {
            _viewFromDuplicator = false;
            return false;
        }
        _viewFromDuplicator = true;
        if (copied)
        {
            DrawCursor(_memDc, region, w / (double)region.Width);
            Native.GdiFlush();
            _cursorDrawn = cursor;
        }
        return true;
    }

    private (IntPtr, Point, bool) CursorState(Rectangle region)
    {
        Native.CURSORINFO ci = new() { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref ci) || (ci.flags & Native.CURSOR_SHOWING) == 0 || !region.Contains(ci.ptScreenPos.X, ci.ptScreenPos.Y))
            return (IntPtr.Zero, Point.Empty, false);
        Point at = new(ci.ptScreenPos.X, ci.ptScreenPos.Y);
        bool known = CursorNames.TryGetValue(ci.hCursor, out string name);
        CursorName = known ? name : "default";
        return known && ClientDrawsCursor?.Invoke(at) == true ? (IntPtr.Zero, Point.Empty, false) : (ci.hCursor, at, true);
    }

    private static (int W, int H) Fit(Rectangle region, int maxWidth)
    {
        if (maxWidth <= 0 || region.Width <= maxWidth)
            return (region.Width, region.Height);
        int w = maxWidth & ~1;
        return (w, Math.Max(2, (int)Math.Round(region.Height * (w / (double)region.Width)) & ~1));
    }

    private Bitmap GrabCore(Rectangle region, int maxWidth)
    {
        (int w, int h) = Fit(region, maxWidth);
        _secure = null;
        if (SecureDesktop.Active && GrabSecure(region, w, h))
            return _view;
        if (!_gdiFailed)
        {
            try
            {
                if (FastCapture && GrabDuplicator(region, w, h))
                    return _view;
                return GrabGdi(region, w, h);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw;
            }
            catch
            {
                _gdiFailed = true;
                FreeDib();
            }
        }
        return GrabLegacy(region, w, h);
    }

    private Native.CURSORINFO? _secure;
    private byte[] _securePixels;

    private bool GrabSecure(Rectangle region, int w, int h)
    {
        if (!SecureDesktop.Capture(region, w, h, ref _securePixels, out Native.CURSORINFO cursor))
            return false;
        EnsureDib(w, h);
        _viewFromDuplicator = false;
        _secure = cursor;
        Native.GdiFlush();
        Marshal.Copy(_securePixels, 0, _bits, w * h * 4);
        DrawCursor(_memDc, region, w / (double)region.Width);
        Native.GdiFlush();
        return true;
    }

    private Bitmap GrabGdi(Rectangle region, int w, int h)
    {
        EnsureDib(w, h);
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception();
        bool ok;
        try
        {
            if (w == region.Width && h == region.Height)
            {
                ok = Native.BitBlt(_memDc, 0, 0, w, h, screen, region.Left, region.Top, Native.SRCCOPY);
            }
            else
            {
                Native.SetStretchBltMode(_memDc, 4);
                Native.SetBrushOrgEx(_memDc, 0, 0, IntPtr.Zero);
                ok = Native.StretchBlt(_memDc, 0, 0, w, h, screen, region.Left, region.Top, region.Width, region.Height, Native.SRCCOPY);
            }
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
        if (!ok)
            throw new System.ComponentModel.Win32Exception();
        DrawCursor(_memDc, region, w / (double)region.Width);
        Native.GdiFlush();
        return _view;
    }

    private void EnsureDib(int w, int h)
    {
        if (_view != null && _view.Width == w && _view.Height == h)
            return;
        FreeDib();
        _memDc = Native.CreateCompatibleDC(IntPtr.Zero);
        if (_memDc == IntPtr.Zero)
            throw new InvalidOperationException("CreateCompatibleDC");
        Native.BITMAPINFOHEADER info = new()
        {
            biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = w,
            biHeight = -h,
            biPlanes = 1,
            biBitCount = 32,
        };
        _dib = Native.CreateDIBSection(_memDc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
        _bits = bits;
        if (_dib == IntPtr.Zero || bits == IntPtr.Zero)
            throw new InvalidOperationException("CreateDIBSection");
        _oldObj = Native.SelectObject(_memDc, _dib);
        _view = new Bitmap(w, h, w * 4, PixelFormat.Format32bppRgb, bits);
    }

    private void FreeDib()
    {
        if (_last == _view)
            _last = null;
        _view?.Dispose();
        _view = null;
        if (_memDc != IntPtr.Zero)
        {
            if (_oldObj != IntPtr.Zero)
                Native.SelectObject(_memDc, _oldObj);
            Native.DeleteDC(_memDc);
        }
        if (_dib != IntPtr.Zero)
            Native.DeleteObject(_dib);
        _memDc = _dib = _oldObj = IntPtr.Zero;
    }

    private Bitmap GrabLegacy(Rectangle region, int w, int h)
    {
        _full = Ensure(_full, region.Width, region.Height);
        using (Graphics g = Graphics.FromImage(_full))
        {
            g.CopyFromScreen(region.Left, region.Top, 0, 0, region.Size, CopyPixelOperation.SourceCopy);
            IntPtr hdc = g.GetHdc();
            try { DrawCursor(hdc, region, 1); }
            finally { g.ReleaseHdc(hdc); }
        }
        if (w == region.Width && h == region.Height)
            return _full;
        _scaled = Ensure(_scaled, w, h);
        using (Graphics g = Graphics.FromImage(_scaled))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(_full, new Rectangle(0, 0, w, h), 0, 0, _full.Width, _full.Height, GraphicsUnit.Pixel);
        }
        return _scaled;
    }

    public byte[] RefineLossless()
    {
        if (_last == null)
            return null;
        return Pack(_last, new List<Rectangle> { new(0, 0, _last.Width, _last.Height) }, true);
    }

    private byte[] Pack(Bitmap source, List<Rectangle> rects, bool png = false)
    {
        _buffer.SetLength(0);
        using BinaryWriter w = new(_buffer, System.Text.Encoding.UTF8, true);
        w.Write((byte)1);
        w.Write((ushort)source.Width);
        w.Write((ushort)source.Height);
        w.Write((ushort)rects.Count);
        foreach (Rectangle r in rects)
        {
            w.Write((ushort)r.X);
            w.Write((ushort)r.Y);
            w.Write((ushort)r.Width);
            w.Write((ushort)r.Height);
            long lenPos = _buffer.Position;
            w.Write(0u);
            long start = _buffer.Position;
            if (r.X == 0 && r.Y == 0 && r.Width == source.Width && r.Height == source.Height)
            {
                if (png)
                    source.Save(_buffer, ImageFormat.Png);
                else
                    source.Save(_buffer, Jpeg, _params);
            }
            else
            {
                using Bitmap tile = source.Clone(r, PixelFormat.Format32bppRgb);
                tile.Save(_buffer, Jpeg, _params);
            }
            long end = _buffer.Position;
            _buffer.Position = lenPos;
            w.Write((uint)(end - start));
            _buffer.Position = end;
        }
        w.Flush();
        return _buffer.ToArray();
    }

    private static Bitmap Ensure(Bitmap bmp, int w, int h)
    {
        if (bmp != null && bmp.Width == w && bmp.Height == h)
            return bmp;
        bmp?.Dispose();
        return new Bitmap(w, h, PixelFormat.Format32bppRgb);
    }

    private static readonly Dictionary<IntPtr, string> CursorNames = LoadCursorNames();

    private static Dictionary<IntPtr, string> LoadCursorNames()
    {
        Dictionary<IntPtr, string> names = new();
        foreach ((int id, string name) in new[]
        {
            (32512, "default"), (32513, "text"), (32514, "wait"), (32515, "crosshair"), (32516, "default"), (32642, "nwse-resize"), (32643, "nesw-resize"),
            (32644, "ew-resize"), (32645, "ns-resize"), (32646, "move"), (32648, "not-allowed"), (32649, "pointer"), (32650, "progress"), (32651, "help"),
        })
        {
            IntPtr handle = Native.LoadCursor(IntPtr.Zero, id);
            if (handle != IntPtr.Zero)
                names.TryAdd(handle, name);
        }
        return names;
    }

    public string CursorName { get; private set; } = "default";

    public Func<Point, bool> ClientDrawsCursor { get; set; }

    private void DrawCursor(IntPtr hdc, Rectangle region, double scale)
    {
        Native.CURSORINFO ci = _secure ?? new() { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (_secure == null && !Native.GetCursorInfo(ref ci) || (ci.flags & Native.CURSOR_SHOWING) == 0 || !region.Contains(ci.ptScreenPos.X, ci.ptScreenPos.Y))
            return;

        bool known = CursorNames.TryGetValue(ci.hCursor, out string cursor);
        CursorName = known ? cursor : "default";
        if (known && ClientDrawsCursor?.Invoke(new Point(ci.ptScreenPos.X, ci.ptScreenPos.Y)) == true)
            return;

        int hx = 0, hy = 0;
        if (Native.GetIconInfo(ci.hCursor, out Native.ICONINFO ii))
        {
            hx = ii.xHotspot;
            hy = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
        }
        int x = (int)Math.Round((ci.ptScreenPos.X - region.Left - hx) * scale);
        int y = (int)Math.Round((ci.ptScreenPos.Y - region.Top - hy) * scale);
        int size = scale >= 0.999 ? 0 : Math.Max(12, (int)Math.Round(Native.GetSystemMetrics(13) * scale));
        Native.DrawIconEx(hdc, x, y, ci.hCursor, size, size, 0, IntPtr.Zero, 3);
    }

    public void Dispose()
    {
        if (_gpuTried)
            GpuGuard.End(false);
        if (!Task.WhenAny(Running).Wait(3000))
        {
            Running.ContinueWith(_ => Free(), TaskScheduler.Default);
            return;
        }
        Free();
    }

    private void Free()
    {
        ResetVideo();
        _duplicator.Dispose();
        FreeDib();
        _full?.Dispose();
        _scaled?.Dispose();
        _params.Dispose();
        _buffer.Dispose();
    }
}
