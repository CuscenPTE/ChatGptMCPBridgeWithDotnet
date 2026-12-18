using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using TelegramChatGptBridge.Configuration;

namespace TelegramChatGptBridge.Security;

public static class BridgeIdentity
{
    public const string Scope = "bridge:access";
    public static string Owner(ClaimsPrincipal user) => user.FindFirstValue("sub")
        ?? throw new UnauthorizedAccessException("Missing authenticated subject.");

    public static bool SecretEquals(string supplied, string expected) => expected.Length > 0
        && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
}

// Never usable through the public hostname, even when cloudflared connects from loopback.
public sealed class LocalDevelopmentAuthentication(
    IOptionsMonitor<AuthenticationSchemeOptions> schemes, ILoggerFactory logger,
    UrlEncoder encoder, IOptions<BridgeOptions> bridge)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemes, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var host = Request.Host.Host;
        var localHost = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
        if (!localHost || (Context.Connection.RemoteIpAddress is { } remote && !IPAddress.IsLoopback(remote)))
            return Task.FromResult(AuthenticateResult.Fail("Local development authentication is restricted to localhost."));
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal)
            || !BridgeIdentity.SecretEquals(header[7..], bridge.Value.DevelopmentToken))
            return Task.FromResult(AuthenticateResult.Fail("A local development token is required."));
        var identity = new ClaimsIdentity([new Claim("sub", "local-developer"),
            new Claim("scope", BridgeIdentity.Scope)], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
