namespace TelegramChatGptBridge.Configuration;

public sealed class BridgeOptions
{
    public string PublicBaseUrl { get; set; } = "https://chatmcp.cuscen.link";
    public string AuthenticationMode { get; set; } = "Auth0";
    public string Auth0Authority { get; set; } = "";
    public string Auth0Audience { get; set; } = "https://chatmcp.cuscen.link/mcp";
    public string AllowedSubject { get; set; } = "";
    public string DevelopmentToken { get; set; } = "";
    public string TelegramBotToken { get; set; } = "";
    public string TelegramWebhookSecret { get; set; } = "";
    public long AllowedTelegramUserId { get; set; }
    public string DataDirectory { get; set; } = "data";
    public string[] CallbackAllowedHosts { get; set; } = [];
    public int MaxDeliveryAttempts { get; set; } = 6;
    public int ReplyTimeoutSeconds { get; set; } = 120;
    public int NewChatTimeoutSeconds { get; set; } = 600;
    public int RetentionDays { get; set; } = 7;
    public bool WorkerEnabled { get; set; } = true;
    public bool AuthenticationOnly { get; set; }

    public void Validate(bool development)
    {
        if (!Uri.TryCreate(PublicBaseUrl, UriKind.Absolute, out var publicUri) || publicUri.Scheme != "https"
            || publicUri.AbsolutePath != "/" || !string.IsNullOrEmpty(publicUri.UserInfo)
            || !string.IsNullOrEmpty(publicUri.Query) || !string.IsNullOrEmpty(publicUri.Fragment))
            throw new InvalidOperationException("Bridge:PublicBaseUrl must be an HTTPS origin, without a path.");
        if (AuthenticationMode == "Development")
        {
            if (!development || DevelopmentToken.Length < 32)
                throw new InvalidOperationException("Development authentication requires the Development environment and a token of at least 32 characters. Use scripts/start-local.ps1.");
        }
        else if (AuthenticationMode == "Auth0")
        {
            if (!Uri.TryCreate(Auth0Authority, UriKind.Absolute, out var issuer) || issuer.Scheme != "https"
                || string.IsNullOrWhiteSpace(Auth0Audience) || string.IsNullOrWhiteSpace(AllowedSubject))
                throw new InvalidOperationException("Configure Bridge:Auth0Authority, Auth0Audience and AllowedSubject before starting Auth0 mode. See docs/setup.md.");
            if (!AuthenticationOnly && (AllowedTelegramUserId <= 0 || TelegramBotToken.Length < 10 || TelegramWebhookSecret.Length < 32))
                throw new InvalidOperationException("Configure the Telegram bot token, a webhook secret of at least 32 characters, and the allowed numeric Telegram user ID.");
        }
        else throw new InvalidOperationException("AuthenticationMode must be Auth0 or Development.");
        if (MaxDeliveryAttempts is < 1 or > 20 || ReplyTimeoutSeconds is < 30 or > 3600
            || NewChatTimeoutSeconds is < 30 or > 3600 || RetentionDays is < 1 or > 30)
            throw new InvalidOperationException("Invalid retry, timeout or retention setting.");
        PublicBaseUrl = PublicBaseUrl.TrimEnd('/');
    }
}
