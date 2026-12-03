#Requires -RunAsAdministrator
$ErrorActionPreference = 'Stop'
$Src = $PSScriptRoot
$InstallDir = Join-Path $env:ProgramFiles 'M720qFanControl'
$DataDir = Join-Path $env:ProgramData 'M720qFanControl'
$TaskName = 'M720q Fan Control'
$IsReparse = { param($p) (Test-Path -LiteralPath $p) -and ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) }

# ---- preconditions ----
$family = (Get-CimInstance Win32_ComputerSystem).SystemFamily
$version = (Get-CimInstance Win32_ComputerSystemProduct).Version
if (-not (($family -match 'ThinkCentre M720q') -or ($version -match 'ThinkCentre M720q'))) {
    throw "This tool only supports the Lenovo ThinkCentre M720q (found '$family' / '$version')."
}
if (-not (Test-Path 'C:\Program Files\PawnIO\PawnIOLib.dll')) { throw 'PawnIO is not installed (https://pawnio.eu/)' }
foreach ($f in 'fan-service.ps1', 'fan-tray.ps1', 'uninstall.ps1', 'LpcIO.bin') { if (-not (Test-Path (Join-Path $Src $f))) { throw "Missing $f next to install.ps1" } }

# ---- stop a running copy (keeps the fan state; the new service picks it up) ----
if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) { Stop-ScheduledTask -TaskName $TaskName; Start-Sleep 2 }

# ---- program files (admin-only, inherited from Program Files) ----
if (& $IsReparse $InstallDir) { throw "$InstallDir is a link/junction; remove it and retry" }
New-Item -ItemType Directory -Force $InstallDir | Out-Null
Copy-Item (Join-Path $Src 'fan-service.ps1'), (Join-Path $Src 'fan-tray.ps1'), (Join-Path $Src 'LpcIO.bin'), (Join-Path $Src 'uninstall.ps1') $InstallDir -Force
New-Item -ItemType Directory -Force (Join-Path $InstallDir 'tmp') | Out-Null

# ---- data folder: recreate with a locked-down ACL ----
# Only SYSTEM/Administrators may create, delete or rename anything in it. Users get read access
# to the folder and write access to the *contents* of config.json only, so they can't plant links
# or redirect the files the SYSTEM service writes.
function Remove-Tree([string]$p) {   # delete without following links
    $item = Get-Item -LiteralPath $p -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        if ($item.PSIsContainer) { [IO.Directory]::Delete($item.FullName, $false) } else { [IO.File]::Delete($item.FullName) }
    } elseif ($item.PSIsContainer) {
        foreach ($c in Get-ChildItem -LiteralPath $p -Force) { Remove-Tree $c.FullName }
        [IO.Directory]::Delete($item.FullName, $false)
    } else { [IO.File]::Delete($item.FullName) }
}
$savedConfig = $null
if (Test-Path -LiteralPath $DataDir) {
    if (& $IsReparse $DataDir) { throw "$DataDir is a link/junction; remove it and retry" }
    $old = Join-Path $DataDir 'config.json'
    if ((Test-Path -LiteralPath $old) -and -not (& $IsReparse $old) -and (Get-Item -LiteralPath $old -Force).Length -le 64KB) {
        $savedConfig = [IO.File]::ReadAllText($old)
        try { [void]($savedConfig | ConvertFrom-Json) } catch { $savedConfig = $null }
    }
} else {
    New-Item -ItemType Directory $DataDir | Out-Null
}
& icacls.exe $DataDir /setowner '*S-1-5-32-544' /Q | Out-Null
& icacls.exe $DataDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Failed to set data folder permissions' }
# now that users can no longer add anything, remove whatever is in there (stale files, planted links)
foreach ($child in Get-ChildItem -LiteralPath $DataDir -Force) { Remove-Tree $child.FullName }

$cfgPath = Join-Path $DataDir 'config.json'
if (-not $savedConfig) {
    $savedConfig = @'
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
'@
}
[IO.File]::WriteAllText($cfgPath, $savedConfig, (New-Object Text.UTF8Encoding $false))
& icacls.exe $cfgPath /grant '*S-1-5-32-545:(R,W)' /Q | Out-Null

# ---- scheduled task ----
$action = New-ScheduledTaskAction -Execute "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$InstallDir\fan-service.ps1`""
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
