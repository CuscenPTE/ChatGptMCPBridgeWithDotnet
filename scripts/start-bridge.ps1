[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$priorEnvironment = $env:ASPNETCORE_ENVIRONMENT
try {
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    & dotnet run --project (Join-Path $projectRoot 'src/TelegramChatGptBridge') --no-launch-profile --configuration Release --urls 'http://127.0.0.1:5080'
    $runExitCode = $LASTEXITCODE
} finally {
    $env:ASPNETCORE_ENVIRONMENT = $priorEnvironment
}
if ($runExitCode -ne 0) { throw "Bridge exited with code $runExitCode. Check docs/setup.md and your local configuration." }
