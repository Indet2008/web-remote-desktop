using System.Drawing;

namespace Remote;

internal sealed class FrameDiff
{
    public const int Tile = 64;
    private const double FullThreshold = 0.45;

    private byte[] _prev;
    private byte[] _cur;
    private int _width;
    private int _height;
    private int _stride;

    public byte[] Buffer(int stride, int height)
    {
        int size = stride * height;
        if (_cur == null || _cur.Length != size)
            _cur = new byte[size];
        return _cur;
    }

    public void Reset() => _prev = null;

    public byte[] Latest => _prev;

    public List<Rectangle> Compare(int width, int height, int stride, out bool full)
    {
        full = _prev == null || width != _width || height != _height || stride != _stride || _prev.Length != _cur.Length;
        List<Rectangle> changed = new();
        if (!full)
        {
            int cols = (width + Tile - 1) / Tile;
            int rows = (height + Tile - 1) / Tile;
            long area = 0;
            for (int ty = 0; ty < rows; ty++)
            {
                int y0 = ty * Tile;
                int th = Math.Min(Tile, height - y0);
                int runStart = -1;
                for (int tx = 0; tx <= cols; tx++)
                {
                    bool dirty = tx < cols && TileChanged(tx * Tile, y0, Math.Min(Tile, width - tx * Tile), th);
                    if (dirty && runStart < 0)
                        runStart = tx;
                    if (!dirty && runStart >= 0)
                    {
                        int x0 = runStart * Tile;
                        int x1 = Math.Min(width, tx * Tile);
                        changed.Add(new Rectangle(x0, y0, x1 - x0, th));
                        area += (long)(x1 - x0) * th;
                        runStart = -1;
                    }
                }
            }
            full = area > (long)width * height * FullThreshold;
            changed = MergeVertical(changed);
        }

        (_prev, _cur) = (_cur, _prev);
        _width = width;
        _height = height;
        _stride = stride;
        return full ? new List<Rectangle> { new(0, 0, width, height) } : changed;
    }

    private bool TileChanged(int x, int y, int w, int h)
    {
        int offset = x * 4;
        int length = w * 4;
        for (int row = y; row < y + h; row++)
        {
            int start = row * _stride + offset;
            if (!_cur.AsSpan(start, length).SequenceEqual(_prev.AsSpan(start, length)))
                return true;
        }
        return false;
    }

    private static List<Rectangle> MergeVertical(List<Rectangle> rects)
    {
        List<Rectangle> result = new();
        foreach (Rectangle r in rects)
        {
            int i = result.FindIndex(m => m.X == r.X && m.Width == r.Width && m.Bottom == r.Y);
            if (i >= 0)
                result[i] = new Rectangle(r.X, result[i].Y, r.Width, result[i].Height + r.Height);
            else
                result.Add(r);
        }
        return result;
    }
}
