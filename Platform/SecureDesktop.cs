using System.Buffers.Binary;
using System.ComponentModel;
using System.Drawing;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Remote;

internal static class SecureDesktop
{
    public const byte OpCapture = 1;
    public const byte OpInput = 2;
    public const int MaxInputs = 2000;
    public const int MaxSide = 16384;
    public const int RequestSize = 25;
    public const int ReplySize = 24;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr OpenInputDesktop(int flags, bool inherit, uint access);

    [DllImport("user32.dll")]
    public static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformationW(IntPtr obj, int index, byte[] info, int length, out int needed);

    public static string PipeName(int session) => $"RemoteSecureDesktop-{session}";

    public static string DesktopName(IntPtr desktop)
    {
        byte[] name = new byte[512];
        return GetUserObjectInformationW(desktop, 2, name, name.Length, out int needed) && needed >= 2
            ? Encoding.Unicode.GetString(name, 0, Math.Min(needed, name.Length) - 2)
            : null;
    }

    private static long _checkedAt = long.MinValue;
    private static volatile bool _active;

    public static bool Active
    {
        get
        {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _checkedAt);
            if (last != long.MinValue && now - last < 50)
                return _active;
            _active = Check();
            Interlocked.Exchange(ref _checkedAt, now);
            return _active;
        }
    }

    private static bool Check()
    {
        IntPtr desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero)
            return Marshal.GetLastWin32Error() == 5;
        try
        {
            return DesktopName(desktop) is string name && !name.Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private sealed class Channel
    {
        private readonly object _gate = new();
        private NamedPipeClientStream _pipe;
        private long _retryAt;

        public bool Use(Func<Stream, CancellationToken, Task<bool>> action)
        {
            lock (_gate)
            {
                try
                {
                    if (_pipe is not { IsConnected: true } && !Open())
                        return false;
                    using CancellationTokenSource limit = new(TimeSpan.FromSeconds(3));
                    return action(_pipe, limit.Token).GetAwaiter().GetResult();
                }
                catch
                {
                    Close();
                    return false;
                }
            }
        }

        private bool Open()
        {
            Close();
            if (Environment.TickCount64 < _retryAt)
                return false;
            _retryAt = Environment.TickCount64 + 1000;
            if (!SystemStats.IsAdmin)
                return false;
            _pipe = Connect(300);
            return _pipe != null;
        }

        private void Close()
        {
            _pipe?.Dispose();
            _pipe = null;
        }
    }

    private static NamedPipeClientStream Connect(int timeout)
    {
        using System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess();
        NamedPipeClientStream pipe = new(".", PipeName(self.SessionId), PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            pipe.Connect(timeout);
            SecurityIdentifier owner = (SecurityIdentifier)pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            if (owner != null && owner.IsWellKnown(WellKnownSidType.LocalSystemSid))
                return pipe;
        }
        catch
        {
        }
        pipe.Dispose();
        return null;
    }

    public static bool Reachable()
    {
        using NamedPipeClientStream pipe = Connect(500);
        return pipe != null;
    }

    private static readonly Channel Capturing = new();
    private static readonly Channel Typing = new();

    public static byte[] Request(Rectangle region, int w, int h)
    {
        byte[] data = new byte[RequestSize];
        data[0] = OpCapture;
        int at = 1;
        foreach (int v in new[] { region.X, region.Y, region.Width, region.Height, w, h })
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(at), v);
            at += 4;
        }
        return data;
    }

    public static bool Capture(Rectangle region, int w, int h, ref byte[] pixels, out Native.CURSORINFO cursor)
    {
        byte[] buffer = pixels == null || pixels.Length != w * h * 4 ? new byte[w * h * 4] : pixels;
        byte[] head = new byte[ReplySize];
        bool ok = Capturing.Use(async (pipe, ct) =>
        {
            await pipe.WriteAsync(Request(region, w, h), ct);
            await pipe.ReadExactlyAsync(head, ct);
            if (BinaryPrimitives.ReadInt32LittleEndian(head) != 0)
                return false;
            await pipe.ReadExactlyAsync(buffer, ct);
            return true;
        });
        pixels = buffer;
        cursor = new Native.CURSORINFO
        {
            cbSize = Marshal.SizeOf<Native.CURSORINFO>(),
            flags = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4)),
            hCursor = new IntPtr(BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(8))),
            ptScreenPos = new Native.POINT { X = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(16)), Y = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(20)) },
        };
        return ok;
    }

    public static byte[] Pack(ReadOnlySpan<Native.INPUT> inputs)
    {
        ReadOnlySpan<byte> raw = MemoryMarshal.AsBytes(inputs);
        byte[] data = new byte[5 + raw.Length];
        data[0] = OpInput;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(1), inputs.Length);
        raw.CopyTo(data.AsSpan(5));
        return data;
    }

    public static bool Send(Native.INPUT[] inputs)
    {
        byte[] data = Pack(inputs);
        return Typing.Use(async (pipe, ct) =>
        {
            await pipe.WriteAsync(data, ct);
            return true;
        });
    }
}
