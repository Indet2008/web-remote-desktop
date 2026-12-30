namespace Remote;

internal static class H264Latency
{
    private sealed class Reader(byte[] data)
    {
        public int Position { get; private set; }

        public int Bits => data.Length * 8;

        public uint Bit()
        {
            if (Position >= Bits)
                throw new EndOfStreamException();
            uint value = (uint)(data[Position >> 3] >> (7 - (Position & 7))) & 1;
            Position++;
            return value;
        }

        public uint Take(int count)
        {
            uint value = 0;
            for (int i = 0; i < count; i++)
                value = value << 1 | Bit();
            return value;
        }

        public uint Ue()
        {
            int zeros = 0;
            while (Bit() == 0)
                if (++zeros > 31)
                    throw new InvalidDataException();
            return (1u << zeros) - 1 + Take(zeros);
        }

        public void Skip(int count)
        {
            for (int i = 0; i < count; i++)
                Bit();
        }
    }

    private sealed class Writer
    {
        private readonly List<byte> _bytes = new();
        private int _used = 8;

        public void Bit(uint value)
        {
            if (_used == 8)
            {
                _bytes.Add(0);
                _used = 0;
            }
            _bytes[^1] |= (byte)((value & 1) << (7 - _used));
            _used++;
        }

        public void Ue(uint value)
        {
            uint code = value + 1;
            int length = 32 - System.Numerics.BitOperations.LeadingZeroCount(code);
            for (int i = 1; i < length; i++)
                Bit(0);
            for (int i = length - 1; i >= 0; i--)
                Bit(code >> i);
        }

        public void Copy(byte[] source, int from, int to)
        {
            for (int i = from; i < to; i++)
                Bit((uint)(source[i >> 3] >> (7 - (i & 7))) & 1);
        }

        public byte[] Finish()
        {
            Bit(1);
            return _bytes.ToArray();
        }
    }

    public static byte[] Patch(byte[] stream)
    {
        try
        {
            for (int i = 0; i + 4 < stream.Length && i < 512; i++)
            {
                if (stream[i] != 0 || stream[i + 1] != 0 || stream[i + 2] != 1)
                    continue;
                int type = stream[i + 3] & 31;
                if (type is 1 or 5)
                    return stream;
                if (type != 7)
                    continue;
                int start = i + 3, end = start;
                while (end < stream.Length && !(end + 2 < stream.Length && stream[end] == 0 && stream[end + 1] == 0 && stream[end + 2] <= 1))
                    end++;
                byte[] changed = PatchSps(stream.AsSpan(start, end - start));
                if (changed == null)
                    return stream;
                byte[] result = new byte[stream.Length - (end - start) + changed.Length];
                stream.AsSpan(0, start).CopyTo(result);
                changed.CopyTo(result, start);
                stream.AsSpan(end).CopyTo(result.AsSpan(start + changed.Length));
                return result;
            }
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException)
        {
        }
        return stream;
    }

    private static byte[] PatchSps(ReadOnlySpan<byte> nal)
    {
        List<byte> raw = new(nal.Length);
        for (int i = 1, zeros = 0; i < nal.Length; i++)
        {
            if (zeros >= 2 && nal[i] == 3)
            {
                zeros = 0;
                continue;
            }
            zeros = nal[i] == 0 ? zeros + 1 : 0;
            raw.Add(nal[i]);
        }
        byte[] sps = raw.ToArray();
        Reader r = new(sps);
        uint profile = r.Take(8);
        if (profile is not (66 or 77 or 88 or 100))
            return null;
        r.Skip(16);
        r.Ue();
        if (profile == 100)
        {
            if (r.Ue() == 3)
                return null;
            r.Ue();
            r.Ue();
            r.Skip(1);
            if (r.Bit() != 0)
                return null;
        }
        r.Ue();
        uint order = r.Ue();
        if (order == 0)
            r.Ue();
        else if (order == 1)
        {
            r.Skip(1);
            r.Ue();
            r.Ue();
            for (uint n = r.Ue(); n > 0; n--)
                r.Ue();
        }
        uint references = r.Ue();
        r.Skip(1);
        r.Ue();
        r.Ue();
        if (r.Bit() == 0)
            r.Skip(1);
        r.Skip(1);
        if (r.Bit() != 0)
            for (int i = 0; i < 4; i++)
                r.Ue();

        Writer w = new();
        int vui = r.Position;
        if (r.Bit() == 0)
        {
            w.Copy(sps, 0, vui);
            w.Bit(1);
            for (int i = 0; i < 8; i++)
                w.Bit(0);
        }
        else
        {
            SkipVui(r);
            int at = r.Position;
            if (r.Bit() != 0)
            {
                r.Skip(1);
                r.Ue();
                r.Ue();
                r.Ue();
                r.Ue();
                int reorderAt = r.Position;
                if (r.Ue() == 0)
                    return null;
                w.Copy(sps, 0, reorderAt);
                w.Ue(0);
                w.Ue(references);
                return Wrap(nal[0], w.Finish());
            }
            w.Copy(sps, 0, at);
        }
        w.Bit(1);
        w.Bit(1);
        w.Ue(0);
        w.Ue(0);
        w.Ue(16);
        w.Ue(16);
        w.Ue(0);
        w.Ue(references);
        return Wrap(nal[0], w.Finish());
    }

    private static void SkipVui(Reader r)
    {
        if (r.Bit() != 0 && r.Take(8) == 255)
            r.Skip(32);
        if (r.Bit() != 0)
            r.Skip(1);
        if (r.Bit() != 0)
        {
            r.Skip(4);
            if (r.Bit() != 0)
                r.Skip(24);
        }
        if (r.Bit() != 0)
        {
            r.Ue();
            r.Ue();
        }
        if (r.Bit() != 0)
            r.Skip(65);
        bool nal = SkipHrd(r);
        bool vcl = SkipHrd(r);
        if (nal || vcl)
            r.Skip(1);
        r.Skip(1);
    }

    private static bool SkipHrd(Reader r)
    {
        if (r.Bit() == 0)
            return false;
        uint count = r.Ue() + 1;
        if (count > 32)
            throw new InvalidDataException();
        r.Skip(8);
        for (uint i = 0; i < count; i++)
        {
            r.Ue();
            r.Ue();
            r.Skip(1);
        }
        r.Skip(20);
        return true;
    }

    private static byte[] Wrap(byte header, byte[] body)
    {
        List<byte> nal = new(body.Length + 4) { header };
        int zeros = 0;
        foreach (byte b in body)
        {
            if (zeros >= 2 && b <= 3)
            {
                nal.Add(3);
                zeros = 0;
            }
            nal.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return nal.ToArray();
    }
}
