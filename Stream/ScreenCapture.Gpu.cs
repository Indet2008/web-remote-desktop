using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using Vortice.Direct3D11;

namespace Remote;

internal sealed partial class ScreenCapture
{
    private const double LostGraceMs = 1500;

    private bool _gpuTried;
    private long _gpuSince;
    private long _gpuLostAt;
    private long _gpuFailedAt;
    private int _gpuFails;
    private double _gpuRetryMs;
    private string _gpuLogged;
    private int _gpuGeneration;
    private bool _gpuStale;
    private bool _pointerSeen;
    private readonly Dictionary<IntPtr, string> _cursorImages = new();

    public bool GpuActive { get; private set; }

    public string GpuNote { get; private set; }

    public string CursorImage { get; private set; }

    private void LeaveGpu()
    {
        CursorImage = null;
        if (CursorName == "none" || CursorName.StartsWith('#'))
            CursorName = "default";
        _duplicator.Gpu = false;
        if (!GpuActive)
            return;
        GpuActive = false;
        _viewFromDuplicator = false;
        WaitEncoder();
        _pendingEncodes = 0;
        _diff.Reset();
        if (_gpuTried)
            GpuGuard.End(false);
        _gpuTried = false;
    }

    public bool CaptureGpu(bool hevc, Rectangle region, int maxWidth, int fps, int bitrate, bool forceKey, uint wait, out Func<List<byte[]>> job)
    {
        job = null;
        if (!FastCapture || SecureDesktop.Active)
            return false;
        if (_gpuFailedAt != 0 && (_gpuFails >= 3 || Stopwatch.GetElapsedTime(_gpuFailedAt).TotalMilliseconds < _gpuRetryMs))
            return false;
        if (GpuGuard.Blocked is string blocked)
        {
            GpuNote = blocked;
            return false;
        }
        bool fresh;
        long started = Stopwatch.GetTimestamp();
        try
        {
            if (!_gpuTried)
            {
                _gpuTried = true;
                _gpuSince = Stopwatch.GetTimestamp();
                GpuGuard.Begin();
            }
            else if (_gpuSince != 0 && Stopwatch.GetElapsedTime(_gpuSince).TotalSeconds > 20)
            {
                _gpuSince = 0;
                GpuGuard.End(true);
            }
            _duplicator.Gpu = true;
            if (!GpuActive)
                _gpuStale = true;
            UpdateCursor(region);
            VideoEncoder running = _enc;
            if (!_duplicator.Next(region, running is { Gpu: true, Pending: > 0 } ? 4u : wait, out fresh))
            {
                if (_gpuLostAt == 0)
                    _gpuLostAt = Stopwatch.GetTimestamp();
                if (GpuActive && Stopwatch.GetElapsedTime(_gpuLostAt).TotalMilliseconds < LostGraceMs)
                {
                    _gpuStale = true;
                    Thread.Sleep(15);
                    return true;
                }
                return GpuFailed(_duplicator.Error ?? "화면을 가져올 수 없음", false);
            }
            _gpuLostAt = 0;
            if (_gpuGeneration != _duplicator.Generation)
            {
                _gpuGeneration = _duplicator.Generation;
                _gpuStale = true;
            }
            GpuActive = true;
            if (!fresh && !forceKey && !_gpuStale)
            {
                if (_enc is { Gpu: true, Pending: > 0 } late)
                    job = () => CollectGpu(late, hevc);
                return true;
            }
            (int w, int h) = Fit(region, maxWidth);
            int align = hevc ? 31 : 15;
            int ew = (w + align) & ~align, eh = (h + align) & ~align;
            ID3D11Texture2D picture = _duplicator.Convert(w, h, ew, eh);
            bool renew = _gpuStale;
            _gpuStale = false;
            job = () => EncodeGpu(picture, hevc, w, h, ew, eh, fps, bitrate, forceKey, renew);
            return true;
        }
        catch (Exception e)
        {
            return GpuFailed(e.GetBaseException().Message);
        }
        finally
        {
            GrabMs += Math.Max(0, Stopwatch.GetElapsedTime(started).TotalMilliseconds - _duplicator.WaitedMs);
            IdleMs += _duplicator.WaitedMs;
            _duplicator.WaitedMs = 0;
        }
    }

    private bool GpuFailed(string reason, bool broken = true)
    {
        if (broken)
            _gpuFails++;
        _gpuRetryMs = broken ? 30000 : 3000;
        _gpuFailedAt = Stopwatch.GetTimestamp();
        _gpuLostAt = 0;
        GpuNote = reason;
        if (_gpuLogged != reason)
            FileLog.Write($"GPU 화면 전송을 쓸 수 없어 기본 방식으로 보냅니다: {reason}");
        _gpuLogged = reason;
        if (_gpuTried)
            GpuGuard.End(false);
        _gpuTried = false;
        return false;
    }

    private (int W, int H, int Ew, int Eh) _gpuSize;

    public string RateMode => _enc is { Gpu: true } e ? e.ConstantRate ? "고정" : "인코더 기본" : null;

    private List<byte[]> CollectGpu(VideoEncoder encoder, bool hevc)
    {
        try
        {
            return Packets(encoder.Collect(20), hevc, _gpuSize.W, _gpuSize.H, _gpuSize.Ew, _gpuSize.Eh);
        }
        catch (Exception e)
        {
            DropGpu(e);
            return null;
        }
    }

    private List<byte[]> EncodeGpu(ID3D11Texture2D picture, bool hevc, int w, int h, int ew, int eh, int fps, int bitrate, bool forceKey, bool renew)
    {
        try
        {
            bool open = renew || _enc == null || !_enc.Gpu || _enc.Hevc != hevc || _enc.Width != ew || _enc.Height != eh || _enc.Fps != fps;
            if (!open && !_enc.SetBitrate(bitrate) && Math.Abs(_enc.Bitrate - bitrate) > _enc.Bitrate / 3)
                open = true;
            if (!open && forceKey && !_enc.ForceKey())
                open = true;
            if (open)
            {
                _enc?.Dispose();
                _enc = null;
                _enc = new VideoEncoder(hevc, true, ew, eh, fps, bitrate, _duplicator.Manager());
            }
            _gpuSize = (w, h, ew, eh);
            long started = Stopwatch.GetTimestamp();
            List<(byte[] Data, bool Key)> encoded = _enc.Encode(picture);
            EncodeMs += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            GpuNote = null;
            return Packets(encoded, hevc, w, h, ew, eh);
        }
        catch (Exception e)
        {
            DropGpu(e);
            return null;
        }
    }

    private void DropGpu(Exception e)
    {
        try { _enc?.Dispose(); } catch { }
        _enc = null;
        _gpuStale = true;
        GpuFailed(e.GetBaseException().Message);
    }

    public bool ReadBackGpu()
    {
        if (!GpuActive)
            return false;
        try
        {
            Rectangle region = _duplicator.Region;
            (int w, int h, _, _) = _gpuSize;
            if (w == 0 || region.IsEmpty)
                return false;
            EnsureDib(w, h);
            Native.GdiFlush();
            _duplicator.ReadBack(_bits, w, h);
            _last = _view;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void UpdateCursor(Rectangle region)
    {
        Native.CURSORINFO info = new() { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref info))
            return;
        if ((info.flags & Native.CURSOR_SHOWING) == 0)
        {
            if (info.flags == 0 && _pointerSeen && Native.GetSystemMetrics(Native.SM_MOUSEPRESENT) != 0)
                (CursorName, CursorImage) = ("none", null);
            return;
        }
        _pointerSeen = true;
        if (CursorNames.TryGetValue(info.hCursor, out string name))
        {
            (CursorName, CursorImage) = (name, null);
            return;
        }
        if (!_cursorImages.TryGetValue(info.hCursor, out string image))
        {
            if (_cursorImages.Count >= 200)
                _cursorImages.Clear();
            image = DescribeCursor(info.hCursor);
            _cursorImages[info.hCursor] = image;
        }
        (CursorName, CursorImage) = image == null ? ("default", null) : ($"#{info.hCursor}", image);
    }

    private static string DescribeCursor(IntPtr cursor)
    {
        if (!Native.GetIconInfo(cursor, out Native.ICONINFO info))
            return null;
        try
        {
            int width, height;
            using (Bitmap shape = Image.FromHbitmap(info.hbmColor != IntPtr.Zero ? info.hbmColor : info.hbmMask))
            {
                width = shape.Width;
                height = info.hbmColor != IntPtr.Zero ? shape.Height : shape.Height / 2;
            }
            if (width is < 1 or > 128 || height is < 1 or > 128)
                return null;
            int[] dark = Paint(cursor, width, height, Color.Black);
            int[] light = Paint(cursor, width, height, Color.White);
            using Bitmap result = new(width, height, PixelFormat.Format32bppArgb);
            BitmapData data = result.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                Marshal.Copy(CursorPixels.Merge(dark, light), 0, data.Scan0, width * height);
            }
            finally
            {
                result.UnlockBits(data);
            }
            using MemoryStream png = new();
            result.Save(png, ImageFormat.Png);
            return JsonSerializer.Serialize(new { t = "cursorimg", d = System.Convert.ToBase64String(png.ToArray()), x = Math.Min(info.xHotspot, width - 1), y = Math.Min(info.yHotspot, height - 1) });
        }
        catch
        {
            return null;
        }
        finally
        {
            if (info.hbmMask != IntPtr.Zero) Native.DeleteObject(info.hbmMask);
            if (info.hbmColor != IntPtr.Zero) Native.DeleteObject(info.hbmColor);
        }
    }

    private static int[] Paint(IntPtr cursor, int width, int height, Color back)
    {
        using Bitmap canvas = new(width, height, PixelFormat.Format32bppRgb);
        using (Graphics g = Graphics.FromImage(canvas))
        {
            g.Clear(back);
            IntPtr hdc = g.GetHdc();
            try { Native.DrawIconEx(hdc, 0, 0, cursor, width, height, 0, IntPtr.Zero, 3); }
            finally { g.ReleaseHdc(hdc); }
        }
        int[] pixels = new int[width * height];
        BitmapData data = canvas.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try { Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); }
        finally { canvas.UnlockBits(data); }
        return pixels;
    }
}
