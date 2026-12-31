using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Filmodex.Portal;

/// <summary>Podpis żądań do portalu.</summary>
public static class RequestSigner
{
    public static string Hash(ReadOnlySpan<byte> body) => Convert.ToHexStringLower(SHA256.HashData(body));

    public static string Sign(byte[] secret, string method, string pathAndQuery, string instanceId, long timestamp, string nonce, ReadOnlySpan<byte> body)
    {
        var text = string.Join('\n', method, pathAndQuery, instanceId, timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture), nonce, Hash(body));
        return Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(text)));
    }
}
