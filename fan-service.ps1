#Requires -RunAsAdministrator
<#
  M720q fan controller service (NCT6686D, fan channel 1: mode bit 0x02 in 0x0A00, duty 0x0A29).
  Runs as SYSTEM via scheduled task. Reads C:\ProgramData\M720qFanControl\config.json,
  writes status.json there. Returns the fan to BIOS control in mode "auto" and on normal exit.

  Handshake (from btyufe/nec8mon, verified on this machine 2026-12-02):
    0x0A01 <- 0x80, wait CF8 ready; 0x0A00 |= 0x02; 0x0A29 <- duty; 0x0A01 <- 0x00 (lock manual)
    release: 0x0A01 <- 0x80; clear bit; 0x0A29 <- original; 0x0A01 <- 0x40 (hand back to BIOS)
#>
$ErrorActionPreference = 'Stop'
$InstallDir = $PSScriptRoot
$DataDir = Join-Path $env:ProgramData 'M720qFanControl'
$ConfigPath = Join-Path $DataDir 'config.json'
$StatusPath = Join-Path $DataDir 'status.json'
$LogPath = Join-Path $DataDir 'service.log'

function Write-Log([string]$m) {
    try {
        if ((Test-Path $LogPath) -and (Get-Item $LogPath).Length -gt 1MB) { Move-Item $LogPath "$LogPath.old" -Force }
        Add-Content -Path $LogPath -Value ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $m) -Encoding utf8
    } catch {}
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class PawnIO {
    const string L = @"C:\Program Files\PawnIO\PawnIOLib.dll";
    [DllImport(L)] public static extern int pawnio_open(out IntPtr h);
    [DllImport(L)] public static extern int pawnio_load(IntPtr h, byte[] blob, ulong size);
    [DllImport(L)] public static extern int pawnio_execute(IntPtr h, [MarshalAs(UnmanagedType.LPStr)] string name,
        ulong[] input, ulong inSize, ulong[] output, ulong outSize, out ulong retSize);
    [DllImport(L)] public static extern int pawnio_close(IntPtr h);
}
'@
function Assert-HR([int]$hr, [string]$what) { if ($hr -lt 0) { throw ('{0} failed: HRESULT 0x{1:X8}' -f $what, $hr) } }
function Invoke-Io([string]$fn, [uint64[]]$in, [int]$outN) {
    $out = New-Object uint64[] ([Math]::Max($outN, 1)); [uint64]$rs = 0
    Assert-HR ([PawnIO]::pawnio_execute($script:lpc, $fn, $in, [uint64]$in.Length, $out, [uint64]$outN, [ref]$rs)) $fn
    return $out[0]
}

$mutex = New-Object System.Threading.Mutex($false, 'Global\Access_ISABUS.HTP.Method')
function Lock { if (-not $mutex.WaitOne(2000)) { throw 'ISA bus mutex busy' } }
function Unlock { $mutex.ReleaseMutex() }

# ---------- low level ----------
function Initialize-Chip {
    $script:lpc = [IntPtr]::Zero
    Assert-HR ([PawnIO]::pawnio_open([ref]$script:lpc)) 'pawnio_open'
    $b = [IO.File]::ReadAllBytes((Join-Path $InstallDir 'LpcIO.bin'))
    Assert-HR ([PawnIO]::pawnio_load($script:lpc, $b, [uint64]$b.Length)) 'pawnio_load'
    Lock
    try {
        [void](Invoke-Io 'ioctl_select_slot' @(0) 0)
        [void](Invoke-Io 'ioctl_pio_outb' @(0x2E, 0x87) 0); [void](Invoke-Io 'ioctl_pio_outb' @(0x2E, 0x87) 0)
        try {
            $sio = { param($r) [int](Invoke-Io 'ioctl_superio_inb' @($r) 1) -band 0xFF }
            $id = ((& $sio 0x20) -shl 8) -bor (& $sio 0x21)
            if (($id -band 0xFFF0) -ne 0xD440) { throw ('Not an NCT6686D (ID 0x{0:X4})' -f $id) }
            $ldn0 = & $sio 0x07
            [void](Invoke-Io 'ioctl_superio_outb' @(0x07, 0x0B) 0)
            $script:base = ((& $sio 0x60) -shl 8) -bor (& $sio 0x61)
            [void](Invoke-Io 'ioctl_find_bars' @() 0)
            [void](Invoke-Io 'ioctl_superio_outb' @(0x07, $ldn0) 0)
        } finally { [void](Invoke-Io 'ioctl_pio_outb' @(0x2E, 0xAA) 0) }
        if ($script:base -lt 0x100 -or $script:base -ge 0xFFF0) { throw ('Bad HWM base 0x{0:X4}' -f $script:base) }
        Clear-Addr
    } finally { Unlock }
    Write-Log ('Chip NCT6686D ID 0x{0:X4}, HWM base 0x{1:X4}' -f $id, $script:base)
}
function Clear-Addr { [void](Invoke-Io 'ioctl_pio_outb' @(($script:base + 4), 0xFF) 0) }
function Wait-Idle {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ((([int](Invoke-Io 'ioctl_pio_inb' @(($script:base + 4)) 1)) -band 0xFF) -ne 0xFF) {
        if ($sw.ElapsedMilliseconds -gt 500) { Clear-Addr; throw 'EC window busy' }
    }
}
function Set-Addr([int]$a) {
    Wait-Idle
    [void](Invoke-Io 'ioctl_pio_outb' @(($script:base + 4), ($a -shr 8)) 0)
    [void](Invoke-Io 'ioctl_pio_outb' @(($script:base + 5), ($a -band 0xFF)) 0)
}
function Read-Ec([int]$a) { Set-Addr $a; try { [int](Invoke-Io 'ioctl_pio_inb' @(($script:base + 6)) 1) -band 0xFF } finally { Clear-Addr } }
function Write-Ec([int]$a, [int]$v) { Set-Addr $a; try { [void](Invoke-Io 'ioctl_pio_outb' @(($script:base + 6), ($v -band 0xFF)) 0) } finally { Clear-Addr } }
function Open-Config {
    Write-Ec 0xA01 0x80
    $sw = [Diagnostics.Stopwatch]::StartNew()
    do { Start-Sleep -Milliseconds 5; $st = Read-Ec 0xCF8 } while ($sw.ElapsedMilliseconds -lt 1000 -and -not ((($st -band 0x08) -ne 0) -and (($st -band 0x10) -eq 0)))
    Start-Sleep -Milliseconds 50
}
function Read-Temp([int]$a) { $t = Read-Ec $a; if ($t -gt 127) { $t -= 256 }; $t + 0.5 * (((Read-Ec ($a + 1)) -shr 7) -band 1) }

function Get-Sensors {
    Lock; try {
        [pscustomobject]@{
            cpu     = Read-Temp 0x100
            cpuHot  = Read-Temp 0x110
            ambient = Read-Temp 0x106
            rpm     = ((Read-Ec 0x142) -shl 8) -bor (Read-Ec 0x143)
            dutyRaw = Read-Ec 0x161
            mode    = Read-Ec 0xA00
        }
    } finally { Unlock }
}
function Set-ManualDuty([int]$raw) {
    Lock; try {
        Open-Config
        Write-Ec 0xA00 ((Read-Ec 0xA00) -bor 0x02)
        Write-Ec 0xA29 $raw
        Write-Ec 0xA01 0x00
        Start-Sleep -Milliseconds 50
    } finally { Unlock }
}
function Restore-Bios {
    Lock; try {
        Open-Config
        Write-Ec 0xA00 ((Read-Ec 0xA00) -band (-bnot 0x02))
        Write-Ec 0xA29 $script:origCmd
        Write-Ec 0xA01 0x40
        Start-Sleep -Milliseconds 50
    } finally { Unlock }
}

# ---------- config ----------
$DefaultConfig = [ordered]@{
    mode          = 'curve'         # auto | curve | fixed
    profile       = 'balanced'
    fixedPercent  = 50
    minPercent    = 25
    emergencyTemp = 90
    pollSeconds   = 2
    profiles      = [ordered]@{
        silent      = @(@(50, 25), @(65, 32), @(75, 50), @(85, 80), @(92, 100))
        balanced    = @(@(45, 28), @(60, 38), @(70, 55), @(80, 75), @(88, 100))
        performance = @(@(40, 40), @(55, 55), @(65, 70), @(75, 90), @(82, 100))
    }
}
function Read-Config {
    $c = Get-Content $ConfigPath -Raw | ConvertFrom-Json
    $mode = [string]$c.mode
    if ($mode -notin 'auto', 'curve', 'fixed') { throw "bad mode '$mode'" }
    $cfg = [ordered]@{
        mode          = $mode
        profile       = [string]$c.profile
        fixedPercent  = [Math]::Min(100, [Math]::Max(0, [double]$c.fixedPercent))
        minPercent    = [Math]::Min(60, [Math]::Max(20, [double]$c.minPercent))
        emergencyTemp = [Math]::Min(98, [Math]::Max(60, [double]$c.emergencyTemp))
        pollSeconds   = [Math]::Min(10, [Math]::Max(1, [double]$c.pollSeconds))
        curve         = $null
    }
    if ($mode -eq 'curve') {
        $pts = $c.profiles.($cfg.profile)
        if (-not $pts) { throw "profile '$($cfg.profile)' not found" }
        $curve = @(foreach ($p in $pts) { , @([double]$p[0], [Math]::Min(100, [Math]::Max(0, [double]$p[1]))) }) | Sort-Object { $_[0] }
        if ($curve.Count -lt 2) { throw 'curve needs at least 2 points' }
        $cfg.curve = $curve
    }
    $cfg
}
function Get-CurvePercent($curve, [double]$t) {
    if ($t -le $curve[0][0]) { return $curve[0][1] }
    for ($i = 1; $i -lt $curve.Count; $i++) {
        if ($t -le $curve[$i][0]) {
            $a = $curve[$i - 1]; $b = $curve[$i]
            return $a[1] + ($b[1] - $a[1]) * ($t - $a[0]) / ($b[0] - $a[0])
        }
    }
    return $curve[-1][1]
}
function Write-JsonAtomic($obj, [string]$path) {
    $tmp = "$path.tmp"
    $obj | ConvertTo-Json -Depth 6 | Set-Content -Path $tmp -Encoding utf8
    Move-Item -Path $tmp -Destination $path -Force
}

# ---------- main ----------
New-Item -ItemType Directory -Force $DataDir | Out-Null
if (-not (Test-Path $ConfigPath)) { Write-JsonAtomic $DefaultConfig $ConfigPath }

$script:origCmd = 0xB2
$owned = $false
try {
    Initialize-Chip
    Lock; try { $m = Read-Ec 0xA00; $c = Read-Ec 0xA29 } finally { Unlock }
    if (($m -band 0x02) -eq 0) { $script:origCmd = $c }   # only trust A29 as "BIOS value" when not already manual
    Write-Log ('Start: 0xA00=0x{0:X2} 0xA29=0x{1:X2}' -f $m, $c)

    $cfg = $null; $cfgStamp = [datetime]::MinValue
    $tempUsed = $null; $emergency = $false; $lastRaw = -1; $fails = 0; $note = ''
    while ($true) {
        # reload config when it changes
        try {
            $stamp = (Get-Item $ConfigPath).LastWriteTimeUtc
            if ($stamp -ne $cfgStamp) {
                $cfg = Read-Config; $cfgStamp = $stamp; $lastRaw = -1; $note = ''
                Write-Log "Config: mode=$($cfg.mode) profile=$($cfg.profile) fixed=$($cfg.fixedPercent)"
            }
        } catch {
            $msg = "config error (keeping previous settings): $($_.Exception.Message)"
            if (-not $cfg) { $cfg = @{ mode = 'auto'; profile = ''; fixedPercent = 50; pollSeconds = 2; emergencyTemp = 90; minPercent = 25 } }
            if ($stamp) { $cfgStamp = $stamp }
            if ($msg -ne $note) { Write-Log $msg }
            $note = $msg
        }

        try {
            $s = Get-Sensors
            if ($s.cpu -lt 5 -or $s.cpu -gt 120) { throw "implausible CPU temp $($s.cpu)" }
            $fails = 0
        } catch {
            $fails++; Write-Log "sensor read failed ($fails): $($_.Exception.Message)"
            if ($fails -ge 3) { throw }
            Start-Sleep 1; continue
        }

        # temperature used for the curve: rises immediately, falls at most 1 C per tick
        if ($null -eq $tempUsed -or $s.cpu -ge $tempUsed) { $tempUsed = $s.cpu } else { $tempUsed = [Math]::Max($s.cpu, $tempUsed - 1) }
        if ($s.cpu -ge $cfg.emergencyTemp) { if (-not $emergency) { Write-Log "EMERGENCY: CPU $($s.cpu) C" }; $emergency = $true }
        elseif ($s.cpu -lt $cfg.emergencyTemp - 5) { $emergency = $false }

        $target = $null
        if ($emergency) { $target = 100 }
        elseif ($cfg.mode -eq 'fixed') { $target = $cfg.fixedPercent }
        elseif ($cfg.mode -eq 'curve') { $target = Get-CurvePercent $cfg.curve $tempUsed }

        if ($null -eq $target) {
            if ($owned -or ($s.mode -band 0x02)) { Restore-Bios; $owned = $false; $lastRaw = -1; Write-Log 'Returned fan to BIOS control' }
        } else {
            $target = [Math]::Max($cfg.minPercent, [Math]::Min(100, $target))
            $raw = [int][Math]::Round($target * 2.55)
            $drift = (($s.mode -band 0x02) -eq 0) -or ([Math]::Abs($s.dutyRaw - $raw) -gt 3 -and $lastRaw -eq $raw)
            if ($raw -ne $lastRaw -or $drift) {
                if ($drift -and $owned) { Write-Log ('Re-applying (mode=0x{0:X2} duty={1} want {2})' -f $s.mode, $s.dutyRaw, $raw) }
                # avoid tiny writes: only change when >= 2 raw steps or forced
                if ($drift -or $lastRaw -lt 0 -or [Math]::Abs($raw - $lastRaw) -ge 2 -or $emergency) {
                    Set-ManualDuty $raw; $owned = $true; $lastRaw = $raw
                }
            }
        }

        try {
            Write-JsonAtomic ([ordered]@{
                time = (Get-Date).ToString('o'); cpu = $s.cpu; cpuHot = $s.cpuHot; ambient = $s.ambient
                rpm = $s.rpm; dutyPercent = [Math]::Round($s.dutyRaw / 2.55); control = $(if ($owned) { 'manual' } else { 'bios' })
                mode = $cfg.mode; profile = $cfg.profile; targetPercent = $(if ($null -ne $target) { [Math]::Round($target) } else { $null })
                emergency = $emergency; note = $note
            }) $StatusPath
        } catch {}

        Start-Sleep -Milliseconds ([int]($cfg.pollSeconds * 1000))
    }
}
catch {
    Write-Log "FATAL: $($_.Exception.Message)"
    throw
}
finally {
    if ($owned -and $script:base) { try { Restore-Bios; Write-Log 'Exit: returned fan to BIOS control' } catch { Write-Log "Exit restore failed: $($_.Exception.Message)" } }
    if ($script:lpc -and $script:lpc -ne [IntPtr]::Zero) { [void][PawnIO]::pawnio_close($script:lpc) }
    $mutex.Dispose()
}
