using System.Security.Cryptography;
using System.Text;

namespace Remote;

internal static class Totp
{
    public const int Period = 30;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(20);

    public static string Base32(byte[] data)
    {
        StringBuilder sb = new();
        int buffer = 0, bits = 0;
        foreach (byte b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }
        if (bits > 0)
            sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static string Uri(byte[] secret, string account) =>
        $"otpauth://totp/{System.Uri.EscapeDataString("Remote:" + account)}?secret={Base32(secret)}&issuer=Remote&algorithm=SHA1&digits=6&period={Period}";

    public static long CurrentStep => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / Period;

    public static long? Match(byte[] secret, string code, long after)
    {
        code = new string((code ?? "").Where(char.IsDigit).ToArray());
        if (code.Length != 6)
            return null;
        long now = CurrentStep;
        for (long step = now - 1; step <= now + 1; step++)
        {
            if (step <= after)
                continue;
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), Encoding.ASCII.GetBytes(code)))
                return step;
        }
        return null;
    }

    private static string Code(byte[] secret, long step)
    {
        byte[] counter = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian)
            Array.Reverse(counter);
        byte[] hash = HMACSHA1.HashData(secret, counter);
        int offset = hash[^1] & 0x0F;
        int value = ((hash[offset] & 0x7F) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (value % 1_000_000).ToString("D6");
    }

    public static string Protect(byte[] secret) =>
        Convert.ToBase64String(OperatingSystem.IsWindows()
            ? ProtectedData.Protect(secret, Encoding.UTF8.GetBytes("Remote.Totp"), DataProtectionScope.LocalMachine)
            : secret);

    public static byte[] Unprotect(string stored) =>
        OperatingSystem.IsWindows()
            ? ProtectedData.Unprotect(Convert.FromBase64String(stored), Encoding.UTF8.GetBytes("Remote.Totp"), DataProtectionScope.LocalMachine)
            : Convert.FromBase64String(stored);
}
