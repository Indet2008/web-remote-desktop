namespace Remote;

internal static unsafe class FrameScaler
{
    public static (int[] Index, int[] Fraction) Axis(int source, int target)
    {
        int[] index = new int[target];
        int[] fraction = new int[target];
        for (int i = 0; i < target; i++)
        {
            double p = Math.Clamp((i + 0.5) * source / target - 0.5, 0, source - 1);
            int at = Math.Min((int)p, Math.Max(0, source - 2));
            index[i] = at;
            fraction[i] = source < 2 ? 0 : (int)Math.Round((p - at) * 256);
        }
        return (index, fraction);
    }

    public static void Scale(byte* source, int pitch, int sourceHeight, byte* target, int w, int h, int[] xs, int[] xf)
    {
        (int[] ys, int[] yf) = Axis(sourceHeight, h);
        int bands = Math.Clamp(Math.Min(Environment.ProcessorCount / 2, h / 128), 1, 4);
        Parallel.For(0, bands, b =>
        {
            int to = (int)((long)h * (b + 1) / bands);
            for (int y = (int)((long)h * b / bands); y < to; y++)
            {
                byte* r0 = source + ys[y] * (long)pitch;
                byte* r1 = sourceHeight < 2 ? r0 : r0 + pitch;
                int fy = yf[y], gy = 256 - fy;
                byte* o = target + y * (long)w * 4;
                for (int x = 0; x < w; x++, o += 4)
                {
                    int i = xs[x] * 4, fx = xf[x], gx = 256 - fx;
                    int a = gx * gy, c = fx * gy, d = gx * fy, e = fx * fy;
                    o[0] = (byte)((r0[i] * a + r0[i + 4] * c + r1[i] * d + r1[i + 4] * e + 32768) >> 16);
                    o[1] = (byte)((r0[i + 1] * a + r0[i + 5] * c + r1[i + 1] * d + r1[i + 5] * e + 32768) >> 16);
                    o[2] = (byte)((r0[i + 2] * a + r0[i + 6] * c + r1[i + 2] * d + r1[i + 6] * e + 32768) >> 16);
                    o[3] = 255;
                }
            }
        });
    }
}
