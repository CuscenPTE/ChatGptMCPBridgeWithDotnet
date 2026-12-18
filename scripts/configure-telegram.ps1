[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$projectRoot = Split-Path -Parent $PSScriptRoot
$configFile = Join-Path $projectRoot 'src/TelegramChatGptBridge/appsettings.Local.json'
$statusFile = Join-Path $projectRoot '.local/telegram-setup.json'
if (-not (Test-Path -LiteralPath $configFile)) { throw 'Configure Auth0 in appsettings.Local.json first.' }

$form = New-Object Windows.Forms.Form
$form.Text = 'Cuscen MCP Bridge - Telegram setup'
$form.Size = New-Object Drawing.Size(590,320)
$form.StartPosition = 'CenterScreen'
$form.FormBorderStyle = 'FixedDialog'
$form.MaximizeBox = $false
$label = New-Object Windows.Forms.Label
$label.Text = "Paste your BotFather token here. It is saved only in local configuration.`r`nThe running bridge remains in authentication-only mode until setup finishes."
$label.Location = New-Object Drawing.Point(20,20)
$label.Size = New-Object Drawing.Size(540,45)
$form.Controls.Add($label)
$tokenLabel = New-Object Windows.Forms.Label
$tokenLabel.Text = 'Telegram bot token'
$tokenLabel.Location = New-Object Drawing.Point(20,75)
$tokenLabel.AutoSize = $true
$form.Controls.Add($tokenLabel)
$tokenBox = New-Object Windows.Forms.TextBox
$tokenBox.Location = New-Object Drawing.Point(20,100)
$tokenBox.Size = New-Object Drawing.Size(530,25)
$tokenBox.UseSystemPasswordChar = $true
$form.Controls.Add($tokenBox)
$idLabel = New-Object Windows.Forms.Label
$idLabel.Text = 'Your numeric Telegram user ID (optional; leave blank to discover next)'
$idLabel.Location = New-Object Drawing.Point(20,140)
$idLabel.AutoSize = $true
$form.Controls.Add($idLabel)
$idBox = New-Object Windows.Forms.TextBox
$idBox.Location = New-Object Drawing.Point(20,165)
$idBox.Size = New-Object Drawing.Size(530,25)
$form.Controls.Add($idBox)
$save = New-Object Windows.Forms.Button
$save.Text = 'Validate and save locally'
$save.Location = New-Object Drawing.Point(300,215)
$save.Size = New-Object Drawing.Size(250,32)
$form.Controls.Add($save)
$form.AcceptButton = $save
$save.Add_Click({
    $botToken = $tokenBox.Text.Trim()
    [long]$telegramUserId = 0
    if ($botToken -notmatch '^\d+:[A-Za-z0-9_-]+$') {
        [void][Windows.Forms.MessageBox]::Show('Enter the complete token from BotFather.','Invalid token'); return
    }
    if ($idBox.Text.Trim() -and (-not [long]::TryParse($idBox.Text.Trim(), [ref]$telegramUserId) -or $telegramUserId -le 0)) {
        [void][Windows.Forms.MessageBox]::Show('The optional user ID must be a positive integer.','Invalid user ID'); return
    }
    $save.Enabled = $false
    $save.Text = 'Validating with Telegram...'
    [Windows.Forms.Application]::DoEvents()
    try {
        $bot = Invoke-RestMethod -Uri "https://api.telegram.org/bot$botToken/getMe" -Method Post -TimeoutSec 20
        $webhook = Invoke-RestMethod -Uri "https://api.telegram.org/bot$botToken/getWebhookInfo" -Method Post -TimeoutSec 20
        if (-not $bot.ok -or -not $bot.result.is_bot -or -not $webhook.ok) { throw 'validation_failed' }
        $config = Get-Content -LiteralPath $configFile -Raw | ConvertFrom-Json
        $expectedWebhook = $config.Bridge.PublicBaseUrl.TrimEnd('/') + '/telegram/webhook'
        if ($webhook.result.url -and $webhook.result.url -ne $expectedWebhook) {
            [void][Windows.Forms.MessageBox]::Show('This bot already has a webhook for another service. Nothing was changed. Use a separate bot or ask to migrate that existing webhook.','Existing bot integration')
            return
        }
        $config.Bridge.TelegramBotToken = $botToken
        if (-not $config.Bridge.TelegramWebhookSecret) {
            $randomBytes = New-Object byte[] 32
            $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
            try { $rng.GetBytes($randomBytes) } finally { $rng.Dispose() }
            $config.Bridge.TelegramWebhookSecret = [BitConverter]::ToString($randomBytes).Replace('-','')
        }
        if ($telegramUserId -gt 0) { $config.Bridge.AllowedTelegramUserId = $telegramUserId }
        $config | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $configFile -Encoding UTF8
        $setupDirectory = Split-Path -Parent $statusFile
        [void][IO.Directory]::CreateDirectory($setupDirectory)
        @{ stage='token_saved'; bot_username=$bot.result.username; user_id_configured=($config.Bridge.AllowedTelegramUserId -gt 0); webhook_already_registered=[bool]$webhook.result.url } |
            ConvertTo-Json | Set-Content -LiteralPath $statusFile -Encoding UTF8
        $tokenBox.Clear()
        [void][Windows.Forms.MessageBox]::Show("Validated @$($bot.result.username) and saved the token locally. Return to Codex and say Done to continue linking and testing.",'Telegram token saved')
        $form.Close()
    } catch {
        # Never display the underlying error: Telegram request URLs contain the token.
        [void][Windows.Forms.MessageBox]::Show('Could not validate or save the bot. Check the token, internet access, and local configuration file. No credential details are displayed.','Setup failed')
    } finally {
        $botToken = $null
        $save.Enabled = $true
        $save.Text = 'Validate and save locally'
    }
})
[void]$form.ShowDialog()
$tokenBox.Clear()
$form.Dispose()
