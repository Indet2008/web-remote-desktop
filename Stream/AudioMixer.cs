namespace Remote;

internal sealed class AudioMixer
{
    public const int LowRate = 24000;
    public const int HighRate = 48000;

    private readonly Action<byte[]> _onChunk;
    private readonly int _rate;
    private readonly int _outputs;
    private readonly short[] _pending;
    private readonly double[] _sum = new double[2];
    private int _count;
    private int _taken;
    private double _position;

    public AudioMixer(Action<byte[]> onChunk, bool hiFi)
    {
        _onChunk = onChunk;
        HiFi = hiFi;
        _rate = hiFi ? HighRate : LowRate;
        _outputs = hiFi ? 2 : 1;
        _pending = new short[(hiFi ? _rate / 100 : _rate / 25) * _outputs];
    }

    public bool HiFi { get; }

    public void Add(ReadOnlySpan<byte> data, int sourceRate, int channels, int bytesPer, bool isFloat)
    {
        int frameBytes = bytesPer * channels;
        if (frameBytes == 0 || sourceRate <= 0)
            return;
        double step = _rate / (double)sourceRate;
        for (int at = 0; at + frameBytes <= data.Length; at += frameBytes)
        {
            if (_outputs == 2)
            {
                double left = Sample(data, at, bytesPer, isFloat);
                double right = channels > 1 ? Sample(data, at + bytesPer, bytesPer, isFloat) : left;
                if (channels > 2)
                {
                    double center = Sample(data, at + 2 * bytesPer, bytesPer, isFloat) * 0.707;
                    left += center;
                    right += center;
                    if (channels >= 6)
                    {
                        left += Sample(data, at + 4 * bytesPer, bytesPer, isFloat) * 0.707;
                        right += Sample(data, at + 5 * bytesPer, bytesPer, isFloat) * 0.707;
                    }
                }
                _sum[0] += left;
                _sum[1] += right;
            }
            else
            {
                double total = 0;
                for (int c = 0; c < channels; c++)
                    total += Sample(data, at + c * bytesPer, bytesPer, isFloat);
                _sum[0] += total / channels;
            }
            _taken++;
            _position += step;
            if (_position < 1 - 1e-9)
                continue;
            do
            {
                _position = Math.Max(0, _position - 1);
                for (int c = 0; c < _outputs; c++)
                    _pending[_count++] = (short)Math.Clamp(_sum[c] / _taken * 32767, -32768, 32767);
                if (_count == _pending.Length)
                    Flush();
            }
            while (_position >= 1 - 1e-9);
            _sum[0] = _sum[1] = 0;
            _taken = 0;
        }
    }

    private static double Sample(ReadOnlySpan<byte> data, int at, int bytesPer, bool isFloat) =>
        isFloat ? BitConverter.ToSingle(data.Slice(at, 4))
        : bytesPer == 2 ? BitConverter.ToInt16(data.Slice(at, 2)) / 32768.0
        : bytesPer == 3 ? (data[at] << 8 | data[at + 1] << 16 | data[at + 2] << 24) / 2147483648.0
        : bytesPer == 4 ? BitConverter.ToInt32(data.Slice(at, 4)) / 2147483648.0
        : 0;

    private void Flush()
    {
        byte[] packet = new byte[1 + _count * 2];
        packet[0] = (byte)(HiFi ? 5 : 2);
        Buffer.BlockCopy(_pending, 0, packet, 1, _count * 2);
        _count = 0;
        _onChunk(packet);
    }
}
