[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$localDirectory = Join-Path $projectRoot '.local'
New-Item -ItemType Directory -Path $localDirectory -Force | Out-Null
$token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$webhookSecret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
Set-Content -LiteralPath (Join-Path $localDirectory 'development-token.txt') -Value $token -NoNewline
Set-Content -LiteralPath (Join-Path $localDirectory 'development-webhook-secret.txt') -Value $webhookSecret -NoNewline
$localSettings = @{
    ASPNETCORE_ENVIRONMENT = 'Development'
    Bridge__AuthenticationMode = 'Development'
    Bridge__DevelopmentToken = $token
    Bridge__TelegramWebhookSecret = $webhookSecret
    Bridge__AllowedTelegramUserId = '42'
    Bridge__TelegramBotToken = '123:local-only'
    Bridge__DataDirectory = (Join-Path $localDirectory 'development-data')
    Bridge__WorkerEnabled = 'false'
}
$previousValues = @{}
try {
    foreach ($entry in $localSettings.GetEnumerator()) {
        $previousValues[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key, 'Process')
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value, 'Process')
    }
    Write-Host 'Local development: http://127.0.0.1:5080 (public hostname authentication is blocked).'
    Write-Host 'No external deliveries: worker is disabled and the bot token is a placeholder.'
    Write-Host "Local tokens are stored in $localDirectory. Run scripts/smoke-local.ps1 in a second terminal."
    & dotnet run --project (Join-Path $projectRoot 'src/TelegramChatGptBridge') --no-launch-profile --urls 'http://127.0.0.1:5080'
    $runExitCode = $LASTEXITCODE
} finally {
    foreach ($entry in $localSettings.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $previousValues[$entry.Key], 'Process')
    }
}
if ($runExitCode -ne 0) { throw "Bridge exited with code $runExitCode." }
