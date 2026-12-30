using System.Globalization;

namespace Remote;

internal static class PowerSchedule
{
    private static readonly object Lock = new();
    private static readonly TimeSpan Late = TimeSpan.FromMinutes(2);
    private static Database _db;
    private static Action<string> _log;
    private static string _action;
    private static DateTime _at;
    private static CancellationTokenSource _cts;

    private static readonly Dictionary<string, string> Names = new() { ["restart"] = "다시 시작", ["shutdown"] = "전원 끄기", ["sleep"] = "절전" };

    public static void Init(Database db, Action<string> log)
    {
        _db = db;
        _log = log;
        string saved = db.GetSetting("power_schedule");
        if (string.IsNullOrEmpty(saved))
            return;
        string[] parts = saved.Split('|');
        if (parts.Length == 2 && DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime at))
        {
            if (at < DateTime.UtcNow.AddMinutes(-10))
            {
                db.SetSetting("power_schedule", "");
                return;
            }
            Set(parts[0], at < DateTime.UtcNow ? DateTime.UtcNow.AddMinutes(1) : at);
            log($"전원 예약을 다시 걸었습니다: {Names.GetValueOrDefault(parts[0], parts[0])} {_at.ToLocalTime():MM-dd HH:mm}");
        }
    }

    public static void Set(string action, DateTime atUtc)
    {
        lock (Lock)
        {
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            _action = action;
            _at = atUtc;
            _db?.SetSetting("power_schedule", $"{action}|{atUtc:O}");
            CancellationToken token = _cts.Token;
            _ = Task.Run(async () =>
            {
                while (DateTime.UtcNow < atUtc)
                {
                    TimeSpan left = atUtc - DateTime.UtcNow;
                    await Task.Delay(left > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : left < TimeSpan.Zero ? TimeSpan.Zero : left, token);
                }
                lock (Lock)
                {
                    if (token.IsCancellationRequested)
                        return;
                    _action = null;
                    _db?.SetSetting("power_schedule", "");
                }
                if (DateTime.UtcNow - atUtc > Late)
                {
                    _log?.Invoke($"예약한 전원 명령을 건너뜁니다: {Names.GetValueOrDefault(action, action)} (PC 가 절전 중이라 예약 시각 {atUtc.ToLocalTime():MM-dd HH:mm} 이 지났습니다)");
                    return;
                }
                _log?.Invoke($"예약한 전원 명령 실행: {Names.GetValueOrDefault(action, action)}");
                try { SystemControl.Power(action); }
                catch (Exception e) { _log?.Invoke($"예약한 전원 명령을 실행하지 못했습니다: {e.Message}"); }
            }, token);
        }
    }

    public static void Cancel()
    {
        lock (Lock)
        {
            _cts?.Cancel();
            _cts = null;
            _action = null;
            _db?.SetSetting("power_schedule", "");
        }
    }

    public static object Current()
    {
        lock (Lock)
        {
            if (_action == null)
                return new { action = (string)null };
            return new { action = _action, name = Names.GetValueOrDefault(_action, _action), at = _at.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), minutesLeft = Math.Max(0, (int)Math.Ceiling((_at - DateTime.UtcNow).TotalMinutes)) };
        }
    }
}
