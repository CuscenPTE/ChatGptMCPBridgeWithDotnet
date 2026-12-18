[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$authTestDirectory = Join-Path $projectRoot '.local/auth-test'
$pidFile = Join-Path $authTestDirectory 'server.pid'
if (-not (Test-Path -LiteralPath $pidFile)) { Write-Host 'No authentication-test process record exists.'; return }
$authTestProcessId = [int](Get-Content -LiteralPath $pidFile -Raw)
$authTestProcess = Get-Process -Id $authTestProcessId -ErrorAction SilentlyContinue
if (-not $authTestProcess) { Write-Host 'The recorded authentication-test process has already stopped.'; return }
$expectedExecutable = [IO.Path]::GetFullPath((Join-Path $authTestDirectory 'TelegramChatGptBridge.exe'))
if ($authTestProcess.Path -ne $expectedExecutable) { throw 'The recorded process ID belongs to another executable; nothing was stopped.' }
Stop-Process -Id $authTestProcessId
Write-Host 'Stopped the local authentication-test bridge.'
