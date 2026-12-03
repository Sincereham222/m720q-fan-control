#Requires -RunAsAdministrator
<#
  M720q fan controller service (NCT6686D, fan channel 1: mode bit 0x02 in 0x0A00, duty 0x0A29).
  Runs as SYSTEM via scheduled task. Reads C:\ProgramData\M720qFanControl\config.json,
  writes status.json and service.log there. Returns the fan to BIOS control in mode "auto",
  on exit, on repeated sensor errors and when the fan stalls.

  Security notes:
  - The data folder is admin/SYSTEM-writable only (set by install.ps1); users may only write
    the contents of config.json, which is parsed as data and validated here.
  - TEMP/TMP point at an admin-only folder so Add-Type never compiles in a user-writable place.

  Handshake (from btyufe/nec8mon, verified on an M720q):
    0x0A01 <- 0x80, wait CF8 ready; 0x0A00 |= 0x02; 0x0A29 <- duty; 0x0A01 <- 0x00 (lock manual)
    release: 0x0A01 <- 0x80; clear bit; 0x0A29 <- original; 0x0A01 <- 0x40 (hand back to BIOS)
#>
$ErrorActionPreference = 'Stop'
$InstallDir = $PSScriptRoot
$DataDir = Join-Path $env:ProgramData 'M720qFanControl'
$ConfigPath = Join-Path $DataDir 'config.json'
$StatusPath = Join-Path $DataDir 'status.json'
$LogPath = Join-Path $DataDir 'service.log'
$MaxConfigBytes = 64KB

function Write-Log([string]$m) {
    try {
        if ((Test-Path -LiteralPath $LogPath) -and (Get-Item -LiteralPath $LogPath).Length -gt 1MB) { Move-Item -LiteralPath $LogPath "$LogPath.old" -Force }
        Add-Content -LiteralPath $LogPath -Value ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $m) -Encoding utf8
    } catch {}
}

# ---------- environment checks (no hardware access before these pass) ----------
function Test-NotReparse([string]$p) {
    if (Test-Path -LiteralPath $p) {
        if ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "$p is a link/junction; refusing to run" }
    }
}
Test-NotReparse $DataDir
$tmpDir = Join-Path $InstallDir 'tmp'
New-Item -ItemType Directory -Force $tmpDir | Out-Null
Test-NotReparse $tmpDir
$env:TEMP = $tmpDir; $env:TMP = $tmpDir

$family = (Get-CimInstance Win32_ComputerSystem).SystemFamily
$version = (Get-CimInstance Win32_ComputerSystemProduct).Version
if (-not (($family -match 'ThinkCentre M720q') -or ($version -match 'ThinkCentre M720q'))) {
    Write-Log "Unsupported system ('$family' / '$version'); this service only supports the ThinkCentre M720q. Exiting without touching hardware."
    exit 0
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
$script:locked = $false
function Lock {
    try { $ok = $mutex.WaitOne(2000) } catch [System.Threading.AbandonedMutexException] { $ok = $true }
    if (-not $ok) { throw 'ISA bus mutex busy' }
    $script:locked = $true
}
function Unlock { if ($script:locked) { $script:locked = $false; $mutex.ReleaseMutex() } }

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
function Restore-Bios([switch]$Force) {
    # -Force: if the bus mutex can't be had (e.g. another process holds it), restore anyway;
    # leaving the fan in manual mode is the worse outcome.
    $got = $true
    try { Lock } catch { if (-not $Force) { throw }; $got = $false; Write-Log 'Restore: mutex unavailable, restoring without it' }
    try {
        Open-Config
        Write-Ec 0xA00 ((Read-Ec 0xA00) -band (-bnot 0x02))
        Write-Ec 0xA29 $script:origCmd
        Write-Ec 0xA01 0x40
        Start-Sleep -Milliseconds 50
    } finally { if ($got) { Unlock } }
}

# ---------- config (untrusted: users can edit config.json) ----------
function ConvertTo-Finite($v, [string]$name) {
    $d = 0.0
    if ($null -eq $v -or -not [double]::TryParse([string]$v, [Globalization.NumberStyles]::Float, [Globalization.CultureInfo]::InvariantCulture, [ref]$d) -or [double]::IsNaN($d) -or [double]::IsInfinity($d)) {
        throw "$name is not a number"
    }
    $d
}
function Limit([double]$v, [double]$lo, [double]$hi) { [Math]::Min($hi, [Math]::Max($lo, $v)) }
function Read-Config {
    $fi = Get-Item -LiteralPath $ConfigPath -Force
    if ($fi.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'config.json is a link' }
    if ($fi.Length -gt $MaxConfigBytes) { throw 'config.json is too large' }
    $c = [IO.File]::ReadAllText($fi.FullName) | ConvertFrom-Json
    $mode = [string]$c.mode
    if ($mode -notin 'auto', 'curve', 'fixed') { throw 'mode must be auto, curve or fixed' }
    $cfg = [ordered]@{
        mode          = $mode
        profile       = ''
        fixedPercent  = Limit (ConvertTo-Finite $c.fixedPercent 'fixedPercent') 0 100
        minPercent    = Limit (ConvertTo-Finite $c.minPercent 'minPercent') 20 60
        emergencyTemp = Limit (ConvertTo-Finite $c.emergencyTemp 'emergencyTemp') 60 95
        pollSeconds   = Limit (ConvertTo-Finite $c.pollSeconds 'pollSeconds') 1 10
        curve         = $null
    }
    if ($mode -eq 'curve') {
        $name = [string]$c.profile
        if ($name -notmatch '^[A-Za-z0-9_-]{1,32}$') { throw 'profile name must be 1-32 letters, digits, _ or -' }
        $prop = $c.profiles.PSObject.Properties | Where-Object { $_.MemberType -eq 'NoteProperty' -and $_.Name -eq $name }
        if (-not $prop) { throw "profile '$name' not found" }
        $pts = @($prop.Value)
        if ($pts.Count -lt 2 -or $pts.Count -gt 16) { throw 'curve needs 2-16 points' }
        $curve = New-Object System.Collections.Generic.List[double[]]
        foreach ($p in $pts) {
            $pp = @($p)
            if ($pp.Count -ne 2) { throw 'each curve point must be [tempC, percent]' }
            $curve.Add([double[]]@((Limit (ConvertTo-Finite $pp[0] 'curve temp') 0 110), (Limit (ConvertTo-Finite $pp[1] 'curve percent') 0 100)))
        }
        $cfg.profile = $name
        $cfg.curve = @($curve | Sort-Object { $_[0] })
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
function Write-Status($obj) {
    $tmp = "$StatusPath.tmp"
    $obj | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $tmp -Encoding utf8
    Move-Item -LiteralPath $tmp -Destination $StatusPath -Force
}

# ---------- main ----------
$script:origCmd = 0xB2
$owned = $false
$exitCode = 0
try {
    if (-not (Test-Path -LiteralPath $ConfigPath)) { throw "Missing $ConfigPath (run install.ps1)" }
    Initialize-Chip
    Lock; try { $m = Read-Ec 0xA00; $c = Read-Ec 0xA29 } finally { Unlock }
    if (($m -band 0x02) -eq 0) { $script:origCmd = $c }   # only trust A29 as "BIOS value" when not already manual
    Write-Log ('Start: 0xA00=0x{0:X2} 0xA29=0x{1:X2}' -f $m, $c)

    $cfg = $null; $cfgStamp = [datetime]::MinValue
    $tempUsed = $null; $emergency = $false; $lastRaw = -1; $fails = 0; $note = ''
    $stallTicks = 0; $stalled = $false
    while ($true) {
        # reload config when it changes; on error keep the previous settings and retry next tick
        try {
            $stamp = (Get-Item -LiteralPath $ConfigPath -Force).LastWriteTimeUtc
            if ($stamp -ne $cfgStamp) {
                $cfg = Read-Config; $cfgStamp = $stamp; $lastRaw = -1; $note = ''; $stalled = $false; $stallTicks = 0
                Write-Log "Config: mode=$($cfg.mode) profile=$($cfg.profile) fixed=$($cfg.fixedPercent)"
            }
        } catch {
            $msg = "config error (keeping previous settings): $($_.Exception.Message)"
            if (-not $cfg) { $cfg = @{ mode = 'auto'; profile = ''; fixedPercent = 50; pollSeconds = 2; emergencyTemp = 90; minPercent = 25; curve = $null } }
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

        # stall guard: fan reports 0 RPM for ~10 s while we drive it -> give control back to BIOS
        if ($owned -and $s.rpm -eq 0) { $stallTicks++ } else { $stallTicks = 0 }
        if ($stallTicks -ge [Math]::Ceiling(10 / $cfg.pollSeconds) -and -not $stalled) {
            $stalled = $true
            Write-Log 'Fan reports 0 RPM under manual control; returning it to BIOS until the config changes'
            $note = 'fan stalled under manual control; BIOS in control until settings change'
        }

        $target = $null
        if ($stalled) { $target = $null }
        elseif ($emergency) { $target = 100 }
        elseif ($cfg.mode -eq 'fixed') { $target = $cfg.fixedPercent }
        elseif ($cfg.mode -eq 'curve' -and $cfg.curve) { $target = Get-CurvePercent $cfg.curve $tempUsed }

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
            Write-Status ([ordered]@{
                time = (Get-Date).ToString('o'); cpu = $s.cpu; cpuHot = $s.cpuHot; ambient = $s.ambient
                rpm = $s.rpm; dutyPercent = [Math]::Round($s.dutyRaw / 2.55); control = $(if ($owned) { 'manual' } else { 'bios' })
                mode = $cfg.mode; profile = $cfg.profile; targetPercent = $(if ($null -ne $target) { [Math]::Round($target) } else { $null })
                emergency = $emergency; note = $note
            })
        } catch {}

        Start-Sleep -Milliseconds ([int]($cfg.pollSeconds * 1000))
    }
}
catch {
    Write-Log "FATAL: $($_.Exception.Message)"
    $exitCode = 1
}
finally {
    if ($owned -and $script:base) { try { Restore-Bios -Force; Write-Log 'Exit: returned fan to BIOS control' } catch { Write-Log "Exit restore failed: $($_.Exception.Message)" } }
    if ($script:lpc -and $script:lpc -ne [IntPtr]::Zero) { [void][PawnIO]::pawnio_close($script:lpc) }
    $mutex.Dispose()
}
exit $exitCode
