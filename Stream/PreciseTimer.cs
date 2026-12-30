using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Remote;

internal sealed class PreciseTimer : IDisposable
{
    private sealed class TimerHandle : WaitHandle
    {
        public TimerHandle(IntPtr handle) => SafeWaitHandle = new SafeWaitHandle(handle, true);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, IntPtr name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, in long due, int period, IntPtr routine, IntPtr argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottling
    {
        public uint Version;
        public uint Control;
        public uint State;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int type, in PowerThrottling info, int size);

    private readonly TimerHandle _timer;

    public PreciseTimer()
    {
        try
        {
            IntPtr handle = CreateWaitableTimerExW(IntPtr.Zero, IntPtr.Zero, 2, 0x1F0003);
            if (handle != IntPtr.Zero)
                _timer = new TimerHandle(handle);
        }
        catch
        {
        }
    }

    public static void StopThrottling()
    {
        try
        {
            IntPtr self = Process.GetCurrentProcess().Handle;
            if (!SetProcessInformation(self, 4, new PowerThrottling { Version = 1, Control = 5 }, 12))
                SetProcessInformation(self, 4, new PowerThrottling { Version = 1, Control = 1 }, 12);
        }
        catch
        {
        }
    }

    public void Wait(double ms, WaitHandle wake = null)
    {
        if (ms <= 0)
            return;
        if (_timer != null && SetWaitableTimer(_timer.SafeWaitHandle, -Math.Max(1, (long)(ms * 10000)), 0, IntPtr.Zero, IntPtr.Zero, false))
        {
            if (wake == null)
                _timer.WaitOne();
            else
                WaitHandle.WaitAny(new[] { _timer, wake });
            return;
        }
        int rounded = Math.Max(1, (int)Math.Round(ms));
        if (wake == null)
            Thread.Sleep(rounded);
        else
            wake.WaitOne(rounded);
    }

    public double Measure()
    {
        long at = Stopwatch.GetTimestamp();
        for (int i = 0; i < 5; i++)
            Wait(1);
        return Stopwatch.GetElapsedTime(at).TotalMilliseconds / 5;
    }

    public void Dispose() => _timer?.Dispose();
}
