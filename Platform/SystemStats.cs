using System.Diagnostics;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using System.Management;
using System.Runtime.InteropServices;

namespace Remote;

internal sealed class SystemStats : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint Low;
        public uint High;
        public ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

    private ulong _idle;
    private ulong _total;
    private List<PerformanceCounter> _zones;
    private bool _zonesTried;
    private bool _precise;
    private bool _wmiFailed;
    private DateTime _tempAt = DateTime.MinValue;
    private double? _temp;

    public double CpuPercent()
    {
        if (!GetSystemTimes(out FILETIME idle, out FILETIME kernel, out FILETIME user))
            return 0;
        ulong total = kernel.Value + user.Value;
        ulong dIdle = idle.Value - _idle;
        ulong dTotal = total - _total;
        bool first = _total == 0;
        _idle = idle.Value;
        _total = total;
        if (first || dTotal == 0)
            return 0;
        return Math.Clamp(100.0 * (dTotal - dIdle) / dTotal, 0, 100);
    }

    public (ulong Used, ulong Total) Memory()
    {
        MEMORYSTATUSEX m = new() { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m))
            return (0, 0);
        return (m.ullTotalPhys - m.ullAvailPhys, m.ullTotalPhys);
    }

    public double? CpuTemperature()
    {
        if (DateTime.UtcNow - _tempAt < TimeSpan.FromSeconds(3))
            return _temp;
        _tempAt = DateTime.UtcNow;
        _temp = FromDriver() ?? FromCounters() ?? FromWmi();
        return _temp;
    }

    private static readonly object DriverGate = new();
    private static Computer _computer;
    private bool _driverFailed;

    public static bool IsAdmin
    {
        get
        {
            using WindowsIdentity id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    public string TemperatureSource { get; private set; }

    private double? FromDriver()
    {
        if (_driverFailed)
            return null;
        lock (DriverGate)
            return ReadDriver();
    }

    private double? ReadDriver()
    {
        try
        {
            if (_computer == null)
            {
                if (!IsAdmin)
                {
                    _driverFailed = true;
                    return null;
                }
                _computer = new Computer { IsCpuEnabled = true };
                _computer.Open();
            }

            double? best = null;
            foreach (IHardware hw in _computer.Hardware.Where(h => h.HardwareType == HardwareType.Cpu))
            {
                hw.Update();
                ISensor[] temps = hw.Sensors.Where(x => x.SensorType == SensorType.Temperature && x.Value is > 5 and < 125).ToArray();
                ISensor pick = temps.FirstOrDefault(x => x.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                    ?? temps.FirstOrDefault(x => x.Name.Contains("Max", StringComparison.OrdinalIgnoreCase))
                    ?? temps.FirstOrDefault(x => x.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase));
                double? value = pick?.Value ?? (temps.Length > 0 ? temps.Max(x => x.Value) : null);
                if (value is double v && (best == null || v > best))
                    best = Math.Round(v, 1);
            }
            if (best == null)
            {
                _driverFailed = true;
            }
            else
            {
                TemperatureSource = "cpu";
            }
            return best;
        }
        catch
        {
            _driverFailed = true;
            try { _computer?.Close(); } catch { }
            _computer = null;
            return null;
        }
    }

    private double? FromCounters()
    {
        try
        {
            if (!_zonesTried)
            {
                _zonesTried = true;
                if (PerformanceCounterCategory.Exists("Thermal Zone Information"))
                {
                    PerformanceCounterCategory cat = new("Thermal Zone Information");
                    _precise = cat.CounterExists("High Precision Temperature");
                    string counter = _precise ? "High Precision Temperature" : "Temperature";
                    _zones = cat.GetInstanceNames()
                        .Select(n => new PerformanceCounter("Thermal Zone Information", counter, n, true))
                        .ToList();
                }
            }
            if (_zones == null || _zones.Count == 0)
                return null;
            double max = _zones.Select(c => (_precise ? c.NextValue() / 10.0 : c.NextValue()) - 273.15).Where(Valid).DefaultIfEmpty(double.NaN).Max();
            if (!double.IsNaN(max))
                TemperatureSource = "board";
            return double.IsNaN(max) ? null : Math.Round(max, 1);
        }
        catch
        {
            _zones = null;
            return null;
        }
    }

    private double? FromWmi()
    {
        if (_wmiFailed)
            return null;
        try
        {
            using ManagementObjectSearcher searcher = new(@"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            using ManagementObjectCollection found = searcher.Get();
            double max = found.Cast<ManagementObject>()
                .Select(o => { using (o) return Convert.ToDouble(o["CurrentTemperature"]) / 10.0 - 273.15; })
                .Where(Valid).DefaultIfEmpty(double.NaN).Max();
            return double.IsNaN(max) ? null : Math.Round(max, 1);
        }
        catch
        {
            _wmiFailed = true;
            return null;
        }
    }

    private static bool Valid(double c) => c > 5 && c < 125;

    public void Dispose()
    {
        if (_zones != null)
            foreach (PerformanceCounter c in _zones)
                c.Dispose();
    }
}
