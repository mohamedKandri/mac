# Connects Claude Code to the MacShell island: copies the hook script to %LOCALAPPDATA%\MacShell\claude and adds it to
# your Claude Code user settings (~\.claude\settings.json). Safe to run twice. A backup of the settings file is kept
# next to it as settings.json.bak-macshell. New Claude Code sessions pick it up.
#   .\tools\install-claude-hook.ps1              install or update
#   .\tools\install-claude-hook.ps1 -Uninstall   remove the hooks and the script (status files too)
param([switch]$Uninstall)
$ErrorActionPreference = 'Stop'

$settingsPath = Join-Path $env:USERPROFILE '.claude\settings.json'
$dir = Join-Path $env:LOCALAPPDATA 'MacShell\claude'
$events = 'UserPromptSubmit', 'PreToolUse', 'Stop', 'StopFailure', 'SessionEnd'
$marker = 'MacShell\claude\claude-status-hook.ps1'
$command = '& "$env:LOCALAPPDATA\MacShell\claude\claude-status-hook.ps1"'

$settings = if (Test-Path $settingsPath) { Get-Content $settingsPath -Raw -Encoding UTF8 | ConvertFrom-Json } else { [pscustomobject]@{} }
if (Test-Path $settingsPath) { Copy-Item $settingsPath "$settingsPath.bak-macshell" -Force }
if (-not $settings.PSObject.Properties['hooks']) { $settings | Add-Member hooks ([pscustomobject]@{}) }

foreach ($event in $events) {
    # This event's hook groups, without any earlier copy of ours.
    $groups = @()
    if ($settings.hooks.PSObject.Properties[$event]) {
        $groups = @($settings.hooks.$event | Where-Object { -not (@($_.hooks) | Where-Object { $_.command -like "*$marker*" }) })
    }
    if (-not $Uninstall) {
        $groups += [pscustomobject]@{ hooks = @([pscustomobject]@{ type = 'command'; shell = 'powershell'; async = $true; command = $command }) }
    }
    if ($settings.hooks.PSObject.Properties[$event]) { $settings.hooks.PSObject.Properties.Remove($event) }
    if ($groups.Count -gt 0) { $settings.hooks | Add-Member $event $groups }
}
if (@($settings.hooks.PSObject.Properties).Count -eq 0) { $settings.PSObject.Properties.Remove('hooks') }

if ($Uninstall) {
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
}
else {
    [IO.Directory]::CreateDirectory($dir) | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'claude-status-hook.ps1') $dir -Force
}
[IO.Directory]::CreateDirectory((Split-Path $settingsPath)) | Out-Null
[IO.File]::WriteAllText($settingsPath, (ConvertTo-Json -InputObject $settings -Depth 32), (New-Object Text.UTF8Encoding($false)))
Write-Host $(if ($Uninstall) { 'Removed the MacShell hooks.' } else { 'Installed. Start a new Claude Code session to see it on the island.' })
