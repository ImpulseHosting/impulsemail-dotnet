using System.Security.Cryptography;
using System.Text;

namespace ImpulseMail;

public static class WebhookVerifier
{
    public static string Sign(string rawBody, long timestamp, string secret)
    {
        return Sign(Encoding.UTF8.GetBytes(rawBody), timestamp, secret);
    }

    public static string Sign(byte[] rawBody, long timestamp, string secret)
    {
        var prefix = Encoding.UTF8.GetBytes($"{timestamp}.");
        var payload = new byte[prefix.Length + rawBody.Length];
        Buffer.BlockCopy(prefix, 0, payload, 0, prefix.Length);
        Buffer.BlockCopy(rawBody, 0, payload, prefix.Length, rawBody.Length);

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(payload);
        return "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool Verify(
        string rawBody,
        string? timestampHeader,
        string? signatureHeader,
        string secret,
        long toleranceSeconds = 300,
        long? nowUnixSeconds = null)
    {
        return Verify(
            Encoding.UTF8.GetBytes(rawBody),
            timestampHeader,
            signatureHeader,
            secret,
            toleranceSeconds,
            nowUnixSeconds);
    }

    public static bool Verify(
        byte[] rawBody,
        string? timestampHeader,
        string? signatureHeader,
        string secret,
        long toleranceSeconds = 300,
        long? nowUnixSeconds = null)
    {
        if (string.IsNullOrEmpty(secret) || toleranceSeconds <= 0)
            return false;

        var tsStr = (timestampHeader ?? string.Empty).Trim();
        if (tsStr.Length == 0 || !long.TryParse(tsStr, out var ts) || ts <= 0)
            return false;

        var now = nowUnixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - ts) > toleranceSeconds)
            return false;

        var sig = (signatureHeader ?? string.Empty).Trim();
        if (!sig.StartsWith("sha256=", StringComparison.Ordinal) || sig.Length != 71)
            return false;

        var expected = Sign(rawBody, ts, secret);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(sig));
    }
}
