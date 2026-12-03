# M720q Fan Control

Fan control for the **Lenovo ThinkCentre M720q** (baseboard 312D) on Windows, through the board's
Nuvoton **NCT6686D** Super I/O. It runs as a Windows service with a tray app. Click the tray icon to
see temperatures and RPM, switch modes, and edit the fan curve by dragging points on a graph.

<p align="center"><img src="docs/screenshot-curve.png" width="392" alt="Curve editor"> &nbsp;
<img src="docs/screenshot-fixed.png" width="392" alt="Fixed mode"></p>

Lenovo's firmware drives the fan on its own and Windows tools don't expose it. The ACPI EC route used
by some other ThinkCentre tools (ports 0x62/0x66) doesn't work on this model; see
[docs/register-map.md](docs/register-map.md).

> **Use at your own risk.** This writes to the fan controller of your PC. It enforces a minimum
> duty and an emergency 100% override, but a wrong setting can let the CPU run hot. Tested on a single
> M720q (BIOS M1UKT79A). Other models may lay out their registers differently.

## Features

- **Modes:** BIOS automatic (hands control back to Lenovo firmware), temperature **curves**
  (Silent / Balanced / Performance, all editable), or a **fixed** duty.
- **Curve editor:** drag points to change the curve, double-click to add a point, right-click to remove one.
  Arrow keys nudge the selected point (Shift for 5 steps), and Delete removes it. A live dot shows where
  the fan is on the curve right now.
- **Tray icon** showing the CPU temperature (orange from 70 °C, red from 85 °C), and a panel with CPU, RPM and duty
  history.
- **Runs at boot** as a Windows service (LocalSystem). The tray runs as your normal user and only edits a config file.
- **Safety:**
  - Minimum duty of 20–60% (25% by default).
  - Forced 100% when the CPU reaches the emergency temperature (90 °C by default), until it has cooled by 5 °C.
  - Re-applies the setting if the firmware drifts.
  - Returns the fan to BIOS control when the service stops, after repeated sensor errors, or if the fan
    reports 0 RPM for about 10 s while under manual control.
- **Model check:** the installer and the service refuse to run unless Windows reports a
  ThinkCentre M720q *and* the chip identifies as an NCT6686D. On anything else the service exits
  without touching hardware.

## Requirements

- Lenovo ThinkCentre M720q (NCT6686D, chip ID 0xD44x at config port 0x2E)
- Windows 10/11 x64
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64)
- [PawnIO](https://pawnio.eu/) driver installed (`C:\Program Files\PawnIO\PawnIOLib.dll`)
- Close other tools that drive this fan (Tcfc, nec8mon, FanControl) while this is running. HWiNFO
  and LibreHardwareMonitor are fine for monitoring, because the app shares their ISA bus lock.

## Install

1. Download `M720qFanControl.exe` and `LpcIO.bin` from the releases page (keep them together), or build from source.
2. Run `M720qFanControl.exe`. The panel opens. Click **Install** and accept the UAC prompt.

The installer:
- copies the program to `C:\Program Files\M720qFanControl`;
- creates `C:\ProgramData\M720qFanControl\config.json`, or keeps your existing one;
- registers and starts the **M720q Fan Control** service;
- starts the tray at sign-in (you can turn this off under Settings).

It also removes the older PowerShell version if that's installed.

From an elevated terminal instead: `M720qFanControl.exe --install`

Running the exe a second time while the tray is running opens its panel.

## Uninstall

Open the panel, click the gear, then **Uninstall**. Or run `"C:\Program Files\M720qFanControl\M720qFanControl.exe" --uninstall`
from an elevated terminal. The service hands the fan back to the BIOS when it stops, then the service,
files, settings and sign-in entry are removed.

## Configuration file

Everything in the panel is stored in `C:\ProgramData\M720qFanControl\config.json`, which you can also edit by hand.
The service picks up changes immediately. The `//` comments below are for explanation only and must not go in the real file:

```json
{
  "mode": "curve",            // auto | curve | fixed
  "profile": "balanced",      // which entry of "profiles" to use in curve mode
  "fixedPercent": 50,
  "minPercent": 25,           // clamped to 20..60
  "emergencyTemp": 90,        // forces 100% at/above this CPU temp (C), clamped to 60..95
  "pollSeconds": 2,           // 1..10
  "profiles": {
    "silent":      [[50, 25], [65, 32], [75, 50], [85, 80], [92, 100]],
    "balanced":    [[45, 28], [60, 38], [70, 55], [80, 75], [88, 100]],
    "performance": [[40, 40], [55, 55], [65, 70], [75, 90], [82, 100]]
  }
}
```

Curve points are `[CPU temp °C, duty %]`, 2 to 16 per profile, with linear interpolation between them. The input
is the CPU package temperature (NCT6686D register 0x100). It rises immediately and falls by at most
1 °C per poll, so the fan doesn't hunt. Live readings are in `status.json` and events in
`service.log` in the same folder.

Rough duty-to-RPM figures measured on one unit: 30% ≈ 840 RPM, 60% ≈ 3400 RPM, 90% ≈ 5700 RPM.

## Security model

- The service runs as LocalSystem from `C:\Program Files\M720qFanControl`, which only administrators can modify.
  It loads `LpcIO.bin` only from there.
- `C:\ProgramData\M720qFanControl` is recreated by the installer, owned by Administrators, with
  inheritance removed. SYSTEM and Administrators have full control and Users can only read. The one
  exception is `config.json`, whose *contents* Users can write but which they can't delete,
  replace or turn into a link. The SYSTEM-written `status.json` and `service.log` therefore can't be
  redirected by a standard user.
- `config.json` is treated as untrusted. It is size-limited and parsed as JSON only, and every
  value is checked to be a finite number and clamped. Profile names are restricted to `[A-Za-z0-9_-]`.
- The ISA bus mutex is created with an ACL for SYSTEM and Administrators, so a standard user can't hold it.
- Any local user who can sign in can change the fan mode, within the limits above. This is intended for a
  personal machine.

## Building

Requires the .NET 10 SDK.

```powershell
dotnet publish src\M720qFanControl -c Release -o publish
```

This produces `publish\M720qFanControl.exe` (a single file that needs the .NET 10 Desktop Runtime) and `LpcIO.bin`.
For testing, `M720qFanControl.exe --run` (elevated) runs the control loop in the console, with the
service stopped.

`tools\make-icon.ps1` regenerates `app.ico`.

## How it works

The service writes to the NCT6686D's EC register space through PawnIO's `LpcIO` module (I/O window
at 0x0A20 with page/index/data ports at +4/+5/+6) using this handshake:

1. `0x0A01 ← 0x80` (request), wait for `0x0CF8` to report ready
2. `0x0A00 |= 0x02` (manual mode for fan channel 1)
3. `0x0A29 ← duty` (0–255)
4. `0x0A01 ← 0x00` locks manual control. Writing `0x40` instead hands control back to the BIOS,
   which is how the service releases it.

Full details, sensor map and the curve tables found in firmware are in
[docs/register-map.md](docs/register-map.md).

## Credits

- [btyufe/nec8mon](https://github.com/btyufe/nec8mon): documented the Lenovo-specific `0x00` lock
  and `0x40` release behaviour and the page-port idle/release handling.
- [priyaranjankumar/m920q-fanctl](https://github.com/priyaranjankumar/m920q-fanctl): the same chip on the M920q.
- [LibreHardwareMonitor](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor): NCT668x register layout.
- [Rem0o/FanControl.Releases](https://github.com/Rem0o/FanControl.Releases): inspiration for the drag-to-edit curve.
- [PawnIO](https://pawnio.eu/) and [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules): kernel I/O
  driver and the `LpcIO.bin` module shipped here (LGPL-2.1, see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)).

## License

The source code is MIT-licensed (see [LICENSE](LICENSE)). `LpcIO.bin` is LGPL-2.1.
