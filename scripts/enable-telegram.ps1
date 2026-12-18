[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$localFile = Join-Path $projectRoot 'src/TelegramChatGptBridge/appsettings.Local.json'
$runDirectory = Join-Path $projectRoot '.local/auth-test'
$executable = [IO.Path]::GetFullPath((Join-Path $runDirectory 'TelegramChatGptBridge.exe'))
$pidFile = Join-Path $runDirectory 'server.pid'
if (-not (Test-Path -LiteralPath $executable)) { throw 'The self-contained bridge build is missing.' }
$config = Get-Content -LiteralPath $localFile -Raw | ConvertFrom-Json
$settings = $config.Bridge
if ($settings.AuthenticationMode -ne 'Auth0' -or -not $settings.Auth0Authority -or -not $settings.AllowedSubject -or
    $settings.Auth0Audience -ne 'https://chatmcp.cuscen.link/mcp' -or
    $settings.PublicBaseUrl.TrimEnd('/') -ne 'https://chatmcp.cuscen.link' -or
    $settings.AllowedTelegramUserId -le 0 -or -not $settings.TelegramBotToken -or $settings.TelegramWebhookSecret.Length -lt 32) {
    throw 'Complete the verified Auth0 and Telegram settings first. No changes made.'
}
try {
    $webhook = Invoke-RestMethod -Uri ('https://api.telegram.org/bot' + $settings.TelegramBotToken + '/getWebhookInfo') -Method Post -TimeoutSec 20
} catch { throw 'Telegram preflight failed. Credential URL omitted.' }
$expectedWebhook = 'https://chatmcp.cuscen.link/telegram/webhook'
if (-not $webhook.ok -or ($webhook.result.url -and $webhook.result.url -ne $expectedWebhook)) {
    throw 'The bot has another webhook or Telegram rejected preflight. Nothing changed.'
}
$recordedProcess = $null
if (Test-Path -LiteralPath $pidFile) {
    $recordedProcessId = [int](Get-Content -LiteralPath $pidFile -Raw)
    $recordedProcess = Get-Process -Id $recordedProcessId -ErrorAction SilentlyContinue
    if ($recordedProcess -and $recordedProcess.Path -ne $executable) { throw 'Recorded PID belongs to another executable. Nothing changed.' }
}
$portOwners = @(Get-NetTCPConnection -LocalPort 5080 -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique)
if ($portOwners.Count -gt 0 -and (-not $recordedProcess -or @($portOwners | Where-Object { $_ -ne $recordedProcess.Id }).Count -gt 0)) {
    throw 'Port 5080 belongs to an unrecognized process. Nothing changed.'
}
if ($recordedProcess) {
    Stop-Process -Id $recordedProcess.Id
    Wait-Process -Id $recordedProcess.Id -Timeout 15 -ErrorAction SilentlyContinue
}
$settings.AuthenticationOnly = $false
$settings.WorkerEnabled = $true
$config | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $localFile -Encoding UTF8
Copy-Item -LiteralPath $localFile -Destination (Join-Path $runDirectory 'appsettings.Local.json') -Force
$environmentNames = @('ASPNETCORE_ENVIRONMENT','Bridge__AuthenticationMode','Bridge__AuthenticationOnly','Bridge__WorkerEnabled')
$priorValues = @{}
foreach ($environmentName in $environmentNames) { $priorValues[$environmentName] = [Environment]::GetEnvironmentVariable($environmentName, 'Process') }
try {
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    $env:Bridge__AuthenticationMode = 'Auth0'
    $env:Bridge__AuthenticationOnly = 'false'
    $env:Bridge__WorkerEnabled = 'true'
    $bridgeProcess = Start-Process -FilePath $executable -ArgumentList @('--urls','http://127.0.0.1:5080') -WorkingDirectory $runDirectory -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $runDirectory 'server.log') -RedirectStandardError (Join-Path $runDirectory 'server-error.log')
    $bridgeProcess.Id | Set-Content -LiteralPath $pidFile
} finally {
    foreach ($environmentName in $environmentNames) { [Environment]::SetEnvironmentVariable($environmentName, $priorValues[$environmentName], 'Process') }
}
$healthy = $false
for ($attempt = 0; $attempt -lt 15; $attempt++) {
    try {
        $health = Invoke-RestMethod 'http://127.0.0.1:5080/health' -TimeoutSec 2
        if ($health.status -eq 'ok' -and $health.mode -eq 'telegram') { $healthy = $true; break }
    } catch { }
    Start-Sleep -Seconds 1
}
if (-not $healthy) { throw 'The bridge did not start in Telegram mode. Check .local/auth-test/server.log. Webhook was not changed.' }
$publicHealth = Invoke-RestMethod 'https://chatmcp.cuscen.link/health' -TimeoutSec 20
if ($publicHealth.status -ne 'ok' -or $publicHealth.mode -ne 'telegram') { throw 'Public Telegram-mode health check failed. Webhook was not changed.' }
& (Join-Path $PSScriptRoot 'register-telegram-webhook.ps1')
try {
    $registered = Invoke-RestMethod -Uri ('https://api.telegram.org/bot' + $settings.TelegramBotToken + '/getWebhookInfo') -Method Post -TimeoutSec 20
} catch { throw 'Could not verify webhook registration. Credential URL omitted.' }
if (-not $registered.ok -or $registered.result.url -ne $expectedWebhook) { throw 'The expected Telegram webhook could not be verified.' }
Write-Host 'Telegram operations enabled. Auth0 protection remains enabled.'
Write-Host 'Return to Codex to link the private chat and establish ChatGPT event monitoring.'
