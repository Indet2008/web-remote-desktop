using System.Runtime.InteropServices;

namespace Remote;

internal static class ClipboardSync
{
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_DIB = 8;
    public const int MaxImageBytes = 12 * 1024 * 1024;
    private const uint GMEM_MOVEABLE = 0x0002;
    public const int MaxChars = 200_000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll")]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll")]
    private static extern IntPtr SetClipboardData(uint format, IntPtr mem);

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string name);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr GlobalSize(IntPtr mem);

    private static readonly uint CF_PNG = RegisterClipboardFormatW("PNG");

    public static uint OwnSeq;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalLock(IntPtr mem);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(IntPtr mem);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr mem);

    private static readonly object Gate = new();

    private static bool Open()
    {
        for (int i = 0; i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero))
                return true;
            Thread.Sleep(20);
        }
        return false;
    }

    public static string GetText()
    {
        lock (Gate)
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT) || !Open())
                return null;
            try
            {
                IntPtr handle = GetClipboardData(CF_UNICODETEXT);
                if (handle == IntPtr.Zero)
                    return null;
                IntPtr ptr = GlobalLock(handle);
                if (ptr == IntPtr.Zero)
                    return null;
                try
                {
                    string text = Marshal.PtrToStringUni(ptr);
                    return text != null && text.Length > MaxChars ? text[..MaxChars] : text;
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }
    }

    private static byte[] ReadHandle(uint format)
    {
        IntPtr handle = GetClipboardData(format);
        if (handle == IntPtr.Zero)
            return null;
        long size = (long)GlobalSize(handle);
        if (size <= 0 || size > MaxImageBytes * 4L)
            return null;
        IntPtr ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero)
            return null;
        try
        {
            byte[] data = new byte[size];
            Marshal.Copy(ptr, data, 0, data.Length);
            return data;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    public static bool HasImage => CF_PNG != 0 && IsClipboardFormatAvailable(CF_PNG) || IsClipboardFormatAvailable(CF_DIB);

    public static byte[] GetImagePng()
    {
        byte[] png = null, dib = null;
        lock (Gate)
        {
            if (!HasImage || !Open())
                return null;
            try
            {
                if (CF_PNG != 0 && IsClipboardFormatAvailable(CF_PNG))
                    png = ReadHandle(CF_PNG);
                if (png == null && IsClipboardFormatAvailable(CF_DIB))
                    dib = ReadHandle(CF_DIB);
            }
            finally
            {
                CloseClipboard();
            }
        }
        if (png != null)
            return png.Length <= MaxImageBytes ? png : null;
        if (dib == null || dib.Length < 40)
            return null;
        int headerSize = BitConverter.ToInt32(dib, 0);
        int bitCount = BitConverter.ToInt16(dib, 14);
        int compression = BitConverter.ToInt32(dib, 16);
        int colors = BitConverter.ToInt32(dib, 32);
        if (colors == 0 && bitCount <= 8)
            colors = 1 << bitCount;
        int masks = compression == 3 && headerSize == 40 ? 12 : 0;
        int offset = 14 + headerSize + masks + colors * 4;
        using MemoryStream bmp = new();
        bmp.Write("BM"u8);
        bmp.Write(BitConverter.GetBytes(14 + dib.Length));
        bmp.Write(new byte[4]);
        bmp.Write(BitConverter.GetBytes(offset));
        bmp.Write(dib);
        bmp.Position = 0;
        using System.Drawing.Image image = System.Drawing.Image.FromStream(bmp);
        using MemoryStream output = new();
        image.Save(output, System.Drawing.Imaging.ImageFormat.Png);
        return output.Length <= MaxImageBytes ? output.ToArray() : null;
    }

    private static IntPtr Global(byte[] data)
    {
        IntPtr mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
        if (mem == IntPtr.Zero)
            return IntPtr.Zero;
        IntPtr ptr = GlobalLock(mem);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(mem);
            return IntPtr.Zero;
        }
        Marshal.Copy(data, 0, ptr, data.Length);
        GlobalUnlock(mem);
        return mem;
    }

    public static bool SetImage(byte[] png)
    {
        if (png == null || png.Length == 0 || png.Length > MaxImageBytes)
            return false;
        byte[] dib;
        try
        {
            using MemoryStream input = new(png);
            using System.Drawing.Bitmap source = new(input);
            using System.Drawing.Bitmap copy = new(source.Width, source.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(copy))
            {
                g.Clear(System.Drawing.Color.White);
                g.DrawImage(source, 0, 0, source.Width, source.Height);
            }
            using MemoryStream bmp = new();
            copy.Save(bmp, System.Drawing.Imaging.ImageFormat.Bmp);
            dib = bmp.ToArray()[14..];
        }
        catch
        {
            return false;
        }
        lock (Gate)
        {
            if (!Open())
                return false;
            try
            {
                EmptyClipboard();
                IntPtr dibMem = Global(dib);
                if (dibMem == IntPtr.Zero || SetClipboardData(CF_DIB, dibMem) == IntPtr.Zero)
                {
                    if (dibMem != IntPtr.Zero)
                        GlobalFree(dibMem);
                    return false;
                }
                if (CF_PNG != 0)
                {
                    IntPtr pngMem = Global(png);
                    if (pngMem != IntPtr.Zero && SetClipboardData(CF_PNG, pngMem) == IntPtr.Zero)
                        GlobalFree(pngMem);
                }
            }
            finally
            {
                CloseClipboard();
            }
            OwnSeq = GetClipboardSequenceNumber();
            return true;
        }
    }

    public static bool SetText(string text)
    {
        text ??= "";
        if (text.Length > MaxChars)
            text = text[..MaxChars];
        lock (Gate)
        {
            if (!Open())
                return false;
            try
            {
                EmptyClipboard();
                int bytes = (text.Length + 1) * 2;
                IntPtr mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
                if (mem == IntPtr.Zero)
                    return false;
                IntPtr ptr = GlobalLock(mem);
                if (ptr == IntPtr.Zero)
                {
                    GlobalFree(mem);
                    return false;
                }
                char[] chars = (text + "\0").ToCharArray();
                Marshal.Copy(chars, 0, ptr, chars.Length);
                GlobalUnlock(mem);
                if (SetClipboardData(CF_UNICODETEXT, mem) == IntPtr.Zero)
                {
                    GlobalFree(mem);
                    return false;
                }
            }
            finally
            {
                CloseClipboard();
            }
            OwnSeq = GetClipboardSequenceNumber();
            return true;
        }
    }
}
