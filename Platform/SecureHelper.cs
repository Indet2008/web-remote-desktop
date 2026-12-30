using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Remote;

internal static class SecureHelper
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(IntPtr desktop);

    public static int Run(string parent)
    {
        using (WindowsIdentity me = WindowsIdentity.GetCurrent())
            if (!me.IsSystem || !int.TryParse(parent, out _))
                return 1;
        Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
        Process service;
        try { service = Process.GetProcessById(int.Parse(parent)); }
        catch { return 1; }
        Start(() =>
        {
            service.WaitForExit();
            Environment.Exit(0);
        });
        string name;
        using (Process self = Process.GetCurrentProcess())
            name = SecureDesktop.PipeName(self.SessionId);
        bool first = true;
        while (true)
        {
            NamedPipeServerStream pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 8, PipeTransmissionMode.Byte,
                    first ? PipeOptions.FirstPipeInstance : PipeOptions.None, 1 << 20, 1 << 16, Security());
                first = false;
                pipe.WaitForConnection();
            }
            catch
            {
                if (pipe == null)
                    Thread.Sleep(1000);
                pipe?.Dispose();
                continue;
            }
            Start(() =>
            {
                using (pipe)
                    try { new Connection(pipe).Serve(); } catch { }
            });
        }
    }

    private static void Start(ThreadStart body) => new Thread(body) { IsBackground = true }.Start();

    private static PipeSecurity Security()
    {
        SecurityIdentifier system = new(WellKnownSidType.LocalSystemSid, null);
        PipeSecurity s = new();
        s.SetAccessRuleProtection(true, false);
        s.SetOwner(system);
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        s.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        s.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        return s;
    }

    private sealed class Connection(Stream pipe)
    {
        private static readonly int InputSize = Marshal.SizeOf<Native.INPUT>();
        private IntPtr _desktop;
        private byte[] _pixels = [];

        public void Serve()
        {
            try
            {
                while (true)
                {
                    int op = pipe.ReadByte();
                    if (op == SecureDesktop.OpCapture)
                        Capture();
                    else if (op == SecureDesktop.OpInput)
                        Input();
                    else
                        return;
                }
            }
            finally
            {
                if (_desktop != IntPtr.Zero)
                    SecureDesktop.CloseDesktop(_desktop);
            }
        }

        private bool Attach()
        {
            IntPtr desktop = SecureDesktop.OpenInputDesktop(0, false, 0x02000000);
            if (desktop == IntPtr.Zero)
                return false;
            string name = SecureDesktop.DesktopName(desktop);
            if (name == null || name.Equals("Default", StringComparison.OrdinalIgnoreCase) || !SetThreadDesktop(desktop))
            {
                SecureDesktop.CloseDesktop(desktop);
                return false;
            }
            if (_desktop != IntPtr.Zero)
                SecureDesktop.CloseDesktop(_desktop);
            _desktop = desktop;
            return true;
        }

        private void Input()
        {
            byte[] count = new byte[4];
            pipe.ReadExactly(count);
            int n = BinaryPrimitives.ReadInt32LittleEndian(count);
            if (n is < 1 or > SecureDesktop.MaxInputs)
                throw new InvalidDataException();
            byte[] raw = new byte[n * InputSize];
            pipe.ReadExactly(raw);
            if (Attach())
                Native.SendInput((uint)n, MemoryMarshal.Cast<byte, Native.INPUT>(raw).ToArray(), InputSize);
        }

        private void Capture()
        {
            byte[] request = new byte[SecureDesktop.RequestSize - 1];
            pipe.ReadExactly(request);
            int[] v = MemoryMarshal.Cast<byte, int>(request).ToArray();
            if (v[2] is < 1 or > SecureDesktop.MaxSide || v[3] is < 1 or > SecureDesktop.MaxSide || v[4] is < 1 or > SecureDesktop.MaxSide || v[5] is < 1 or > SecureDesktop.MaxSide)
                throw new InvalidDataException();
            byte[] head = new byte[SecureDesktop.ReplySize];
            bool ok = Attach() && Grab(v);
            BinaryPrimitives.WriteInt32LittleEndian(head, ok ? 0 : 1);
            Native.CURSORINFO ci = new() { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
            if (ok && Native.GetCursorInfo(ref ci))
            {
                BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), ci.flags);
                BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(8), ci.hCursor.ToInt64());
                BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(16), ci.ptScreenPos.X);
                BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(20), ci.ptScreenPos.Y);
            }
            pipe.Write(head);
            if (ok)
                pipe.Write(_pixels, 0, v[4] * v[5] * 4);
            pipe.Flush();
        }

        private bool Grab(int[] v)
        {
            int w = v[4], h = v[5];
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero)
                return false;
            IntPtr dc = IntPtr.Zero, dib = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                dc = Native.CreateCompatibleDC(screen);
                Native.BITMAPINFOHEADER info = new()
                {
                    biSize = (uint)Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                };
                dib = Native.CreateDIBSection(dc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero)
                    return false;
                old = Native.SelectObject(dc, dib);
                bool ok;
                if (w == v[2] && h == v[3])
                {
                    ok = Native.BitBlt(dc, 0, 0, w, h, screen, v[0], v[1], Native.SRCCOPY);
                }
                else
                {
                    Native.SetStretchBltMode(dc, 4);
                    Native.SetBrushOrgEx(dc, 0, 0, IntPtr.Zero);
                    ok = Native.StretchBlt(dc, 0, 0, w, h, screen, v[0], v[1], v[2], v[3], Native.SRCCOPY);
                }
                if (!ok)
                    return false;
                Native.GdiFlush();
                if (_pixels.Length != w * h * 4)
                    _pixels = new byte[w * h * 4];
                Marshal.Copy(bits, _pixels, 0, _pixels.Length);
                return true;
            }
            finally
            {
                if (old != IntPtr.Zero)
                    Native.SelectObject(dc, old);
                if (dib != IntPtr.Zero)
                    Native.DeleteObject(dib);
                if (dc != IntPtr.Zero)
                    Native.DeleteDC(dc);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }
}
