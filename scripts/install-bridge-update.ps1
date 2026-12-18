[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$releaseDirectory = [IO.Path]::GetFullPath((Join-Path $projectRoot '.local/telegram-release'))
$runDirectory = [IO.Path]::GetFullPath((Join-Path $projectRoot '.local/auth-test'))
$executable = Join-Path $runDirectory 'TelegramChatGptBridge.exe'
$pidFile = Join-Path $runDirectory 'server.pid'
if (-not (Test-Path -LiteralPath (Join-Path $releaseDirectory 'TelegramChatGptBridge.dll'))) {
    throw 'The corrected release is missing. Nothing changed.'
}
$runtime = Get-Content -LiteralPath (Join-Path $releaseDirectory 'TelegramChatGptBridge.runtimeconfig.json') -Raw | ConvertFrom-Json
if (@($runtime.runtimeOptions.includedFrameworks | Where-Object { $_.version -ne '10.0.16' }).Count -gt 0 -or
    @($runtime.runtimeOptions.includedFrameworks).Count -ne 2) { throw 'Unexpected self-contained runtime. Nothing changed.' }
$localFile = Join-Path $projectRoot 'src/TelegramChatGptBridge/appsettings.Local.json'
$settings = (Get-Content -LiteralPath $localFile -Raw | ConvertFrom-Json).Bridge
if ($settings.AuthenticationMode -ne 'Auth0' -or $settings.AuthenticationOnly -or -not $settings.WorkerEnabled -or
    $settings.AllowedTelegramUserId -le 0 -or $settings.CallbackAllowedHosts -notcontains 'connectors.api.openai.com') {
    throw 'The prepared Telegram configuration is incomplete. Nothing changed.'
}
$recordedProcess = $null
if (Test-Path -LiteralPath $pidFile) {
    $recordedProcessId = [int](Get-Content -LiteralPath $pidFile -Raw)
    $recordedProcess = Get-Process -Id $recordedProcessId -ErrorAction SilentlyContinue
    if ($recordedProcess -and $recordedProcess.Path -ne $executable) { throw 'Recorded PID belongs to another executable. Nothing changed.' }
}
$portOwners = @(Get-NetTCPConnection -LocalPort 5080 -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique)
if ($portOwners.Count -gt 0 -and (-not $recordedProcess -or @($portOwners | Where-Object { $_ -ne $recordedProcess.Id }).Count -gt 0)) {
    throw 'Port 5080 belongs to another process. Nothing changed.'
}
if ($recordedProcess) {
    Stop-Process -Id $recordedProcess.Id
    Wait-Process -Id $recordedProcess.Id -Timeout 15 -ErrorAction SilentlyContinue
}
# Keep a stopped-process snapshot of the database, WAL and matching DPAPI keys before schema upgrades.
$dataDirectory = Join-Path $runDirectory 'data'
if (Test-Path -LiteralPath $dataDirectory) {
    $backupDirectory = Join-Path $projectRoot ('.local/backups/bridge-' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($backupDirectory)
    Copy-Item -LiteralPath $dataDirectory -Destination (Join-Path $backupDirectory 'data') -Recurse
    Write-Host 'Saved a private database/key backup under .local/backups.'
}
$sourcePrefix = $releaseDirectory.TrimEnd('\') + '\'
$targetPrefix = $runDirectory.TrimEnd('\') + '\'
foreach ($releaseFile in Get-ChildItem -LiteralPath $releaseDirectory -File -Recurse) {
    $relativePath = $releaseFile.FullName.Substring($sourcePrefix.Length)
    if ($relativePath -eq 'appsettings.Local.json' -or $relativePath -match '^(data|keys)[\\/]') { continue }
    $destination = [IO.Path]::GetFullPath((Join-Path $runDirectory $relativePath))
    if (-not $releaseFile.FullName.StartsWith($sourcePrefix, [StringComparison]::OrdinalIgnoreCase) -or
        -not $destination.StartsWith($targetPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Release path escaped its expected directory.' }
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
    Copy-Item -LiteralPath $releaseFile.FullName -Destination $destination -Force
}
# The existing encrypted database and DPAPI key directory remain in place.
& (Join-Path $PSScriptRoot 'enable-telegram.ps1')
Write-Host 'Installed the staged bridge release and preserved the private chat link.'
Write-Host 'Return to Codex to refresh the plugin event catalog and test the configured workflow.'
