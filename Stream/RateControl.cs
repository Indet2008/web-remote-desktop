using System.Diagnostics;

namespace Remote;

internal sealed class RateControl
{
    private const int Floor = 1_500_000;
    private const double StepMs = 250;

    private readonly object _gate = new();
    private readonly Queue<double> _sent = new();
    private readonly Queue<(double At, double Ms)> _floorSamples = new();
    private readonly Func<double> _clock;
    private double _sum;
    private int _count;
    private double _stepAt;
    private double _holdUntil;
    private double _rate;
    private int _applied;
    private double _trim = 1;
    private double _windowAt = -1;
    private long _windowBytes;
    private bool _settling;

    public RateControl(Func<double> clock = null)
    {
        long start = Stopwatch.GetTimestamp();
        _clock = clock ?? (() => Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    public double Delay { get; private set; }

    public void Sent()
    {
        lock (_gate)
            _sent.Enqueue(_clock());
    }

    public double Trim
    {
        get
        {
            lock (_gate)
                return _trim;
        }
    }

    public void Encoded(int bytes)
    {
        lock (_gate)
        {
            double now = _clock();
            double span = now - _windowAt;
            if (_windowAt < 0 || span > 3000)
            {
                (_windowAt, _windowBytes, _settling) = (now, 0, true);
                return;
            }
            _windowBytes += bytes;
            if (span < 1000)
                return;
            double actual = _windowBytes * 8000.0 / span;
            bool settled = !_settling;
            (_windowAt, _windowBytes, _settling) = (now, 0, false);
            if (!settled || _applied == 0)
                return;
            double before = _trim;
            if (actual > _applied * 1.15)
                _trim = Math.Max(0.2, _trim * Math.Max(0.5, _applied / actual));
            else if (actual < _applied * 0.85 && _trim < 1)
                _trim = Math.Min(1, _trim * 1.1);
            _settling = _trim != before;
        }
    }

    public void Lost()
    {
        lock (_gate)
            _sent.Clear();
    }

    public void Acked()
    {
        lock (_gate)
        {
            if (_sent.Count == 0)
                return;
            double now = _clock();
            double ms = now - _sent.Dequeue();
            _sum += ms;
            _count++;
            while (_floorSamples.Count > 0 && now - _floorSamples.Peek().At > 15000)
                _floorSamples.Dequeue();
            if (_floorSamples.Count < 2000)
                _floorSamples.Enqueue((now, ms));
        }
    }

    public int Rate(int cap)
    {
        lock (_gate)
        {
            double now = _clock();
            if (_rate <= 0)
                _rate = cap * 0.6;
            if (now - _stepAt >= StepMs)
            {
                _stepAt = now;
                double waiting = _sent.Count > 0 ? now - _sent.Peek() : 0;
                if (_count > 0 || waiting > 0)
                {
                    double average = _count > 0 ? _sum / _count : 0;
                    double seen = Math.Max(average, waiting);
                    double floor = _floorSamples.Count > 0 ? _floorSamples.Min(s => s.Ms) : seen;
                    if (_count > 0)
                        Delay = average;
                    if (seen > floor + 40 + floor * 0.3)
                    {
                        if (now >= _holdUntil)
                        {
                            _rate *= 0.7;
                            _holdUntil = now + 500;
                        }
                    }
                    else if (_count > 0 && seen < floor + 18 && now >= _holdUntil)
                    {
                        _rate *= 1.05;
                    }
                }
                _sum = 0;
                _count = 0;
            }
            _rate = Math.Clamp(_rate, Math.Min(Floor, cap), cap);
            if (_applied == 0 || Math.Abs(_rate - _applied) > _applied * 0.08 || _rate >= cap && _applied < cap)
                _applied = (int)_rate;
            return (int)(Math.Min(_applied, cap) * _trim);
        }
    }
}
