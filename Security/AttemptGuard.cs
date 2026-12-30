namespace Remote;

internal sealed class AttemptGuard(int max)
{
    private static readonly TimeSpan LockTime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Memory = TimeSpan.FromHours(1);

    private readonly Dictionary<string, (int Fails, DateTime Until, DateTime Last)> _items = new();

    public bool TryBegin(string key, out int count)
    {
        DateTime now = DateTime.UtcNow;
        lock (_items)
        {
            _items.TryGetValue(key, out var cur);
            count = cur.Fails;
            if (cur.Until > now)
                return false;
            if (cur.Fails >= max || now - cur.Last > Memory)
                cur.Fails = 0;
            count = cur.Fails + 1;
            _items[key] = (count, count >= max ? now + LockTime : DateTime.MinValue, now);
            return true;
        }
    }

    public void Refund(string key)
    {
        lock (_items)
        {
            if (_items.TryGetValue(key, out var cur) && cur.Fails > 0)
                _items[key] = (cur.Fails - 1, DateTime.MinValue, cur.Last);
        }
    }

    public void Clear(string key)
    {
        lock (_items)
            _items.Remove(key);
    }

    public void Cleanup()
    {
        DateTime now = DateTime.UtcNow;
        lock (_items)
            foreach (var kv in _items.ToArray())
                if (kv.Value.Until < now && now - kv.Value.Last > Memory)
                    _items.Remove(kv.Key);
    }
}
