using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TelegramChatGptBridge.Security;

public static class WebhookSigner
{
    public static byte[] Key(string secret)
    {
        if (!secret.StartsWith("whsec_", StringComparison.Ordinal)) throw new ArgumentException("Expected a whsec_ signing secret.");
        byte[] key;
        try { key = Convert.FromBase64String(secret[6..]); }
        catch (FormatException) { throw new ArgumentException("Signing secret must contain valid base64."); }
        if (key.Length is < 24 or > 64) throw new ArgumentException("Signing key must contain 24–64 bytes.");
        return key;
    }

    public static string Sign(string secret, string id, string timestamp, byte[] body)
    {
        var prefix = Encoding.UTF8.GetBytes($"{id}.{timestamp}.");
        var signed = new byte[prefix.Length + body.Length];
        prefix.CopyTo(signed, 0);
        body.CopyTo(signed, prefix.Length);
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(Key(secret), signed));
    }

    public static HttpRequestMessage Request(Uri url, string subscriptionId, string id,
        string secret, byte[] body, DateTimeOffset now, string? previousSecret = null)
    {
        if (body.Length > 256 * 1024) throw new ArgumentException("Event body exceeds 256 KiB.");
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = Sign(secret, id, timestamp, body);
        if (previousSecret is not null) signature += " " + Sign(previousSecret, id, timestamp, body);
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("webhook-id", id);
        request.Headers.Add("webhook-timestamp", timestamp);
        request.Headers.Add("webhook-signature", signature);
        request.Headers.Add("X-MCP-Subscription-Id", subscriptionId);
        return request;
    }
}
