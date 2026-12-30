using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Remote;

internal static partial class UpdateSignature
{
    private const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEM/M81Uv6rBWgKor3hhc+DnVktXhKUkvh8iQQu36f2i1qBLxi4ZUYazJXVRkuffpqZ5+4M006HUHHuANtEBamMQ==";

    [GeneratedRegex(@"\s*<!--\s*remote-signature:\s*([A-Za-z0-9+/=]+)\s*-->\s*")]
    private static partial Regex Marker();

    public static (string Notes, string Signature) Split(string body)
    {
        Match m = Marker().Match(body ?? "");
        return (Marker().Replace(body ?? "", "\n").Trim(), m.Success ? m.Groups[1].Value : null);
    }

    public static bool Valid(string version, string sha256, string signature, string publicKey = PublicKey)
    {
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(sha256) || string.IsNullOrWhiteSpace(signature))
            return false;
        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            byte[] data = Encoding.UTF8.GetBytes($"Remote\n{version.Trim()}\n{sha256.Trim().ToLowerInvariant()}");
            return key.VerifyData(data, Convert.FromBase64String(signature), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }
    }
}
