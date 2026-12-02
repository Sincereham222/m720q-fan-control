#Requires -RunAsAdministrator
# Hands the fan back to BIOS control, then removes the task, files and tray shortcut.
$ErrorActionPreference = 'Continue'
$InstallDir = Join-Path $env:ProgramFiles 'M720qFanControl'
$DataDir = Join-Path $env:ProgramData 'M720qFanControl'
$TaskName = 'M720q Fan Control'
$cfgPath = Join-Path $DataDir 'config.json'

if ((Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue).State -eq 'Running' -and (Test-Path $cfgPath)) {
    $c = Get-Content $cfgPath -Raw | ConvertFrom-Json; $c.mode = 'auto'
    $c | ConvertTo-Json -Depth 6 | Set-Content $cfgPath -Encoding utf8
    Write-Host 'Waiting for the service to return the fan to BIOS control...'
    Start-Sleep 8
    Get-Content (Join-Path $DataDir 'service.log') -Tail 3
}
Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
Get-Process powershell -ErrorAction SilentlyContinue | Where-Object { $_.CommandLine -like '*fan-tray.ps1*' } | Stop-Process -Force
Get-ChildItem 'C:\Users\*\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\M720q Fan Tray.lnk' -ErrorAction SilentlyContinue | Remove-Item -Force
Remove-Item $InstallDir, $DataDir -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'Uninstalled.'
