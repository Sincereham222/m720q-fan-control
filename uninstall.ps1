#Requires -RunAsAdministrator
# Hands the fan back to BIOS control, then removes the task, files and tray shortcut.
$ErrorActionPreference = 'Continue'
$InstallDir = Join-Path $env:ProgramFiles 'M720qFanControl'
$DataDir = Join-Path $env:ProgramData 'M720qFanControl'
$TaskName = 'M720q Fan Control'
$cfgPath = Join-Path $DataDir 'config.json'

if ((Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue).State -eq 'Running' -and (Test-Path -LiteralPath $cfgPath)) {
    try {
        $c = [IO.File]::ReadAllText($cfgPath) | ConvertFrom-Json; $c.mode = 'auto'
        [IO.File]::WriteAllText($cfgPath, ($c | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding $false))
        Write-Host 'Waiting for the service to return the fan to BIOS control...'
        Start-Sleep 8
        Get-Content (Join-Path $DataDir 'service.log') -Tail 3
    } catch { Write-Warning "Couldn't switch to BIOS mode first: $($_.Exception.Message)" }
}
Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" | Where-Object { $_.CommandLine -like '*M720qFanControl\fan-tray.ps1*' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Get-ChildItem 'C:\Users\*\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\M720q Fan Tray.lnk' -Force -ErrorAction SilentlyContinue | Remove-Item -Force

# delete without following links: unlink reparse points, recurse only into real folders
function Remove-Tree([string]$p) {
    if (-not (Test-Path -LiteralPath $p)) { return }
    $item = Get-Item -LiteralPath $p -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        if ($item.PSIsContainer) { [IO.Directory]::Delete($item.FullName, $false) } else { [IO.File]::Delete($item.FullName) }
        return
    }
    if ($item.PSIsContainer) {
        foreach ($c in Get-ChildItem -LiteralPath $p -Force) { Remove-Tree $c.FullName }
        [IO.Directory]::Delete($item.FullName, $false)
    } else { [IO.File]::Delete($item.FullName) }
}
Remove-Tree $InstallDir
Remove-Tree $DataDir
Write-Host 'Uninstalled.'
