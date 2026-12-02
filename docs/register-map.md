# ThinkCentre M720q fan controller: register notes

Observed on one M720q (baseboard 312D, BIOS M1UKT79A), Windows 11, via PawnIO. Treat anything
marked *likely* as unconfirmed.

## ACPI EC (0x62/0x66): not usable

- No `PNP0C09` device exists in ACPI; ports 0x62/0x66 are not claimed (only 0x63/0x65 are).
- Status port 0x66 reads a constant `0x09` (OBF=1, CMD=1) that never clears.
- ACPI EC read command `0x80` returns `0x00` for all 256 addresses.

So the ThinkCentre M70t-style EC tach/temperature offsets do not apply here.

## Super I/O

| Item | Value |
|---|---|
| Config port | 0x2E (0x4E reads 0xFF) |
| Unlock / lock | write `0x87, 0x87` / `0xAA` to the config port |
| Chip ID (reg 0x20/0x21) | `0xD441`, NCT6686D |
| Hardware monitor LDN | 0x0B (active, reg 0x30 = 0x01) |
| HWM base (reg 0x60/0x61) | `0x0A20` |

## EC register space access

Ports: page = base+4 (0x0A24), index = base+5 (0x0A25), data = base+6 (0x0A26).

- Wait until the page port reads `0xFF` (idle), write the page (address >> 8) and then the index (address & 0xFF),
  read or write data, then write `0xFF` to the page port to release it.
- If you don't release it, the next access sees the window as busy.

## Sensors (page 0x01)

| Address | Meaning |
|---|---|
| 0x100 | **CPU package temp**, matches MSR 0x1B1 within ~1 °C |
| 0x102 | ~70 °C, nearly constant (*likely* PCH) |
| 0x104 | slowly follows load (*likely* VRM/board) |
| 0x106 | ambient / inlet (~22–24 °C) |
| 0x108, 0x10E | ~46 / ~60 °C, steady |
| 0x10A, 0x10C | 125 / 127.5, not connected |
| 0x110 | ~20 °C above 0x100 and tracks it (*likely* hottest core) |
| 0x112–0x116 | further temperatures, slower response |
| 0x142:0x143 | **fan RPM**, big-endian 16-bit (only fan populated) |
| 0x161 | **fan duty readback**, 0–255 |
| 0x180 | 0x80 = monitoring enabled |

Temperatures are a signed byte in °C plus 0.5 °C when bit 7 of the following byte is set.

## Fan control (page 0x0A)

| Address | Meaning |
|---|---|
| 0x0A00 | manual-mode bitmask, bit 1 = this fan |
| 0x0A01 | config request / commit (`0x80` request, `0x00` lock manual, `0x40` hand back to BIOS) |
| 0x0A28 + n | manual duty command for channel n; this fan is **0x0A29** (BIOS default 0xB2) |
| 0x0CF8 | config engine status; reads `0x08` when ready |
| 0x0A48 / 0x0A4A | 1500 / 2500 (BE16), *likely* the BIOS curve's RPM floor/ceiling |

Set manual duty:

```
0x0A01 <- 0x80 ; poll 0x0CF8 until bit 3 set and bit 4 clear (<= 1 s), wait 50 ms
0x0A00 <- 0x0A00 | 0x02
0x0A29 <- duty
0x0A01 <- 0x00
```

Return to BIOS:

```
0x0A01 <- 0x80 ; wait as above
0x0A00 <- 0x0A00 & ~0x02
0x0A29 <- original value (0xB2)
0x0A01 <- 0x40
```

Writing `0x0A00`/`0x0A29` without the `0x80` request, or ending the sequence with `0x40`, does not
stick. The firmware keeps or immediately retakes control.

Measured (manual): 30% (77) ≈ 836 RPM, 60% (153) ≈ 3380 RPM, 90% (230) ≈ 5720 RPM.

## BIOS behaviour and curve tables

- In BIOS mode the fan moves in discrete duty steps (≈96–126 of 255) and stayed between
  ~1500 and ~2500 RPM under a 3-minute all-core load. It stepped up around 0x110 ≈ 93–95 °C.
- Pages 0x0B–0x0C contain 24-byte records at `0x0B00 + n*0x18`: 7 temperature bytes, 7 big-endian
  16-bit outputs (duty 0x66–0xFF, or RPM targets 800–6500), then 3 parameter bytes. Which record is
  active was not determined.
- 0x0CA0–0x0CA6 hold live copies of several temperature inputs (*likely* the fan engine's inputs).
