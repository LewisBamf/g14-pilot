# G-Helper recon (source v0.295, GPL-3.0)

Everything G-Helper does to your G14 goes through three channels. Licence note: reusing its code makes our code GPL-3.0
too, which is fine for personal use.

## 1. ASUS ATKACPI: `\\.\ATKACPI`, IOCTL `0x0022240C` (no extra driver, runs as a normal user)
Two calls: **DSTS** = read a device, **DEVS** = write a device. Device IDs we care about:

| ID | Meaning |
|---|---|
| `0x00120094` / `0x00120097` | CPU / GPU temperature (value is raw minus 65536) |
| `0x00110013` / `0x00110014` | CPU / GPU fan, units of 100 RPM |
| `0x00110024` / `0x00110025` | CPU / GPU **fan curve**: 16 bytes = 8 temperatures then 8 fan % |
| `0x00110034` | fan hysteresis (up/down) |
| `0x00120075` | performance mode (0 balanced, 1 turbo, 2 silent, 3 full speed, 4 manual) |
| `0x001200A3` / `A0` / `C1` | SPL / slow PPT / fast PPT (CPU+APU power limits) |
| `0x001200B0` | CPU PPT on "all-AMD" models |
| `0x001200C0` | GPU boost (5 to 25 W) |
| `0x001200C2` | GPU temperature target (75 to 87 C) |
| `0x00120098` | extra GPU TGP |

Which of these exist is model-specific; G-Helper probes with `IsSupported` (DSTS result >= 0). Phase 1 only uses the four read-only IDs above.

## 2. NVIDIA (NVML / NvAPI)
Temps, clocks, power, throttle reasons (read). Core/memory clock **offsets** and max-clock lock (write, needs admin).

## 3. PawnIO kernel driver, Ryzen SMU (the anti-cheat-sensitive one)
CPU temperature limit (75 to 96 C), Curve Optimizer undervolt, STAPM/PPT on some models. Firmware silently resets these under
load on Cezanne/Renoir-class chips, so G-Helper **re-applies every 30 s** (`reapply_time`).
Keep this channel out of the live-control loop for now: set CPU limits/undervolt once in G-Helper and leave them.

## What this means for the design
1. **Fans and power limits need no extra driver.** The controller can do both over plain ATKACPI.
2. **There is no direct fan duty control**, only the 8-point curve plus hysteresis. "Active control" = rewriting the
   curve / PPTs at a modest cadence (seconds, not milliseconds). The firmware's own loop keeps protecting the chip between writes.
3. **Only one program may own the settings.** The firmware re-asserts values on power events and G-Helper re-applies on a
   timer; two controllers will fight. Plan: our app replaces G-Helper at runtime (we import your profile, and quit G-Helper
   while we run), rather than running alongside it.
4. **A ready-made fail-safe exists.** G-Helper's own recovery path is to re-set the performance mode, which restores the
   firmware's default curve for that mode. Our watchdog revert = that call + re-writing limits from your G-Helper profile
   (`%AppData%\GHelper\config.json`). I have not seen your config yet, so I don't know your current values.
5. ACPI has a `WDOG` (watchdog) method but G-Helper never calls it, so we don't rely on it. Safety logic lives in our code,
   and the firmware's own thermal shutdown is the last line of defence.
6. **Anti-cheat exposure of Phase 1 is low**: it only uses ASUS's driver, NVIDIA's library and Windows counters, all of
   which other tools already use. Exposure only rises if we add PawnIO.

## Safety design for later phases (unchanged from the plan)
No automatic voltage/undervolt changes; hard clamp layer under the controller; rate-limited steps with hysteresis; frozen
conservative mode during ranked games; watchdog + hotkey revert; a week of shadow mode before any live control.

---

# What v0.3 / v0.4 actually do (implementation notes)

**v0.3 (read-only)** adds the glance dials, platform-thermal diagnosis, the Advisor suggestions, a read-only dump of the
firmware settings, and the standalone window. It contains no write-capable code.

**v0.4** adds one optional lever, the *power governor*, and nothing else:
- It changes only the CPU sustained limit (SPL, `0x001200A3`) and slow-boost limit (sPPT, `0x001200A0`), inside an absolute
  25-120 W range, through one class (`Control/AsusAcpiControl.cs`), the only place in the program that calls DEVS.
- It does **not** touch fan curves, performance modes, GPU settings, voltages or the Ryzen SMU driver.
- Safety gates, all of which must hold before it acts: the limits read back as plausible watts; a self-test proved the
  firmware accepts a change and reports it back; the user turned Live on; nothing else is changing the limit.
- The original limits are written to `control-state.json` *before* the first change, and restored when the game closes, when
  the app quits, on the Restore button, on any pause, and at next start if the app died while changed.
- At most 6 changes a minute, steps of 5 W down / 3 W up, never below the floor (default 45 W) or above your normal limit.
- Unknown on real hardware: G-Helper itself never reads these two values back over ACPI, so whether the G14 reports them
  correctly is exactly what the self-test finds out. If not, live control stays unavailable and everything else still works.

---

# v0.5: the Ryzen SMU route

G-Helper only uses the ASUS driver for some models. For Ryzen CPUs such as the 5900HS (Cezanne) it talks to the CPU's SMU through the
PawnIO driver, which (a) sets STAPM/fast/slow limits, the CPU temperature limit and the Curve Optimizer, and (b) reads the real limits
back from the PM table. v0.5 ports that code unchanged (`Smu/`) and puts it behind the same safety layer as before.

Extra safeguards for this route: the driver handle is open only while a game session is managed; a guard releases it (after restoring)
whenever Valorant/Vanguard is running; firmware that quietly resets limits under load (Cezanne does) is handled by re-writing the
values every 30 s, while repeated resets (6 in 3 minutes) are treated as another program fighting and pause the governor.
