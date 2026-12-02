#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$Src = $PSScriptRoot
$InstallDir = Join-Path $env:ProgramFiles 'M720qFanControl'
$DataDir = Join-Path $env:ProgramData 'M720qFanControl'
$TaskName = 'M720q Fan Control'

if (-not (Test-Path 'C:\Program Files\PawnIO\PawnIOLib.dll')) { throw 'PawnIO is not installed' }

# stop a running copy first (it returns the fan to BIOS on its next tick if mode=auto; here we just replace it)
if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) { Stop-ScheduledTask -TaskName $TaskName; Start-Sleep 2 }

New-Item -ItemType Directory -Force $InstallDir, $DataDir | Out-Null
Copy-Item (Join-Path $Src 'fan-service.ps1'), (Join-Path $Src 'fan-tray.ps1'), (Join-Path $Src 'LpcIO.bin'), (Join-Path $Src 'uninstall.ps1') $InstallDir -Force

# data folder: users may edit config (service treats it as validated data only)
& icacls.exe $DataDir /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null

$cfgPath = Join-Path $DataDir 'config.json'
if (-not (Test-Path $cfgPath)) {
    @'
{
  "mode": "curve",
  "profile": "balanced",
  "fixedPercent": 50,
  "minPercent": 25,
  "emergencyTemp": 90,
  "pollSeconds": 2,
  "profiles": {
    "silent":      [[50, 25], [65, 32], [75, 50], [85, 80], [92, 100]],
    "balanced":    [[45, 28], [60, 38], [70, 55], [80, 75], [88, 100]],
    "performance": [[40, 40], [55, 55], [65, 70], [75, 90], [82, 100]]
  }
}
'@ | Set-Content -Path $cfgPath -Encoding utf8
}

$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$InstallDir\fan-service.ps1`""
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew -StartWhenAvailable
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName $TaskName
Start-Sleep 6
Get-ScheduledTask -TaskName $TaskName | Select-Object TaskName, State | Format-Table | Out-String | Write-Host
if (Test-Path (Join-Path $DataDir 'status.json')) { Get-Content (Join-Path $DataDir 'status.json') | Write-Host }
if (Test-Path (Join-Path $DataDir 'service.log')) { Get-Content (Join-Path $DataDir 'service.log') -Tail 10 | Write-Host }
