[CmdletBinding()]
param([string]$PublicBaseUrl = 'https://chatmcp.cuscen.link')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$localFile = Join-Path $projectRoot 'src/TelegramChatGptBridge/appsettings.Local.json'
$localSettings = if (Test-Path -LiteralPath $localFile) { (Get-Content -LiteralPath $localFile -Raw | ConvertFrom-Json).Bridge } else { $null }
$botToken = if ($env:Bridge__TelegramBotToken) { $env:Bridge__TelegramBotToken } else { $localSettings.TelegramBotToken }
$webhookSecret = if ($env:Bridge__TelegramWebhookSecret) { $env:Bridge__TelegramWebhookSecret } else { $localSettings.TelegramWebhookSecret }
if (-not $botToken -or $webhookSecret.Length -lt 32) { throw 'Configure TelegramBotToken and TelegramWebhookSecret first. See docs/setup.md.' }
$origin = [Uri]$PublicBaseUrl
if ($origin.Scheme -ne 'https' -or $origin.AbsolutePath -ne '/' -or $origin.Query -or $origin.Fragment -or $origin.UserInfo) { throw 'PublicBaseUrl must be an HTTPS origin.' }
$callbackUrl = $PublicBaseUrl.TrimEnd('/') + '/telegram/webhook'
$body = @{ url = $callbackUrl; secret_token = $webhookSecret; allowed_updates = @('message'); max_connections = 1 } | ConvertTo-Json -Compress
try {
    $result = Invoke-RestMethod -Uri "https://api.telegram.org/bot$botToken/setWebhook" -Method Post -ContentType 'application/json' -Body $body
} catch {
    throw 'Telegram webhook registration failed. Check the bot token, HTTPS tunnel and Telegram connectivity. The token URL is intentionally omitted.'
}
if (-not $result.ok) { throw 'Telegram did not accept webhook registration.' }
Write-Host "Registered Telegram webhook: $callbackUrl"
