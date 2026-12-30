namespace Remote;

internal static class CursorPixels
{
    public static int[] Merge(int[] dark, int[] light)
    {
        int[] result = new int[dark.Length];
        for (int i = 0; i < result.Length; i++)
        {
            int db = dark[i] & 255, dg = (dark[i] >> 8) & 255, dr = (dark[i] >> 16) & 255;
            int lb = light[i] & 255, lg = (light[i] >> 8) & 255, lr = (light[i] >> 16) & 255;
            int spread = (lr - dr + lg - dg + lb - db) / 3;
            if (spread < -8)
            {
                result[i] = unchecked((int)0xFF000000);
                continue;
            }
            int alpha = Math.Clamp(255 - spread, 0, 255);
            if (alpha < 3)
                continue;
            result[i] = alpha << 24 | Scale(dr, alpha) << 16 | Scale(dg, alpha) << 8 | Scale(db, alpha);
        }
        return result;
    }

    private static int Scale(int value, int alpha) => Math.Min(255, (value * 255 + alpha / 2) / alpha);
}
