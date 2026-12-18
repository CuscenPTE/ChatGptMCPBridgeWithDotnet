[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$pluginDirectory = Join-Path $projectRoot 'plugin/cuscen-mcp-bridge'
$outputDirectory = Join-Path $projectRoot '.local/packages'
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
$manifest = Get-Content -LiteralPath (Join-Path $pluginDirectory 'plugin.json') -Raw | ConvertFrom-Json
$mcp = Get-Content -LiteralPath (Join-Path $pluginDirectory 'mcp.json') -Raw | ConvertFrom-Json
if ($manifest.name -ne 'cuscen-mcp-bridge' -or $manifest.extensions.'com.openai'.interface.shortDescription.Length -gt 30) { throw 'Invalid plugin identity or subtitle.' }
if ($mcp.mcpServers.'cuscen-bridge'.url -ne 'https://chatmcp.cuscen.link/mcp') { throw 'Unexpected MCP endpoint.' }
if ($mcp.mcpServers.'cuscen-bridge'.extensions.'com.openai'.auth.client.tokenEndpointAuthMethod -ne 'none') { throw 'Review OAuth client configuration before packaging.' }
$archivePath = Join-Path $outputDirectory 'cuscen-mcp-bridge.zip'
Compress-Archive -LiteralPath $pluginDirectory -DestinationPath $archivePath -Force
$archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $entries = @($archive.Entries | Where-Object { $_.Name } | ForEach-Object FullName)
    if ($entries.Count -ne 4) { throw 'Unexpected archive contents.' }
    foreach ($entry in $entries) {
        if ($entry -match '(?i)(appsettings|\.env|packages\.lock|bin/|obj/|\.\.\/)') { throw 'Disallowed file in archive.' }
    }
} finally { $archive.Dispose() }
Write-Host "Prepared private plugin archive: $archivePath"
Write-Host 'This does not upload the plugin, deploy the server, or complete OAuth login.'
