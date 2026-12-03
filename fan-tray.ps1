<#
  M720q fan control tray. Runs unelevated; only reads status.json and edits config.json
  in C:\ProgramData\M720qFanControl. The SYSTEM service does the hardware access.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing

# single instance
$created = $false
$single = New-Object System.Threading.Mutex($true, 'Local\M720qFanTray', [ref]$created)
if (-not $created) { exit }

$DataDir = Join-Path $env:ProgramData 'M720qFanControl'
$ConfigPath = Join-Path $DataDir 'config.json'
$StatusPath = Join-Path $DataDir 'status.json'

Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class IconUtil { [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h); }
'@

function Get-Json([string]$p) { try { Get-Content $p -Raw -ErrorAction Stop | ConvertFrom-Json } catch { $null } }
function Set-ConfigValues([hashtable]$values) {
    $c = Get-Json $ConfigPath
    if (-not $c) { [System.Windows.Forms.MessageBox]::Show("Can't read $ConfigPath") | Out-Null; return }
    foreach ($k in $values.Keys) {
        if ($c.PSObject.Properties[$k]) { $c.$k = $values[$k] } else { $c | Add-Member -NotePropertyName $k -NotePropertyValue $values[$k] }
    }
    # written in place: users have write access to this one file only (not the folder)
    try { [IO.File]::WriteAllText($ConfigPath, ($c | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding $false)) }
    catch { [System.Windows.Forms.MessageBox]::Show("Couldn't save settings: $($_.Exception.Message)") | Out-Null }
    Update-Ui
}

function New-TextIcon([string]$text, [System.Drawing.Color]$color) {
    $bmp = New-Object System.Drawing.Bitmap 32, 32
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit
    $g.Clear([System.Drawing.Color]::Transparent)
    $font = New-Object System.Drawing.Font('Segoe UI', $(if ($text.Length -ge 3) { 13 } else { 17 }), [System.Drawing.FontStyle]::Bold, [System.Drawing.GraphicsUnit]::Pixel)
    $sf = New-Object System.Drawing.StringFormat; $sf.Alignment = 'Center'; $sf.LineAlignment = 'Center'
    $brush = New-Object System.Drawing.SolidBrush $color
    $g.DrawString($text, $font, $brush, (New-Object System.Drawing.RectangleF 0, 0, 32, 32), $sf)
    $g.Dispose(); $font.Dispose(); $brush.Dispose()
    $h = $bmp.GetHicon(); $icon = [System.Drawing.Icon]::FromHandle($h).Clone()
    [void][IconUtil]::DestroyIcon($h); $bmp.Dispose()
    $icon
}

$notify = New-Object System.Windows.Forms.NotifyIcon
$notify.Visible = $true
$menu = New-Object System.Windows.Forms.ContextMenuStrip
$header = $menu.Items.Add('...'); $header.Enabled = $false
[void]$menu.Items.Add('-')

$modeItems = @{}
function Add-Choice([string]$label, [hashtable]$values, [string]$key) {
    $it = New-Object System.Windows.Forms.ToolStripMenuItem $label
    $it.Tag = $values
    $it.add_Click({ param($sender, $e) Set-ConfigValues $sender.Tag })
    [void]$menu.Items.Add($it); $modeItems[$key] = $it
}
Add-Choice 'BIOS automatic' @{ mode = 'auto' } 'auto'
[void]$menu.Items.Add('-')
Add-Choice 'Curve: Silent' @{ mode = 'curve'; profile = 'silent' } 'curve:silent'
Add-Choice 'Curve: Balanced' @{ mode = 'curve'; profile = 'balanced' } 'curve:balanced'
Add-Choice 'Curve: Performance' @{ mode = 'curve'; profile = 'performance' } 'curve:performance'
[void]$menu.Items.Add('-')
foreach ($p in 30, 40, 50, 60, 70, 85, 100) { Add-Choice "Fixed $p%" @{ mode = 'fixed'; fixedPercent = $p } "fixed:$p" }
[void]$menu.Items.Add('-')
$edit = $menu.Items.Add('Edit curves (config.json)...')
$edit.add_Click({ Start-Process notepad.exe $ConfigPath })
$exit = $menu.Items.Add('Close tray (fan keeps current setting)')
$exit.add_Click({ $timer.Stop(); $notify.Visible = $false; [System.Windows.Forms.Application]::Exit() })
$notify.ContextMenuStrip = $menu
$notify.add_MouseClick({ param($s, $e) if ($e.Button -eq 'Left') { $m = [System.Windows.Forms.NotifyIcon].GetMethod('ShowContextMenu', [Reflection.BindingFlags]'Instance,NonPublic'); $m.Invoke($notify, $null) } })

$script:lastIconText = ''
function Update-Ui {
    $s = Get-Json $StatusPath; $c = Get-Json $ConfigPath
    $stale = (-not $s) -or (((Get-Date) - [datetime]$s.time).TotalSeconds -gt 15)
    if ($stale) {
        $tip = 'M720q fan: service not running'; $iconText = '!'; $color = [System.Drawing.Color]::OrangeRed
        $header.Text = 'Service not running (status is stale)'
    } else {
        $what = switch ($s.mode) { 'auto' { 'BIOS auto' } 'curve' { "Curve $($s.profile)" } default { "Fixed $($c.fixedPercent)%" } }
        if ($s.emergency) { $what = 'EMERGENCY 100%' }
        $tip = 'CPU {0:N0}C  {1} RPM  {2}%  ({3})' -f $s.cpu, $s.rpm, $s.dutyPercent, $what
        $header.Text = $tip + $(if ($s.note) { "`n" + $s.note } else { '' })
        $iconText = '{0:N0}' -f $s.cpu
        $color = if ($s.cpu -ge 85) { [System.Drawing.Color]::Red } elseif ($s.cpu -ge 70) { [System.Drawing.Color]::Orange } else { [System.Drawing.Color]::White }
    }
    if ($tip.Length -gt 63) { $tip = $tip.Substring(0, 63) }
    $notify.Text = $tip
    $key = "$iconText|$($color.Name)"
    if ($key -ne $script:lastIconText) {
        $old = $notify.Icon; $notify.Icon = New-TextIcon $iconText $color; if ($old) { $old.Dispose() }
        $script:lastIconText = $key
    }
    $active = if ($c) { switch ($c.mode) { 'auto' { 'auto' } 'curve' { "curve:$($c.profile)" } 'fixed' { "fixed:$([int]$c.fixedPercent)" } } }
    foreach ($k in $modeItems.Keys) { $modeItems[$k].Checked = ($k -eq $active) }
}

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 2000
$timer.add_Tick({ try { Update-Ui } catch {} })
Update-Ui
$timer.Start()
[System.Windows.Forms.Application]::Run()
$notify.Dispose(); $single.ReleaseMutex()
