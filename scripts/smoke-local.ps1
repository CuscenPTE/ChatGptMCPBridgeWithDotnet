[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$token = Get-Content -LiteralPath (Join-Path $projectRoot '.local/development-token.txt') -Raw
$headers = @{ Authorization = "Bearer $token"; Accept = 'application/json, text/event-stream'; 'MCP-Protocol-Version' = '2025-03-26' }
function Invoke-LocalRpc([string]$Method, $Parameters) {
    $body = @{ jsonrpc = '2.0'; id = 1; method = $Method; params = $Parameters } | ConvertTo-Json -Depth 10 -Compress
    $response = Invoke-WebRequest -Uri 'http://127.0.0.1:5080/mcp' -Method Post -Headers $headers -ContentType 'application/json' -Body $body
    $responseBody = $response.Content
    if ($response.Headers['Content-Type'] -like '*text/event-stream*') {
        $responseBody = ($responseBody -split "`n" | Where-Object { $_.StartsWith('data: ') } | Select-Object -First 1).Substring(6)
    }
    $rpc = $responseBody | ConvertFrom-Json
    if ($rpc.error) { throw "MCP error: $($rpc.error.code) $($rpc.error.message)" }
    return $rpc.result
}
$health = Invoke-RestMethod -Uri 'http://127.0.0.1:5080/health'
if ($health.status -ne 'ok') { throw 'Health check failed.' }
$initialized = Invoke-LocalRpc 'initialize' @{ protocolVersion = '2025-03-26'; capabilities = @{}; clientInfo = @{ name = 'local-smoke'; version = '1.0' } }
if ($null -eq $initialized.capabilities.events) { throw 'MCP Events capability missing.' }
$tools = Invoke-LocalRpc 'tools/list' @{}
$events = Invoke-LocalRpc 'events/list' @{}
Write-Host "Passed: health, initialization, $($tools.tools.Count) tools, $($events.events.Count) event."
