# M720q Fan Control

Software fan control for the **Lenovo ThinkCentre M720q** (baseboard 312D) on Windows, through the
board's Nuvoton **NCT6686D** Super I/O. It has a small background service that applies a
temperature-to-duty curve and a tray icon to switch modes.

Lenovo's firmware drives the fan on its own and Windows tools don't expose it. The ACPI EC route used
by some other ThinkCentre tools (ports 0x62/0x66) doesn't work on this model; see
[docs/register-map.md](docs/register-map.md).

> **Use at your own risk.** This writes to the fan controller of your PC. It enforces a minimum
> duty and an emergency 100% override, but a wrong setting can let the CPU run hot. Tested on a single
> M720q (BIOS M1UKT79A). Other models may lay out their registers differently.

## Features

- **Modes:** BIOS automatic (hand control back to Lenovo firmware), temperature **curves**
  (Silent / Balanced / Performance, editable), or **fixed** duty.
- **Tray icon** showing CPU temperature, with RPM, duty and mode in the tooltip; left- or right-click for the menu.
- **Runs at boot** as a SYSTEM scheduled task. The tray runs unelevated and only edits a config file.
- **Safety:** 25% minimum duty, forced 100% at 90 °C CPU (until 85 °C), re-applies the setting if the
  firmware drifts, and returns the fan to BIOS control on exit, after repeated sensor errors, or if
  the fan reports 0 RPM for ~10 s while under manual control.
- **Model check:** the installer and the service refuse to run unless Windows reports a
  ThinkCentre M720q *and* the chip identifies as an NCT6686D. On anything else the service exits
  without touching hardware.

## Requirements

- Lenovo ThinkCentre M720q (NCT6686D, chip ID 0xD44x at config port 0x2E)
- Windows 10/11 x64, Windows PowerShell 5.1
- [PawnIO](https://pawnio.eu/) driver installed (`C:\Program Files\PawnIO\PawnIOLib.dll`)
- Close other tools that drive this fan (Tcfc, nec8mon, FanControl) while this is running. HWiNFO is fine for monitoring.

## Install

From an **elevated** PowerShell in this folder:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

This copies the service to `C:\Program Files\M720qFanControl`, creates
`C:\ProgramData\M720qFanControl\config.json`, registers the **M720q Fan Control** scheduled task
(SYSTEM, at startup, restarts on failure) and starts it.

To start the tray at logon, create a shortcut in your Startup folder (`shell:startup`) with this target:

```
C:\Windows\System32\conhost.exe --headless powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "C:\Program Files\M720qFanControl\fan-tray.ps1"
```

## Configure

`C:\ProgramData\M720qFanControl\config.json` (the service picks up changes within a couple of seconds;
the `//` comments below are for explanation only and must not go in the real file):

```json
{
  "mode": "curve",            // auto | curve | fixed
  "profile": "balanced",      // which entry of "profiles" to use in curve mode
  "fixedPercent": 50,
  "minPercent": 25,           // clamped to 20..60
  "emergencyTemp": 90,        // forces 100% at/above this CPU temp (C), clamped to 60..95
  "pollSeconds": 2,
  "profiles": {
    "silent":      [[50, 25], [65, 32], [75, 50], [85, 80], [92, 100]],
    "balanced":    [[45, 28], [60, 38], [70, 55], [80, 75], [88, 100]],
    "performance": [[40, 40], [55, 55], [65, 70], [75, 90], [82, 100]]
  }
}
```

Curve points are `[CPU temp °C, duty %]` with linear interpolation between them. The curve input
is CPU package temperature (NCT6686D register 0x100). It rises immediately and falls by at most
1 °C per poll, so the fan doesn't hunt. Live readings are in `status.json` and events in
`service.log` in the same folder.

Rough duty-to-RPM figures measured on one unit: 30% ≈ 840 RPM, 60% ≈ 3400 RPM, 90% ≈ 5700 RPM.

## Security model

- The service runs as SYSTEM from `C:\Program Files\M720qFanControl`, which only administrators can modify.
- `C:\ProgramData\M720qFanControl` is recreated by the installer, owned by Administrators, with
  inheritance removed. SYSTEM and Administrators have full control and Users can only read. The one
  exception is `config.json`, whose *contents* Users can write but which they can't delete,
  replace or turn into a link. The SYSTEM-written `status.json` and `service.log` therefore can't be
  redirected by a standard user.
- `config.json` is treated as untrusted. It is size-limited and parsed as JSON only, and every
  value is checked to be a finite number and clamped (min duty 20–60%, emergency temperature
  60–95 °C, 2–16 curve points).
- PowerShell's `Add-Type` compiles into an admin-only `tmp` folder inside the install directory, not the shared `C:\Windows\Temp`.
- Any local user who can log in can change the fan mode, within the limits above. This is intended for a
  personal machine.

## Uninstall

From an elevated PowerShell:

```powershell
powershell -ExecutionPolicy Bypass -File "C:\Program Files\M720qFanControl\uninstall.ps1"
```

It first switches the service to BIOS mode so the fan is returned to firmware control, then removes
the task, files and tray shortcut.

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
- [PawnIO](https://pawnio.eu/) and [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules): kernel I/O
  driver and the `LpcIO.bin` module shipped here (LGPL-2.1, see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)).

## License

The scripts are MIT-licensed (see [LICENSE](LICENSE)). `LpcIO.bin` is LGPL-2.1.
