<div align="center">

# G14 Pilot

**A fan, clock and power manager for the ASUS ROG Zephyrus G14 that tunes itself to each game you play.**

[![Build](https://github.com/LewisBamf/g14-pilot/actions/workflows/build.yml/badge.svg)](https://github.com/LewisBamf/g14-pilot/actions/workflows/build.yml)
[![Latest release](https://img.shields.io/github/v/release/LewisBamf/g14-pilot?color=0f766e)](https://github.com/LewisBamf/g14-pilot/releases/latest)
[![Licence](https://img.shields.io/badge/licence-GPL--3.0-0f766e)](LICENSE)

[**Download the installer**](https://github.com/LewisBamf/g14-pilot/releases/latest/download/G14Pilot-Setup.exe) · [What's new](CHANGELOG.md) · [Report a problem](https://github.com/LewisBamf/g14-pilot/issues)

<img src="docs/screenshots/main-dark.webp" alt="G14 Pilot's home screen in dark mode: key numbers, temperature dials, a graph, fan modes and switches" width="860">

</div>

G14 Pilot watches your laptop while you play, tells you in plain words why performance dropped, and tunes the laptop for each game. The part that does the tuning is called the **Sonos System**. It sets things once while a game loads, leaves them alone while you play, puts everything back when you quit, and learns a little from every session.

> **Beta.** Built for and used on one laptop: a G14 GA401QM (Ryzen 9 5900HS, RTX 3060) on Windows 11. Other G14s may work but haven't been tried. See [what hasn't been proven yet](#what-hasnt-been-proven-yet).

## What it does

- **Steady clocks.** Stops the CPU sprinting, overheating and falling back, over and over.
- **Fans.** Silent, Normal and Gaming curves you can edit, or Auto to switch between them.
- **Per-game tuning.** Learns the right CPU power for each game, one small step per session.
- **Report cards.** Shows how each game ran against your usual, and whether the tuning is helping.
- **Heat-soak and dust warnings.** Tells you when a break or a clean would help.
- **My laptop.** Screens, lid display, battery limit, graphics chip, keyboard light, and a driver and BIOS check.
- **Prove it.** Six rounds of one game, with and without the tuning, and a straight answer on whether it helps.
- **Back to stock.** One button, or Ctrl+Alt+End, and the laptop is exactly as it came.

## Install

1. Download [**G14Pilot-Setup.exe**](https://github.com/LewisBamf/g14-pilot/releases/latest/download/G14Pilot-Setup.exe) and run it.
2. Windows may say it "protected your PC", because the installer isn't code-signed. Click **More info**, then **Run anyway**.
3. Say yes to the administrator prompt. It only asks at install.
4. Open **G14 Pilot Dashboard** from the Start menu.

**Updating:** from v0.9.8, an **Update** button appears on the main screen when there's a new version. Your settings and everything it has learned are kept.

**Uninstalling:** Windows Settings → Apps → Installed apps → G14 Pilot. It puts your settings back first. Your data stays in `%LocalAppData%\G14Pilot` until you delete it.

## First week

1. **Just play.** Straight after installing, it mostly watches. The steady clock steps in only for games where it has seen the CPU swing.
2. **Fans, when you're ready.** In G-Helper, untick **Apply Fan Curve** (or close G-Helper), then pick **Auto** under Fans.
3. **Power tuning, if you want more.**
   1. Install the PawnIO driver: `winget install namazso.PawnIO`. Skip this if G-Helper's Ryzen limits already work for you.
   2. In G-Helper, untick **Apply Power Limits**, or the two will fight.
   3. Go to **Sonos → Power tuning → Run self-test**, with no game running. Then turn it on.
4. **Leave undervolt learning off** until you've had plenty of trouble-free sessions. It's the one setting here that can crash a PC.

If anything feels wrong, press **Back to stock** in the bottom left.

## The home screen

<table>
<tr>
<td width="50%"><img src="docs/screenshots/main-light.webp" alt="The home screen in light mode"><br><sub>Light mode. The moon button switches.</sub></td>
<td width="50%"><img src="docs/screenshots/report-card.webp" alt="A report card shown after a game closes"><br><sub>A report card, shown when a game closes.</sub></td>
</tr>
</table>

| Part | What it tells you |
|---|---|
| **Line at the top** | The one thing worth knowing right now. |
| **Numbers** | Fps, 1% low, stutters and clocks while you play. Between games, how the last one went. |
| **Dials** | The striped part is how far you are from the limit. They turn from violet to coral when it's getting hot. |
| **What Sonos is doing** | Its latest decision in plain words, and switches for steady clock, frame rate and quieting background apps. |
| **Fans** | Pick a mode. **Stock** is the laptop's own curve. |
| **Back to stock** | Bottom left on every page. Puts everything back to normal. |

## The other pages

<table>
<tr>
<td width="50%"><img src="docs/screenshots/fans.webp" alt="Fan curve editor"><br><sub><b>Fans.</b> Drag the dots. The red area is off limits.</sub></td>
<td width="50%"><img src="docs/screenshots/sessions.webp" alt="Report cards and session list"><br><sub><b>Report cards.</b> How each game ran, and every session.</sub></td>
</tr>
<tr>
<td><img src="docs/screenshots/profiles.webp" alt="Game profiles page"><br><sub><b>Game profiles.</b> One game at a time, and what's been learned.</sub></td>
<td><img src="docs/screenshots/sonos.webp" alt="Sonos page"><br><sub><b>Sonos.</b> Power tuning, steady clock, GPU easing.</sub></td>
</tr>
<tr>
<td colspan="2"><img src="docs/screenshots/laptop.webp" alt="My laptop page with screens, lid display preview, battery and graphics"><br><sub><b>My laptop.</b> Screens, lid, battery, graphics, drivers and a check-up. Back to stock leaves these as you set them.</sub></td>
</tr>
</table>

**Settings** has light and dark mode, battery mode, updates, the Vanguard check and diagnostics. High contrast and keyboard help are in there under **Accessibility**.

<sub>Screenshots use simulated games, so the numbers aren't results from a real laptop.</sub>

## How it stays safe

- **Nothing is tightened mid-game.** Power changes wait for a quiet moment while the game loads. An undervolt is never written while the CPU is busy. During play, limits are only ever lifted.
- **Originals are saved first.** They're written to disk before anything changes, and restored when the game closes, when you quit, and at the next start after a crash.
- **A crash makes it back off.** If Windows logs a crash while an undervolt was active, undervolting is turned off for that game.
- **Fans have a floor.** Every curve has a minimum speed for each temperature, and a watchdog hands the fans back to the laptop if it gets too hot.
- **It steps aside for Valorant.** While Valorant or the Riot Client is open, it lets go of the Ryzen driver.
- **It leaves your apps alone.** Spotify, Discord, Bluetooth, antivirus and anti-cheat are never touched, and nothing is ever closed.
- **Nothing is uploaded.** It contacts GitHub to look for updates, and ASUS when you press **Check for updates** under Drivers (that sends your laptop's model name).

## If something isn't right

| Problem | Try this |
|---|---|
| Valorant says "Your game requires a system restart" | **Settings → Check Vanguard now**. Usually Vanguard's driver isn't running: do a full restart, then reinstall Vanguard if that doesn't help. |
| Fans are quieter than with G-Helper | On **Fans**, tick **Switch the laptop to Turbo while fan control is on**. |
| Something on My laptop changes back | G-Helper sets the same things. Use one or the other. |
| A monitor's brightness slider is missing | Turn on **DDC/CI** in the monitor's own menu. Some monitors and docks don't support it. |
| Fans keep changing by themselves | G-Helper is probably fighting it. Untick **Apply Fan Curve** there. |
| No fps shown in a game | Check **Frame rate** is on. If the Sonos page says it's unavailable, run the installer again. |
| Power tuning says "Unavailable" | Install PawnIO (see [First week](#first-week)), then restart G14 Pilot. |
| CPU sits at 95°C or more whatever you do | Likely dust or dried thermal paste. Sonos tells you when settings can't fix it. |
| Anything else | **Settings → Create diagnostics file**, then [open an issue](https://github.com/LewisBamf/g14-pilot/issues). Look through the zip before attaching it: issues are public, and it includes your session logs. |

## What hasn't been proven yet

Everything is tested against a simulated laptop on every build. These parts still need confirming on a real one:

- GPU easing, and whether the graphics driver accepts the clock cap
- Everything on My laptop: it follows G-Helper's methods, but hasn't run on a real G14 from this app yet
- Battery mode, crash detection from the Windows log, and the Ctrl+Alt+End shortcut

---

# For developers

## How it works

One C# (.NET 8) program: a background service, a dashboard served only to your own PC (`localhost`, port 5114 or the next free one), and a tray icon. The dashboard (`Web/index.html`, `app.css`, `app.js`) is built into the exe and opens in an Edge or Chrome app window. [DESIGN.md](DESIGN.md) has the design rules.

| Folder | What's in it |
|---|---|
| `Service/` | The main loop, updater, crash watch, report cards, heat-soak and dust trends |
| `Control/`, `Smu/` | Ryzen power limits and undervolt through PawnIO, learning rules, the Valorant guard |
| `Clock/` | Steady clock, using the Windows power plan (no driver) |
| `Gpu/` | GPU clock cap, using NVIDIA's `nvidia-smi` |
| `Fans/` | ASUS ATKACPI fan curves, safety floor, watchdog |
| `Fps/` | Frame times from Intel PresentMon (not injected into the game) |
| `Optimiser/` | Background-app priorities, fully reversible |
| `Laptop/` | Screens, lid display, battery limit, graphics chip, driver check, check-up |
| `Web/`, `Tray/` | Dashboard and tray icon |

The hardware code is ported from [G-Helper](https://github.com/seerge/g-helper); notes on it are in [docs/ghelper-notes.md](docs/ghelper-notes.md).

## Build it yourself

Double-click **`Install-G14Pilot.bat`**. It fetches the .NET 8 SDK and Inno Setup if they're missing, builds, and starts the installer. By hand:

```
winget install Microsoft.DotNet.SDK.8
winget install JRSoftware.InnoSetup
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

## Test it without a G14

```
dotnet run -- --fake-sensors --scenario heatsoak --interval 0.1 --data-dir ./tmp   # the dashboard on a pretend laptop
dotnet run -- --sim-new      # updater, crash watch, GPU cap, report cards, battery mode
dotnet run -- --sim-fans     # fan safety, watchdog, heat soak
dotnet run -- --sim-clock    # steady clock learning
dotnet run -- --sim-guard    # Valorant and Riot Client detection
dotnet run -- --sim-fps      # frame time maths
dotnet run -- --sim-learn    # power learning and crash back-off
dotnet run -- --sim-opt      # optimiser
dotnet run -- --probe        # on a real G14, as administrator: what it can read (changes nothing)
```

## Releasing

Set the version in `G14Pilot.csproj`, add a section to `CHANGELOG.md`, and push to `main`. GitHub Actions runs the tests, builds the installer and publishes the release. Installed copies then offer the update.

## Known limits

- The undervolt applies to every core equally, and small values can still be unstable on some chips.
- The laptop has no airflow sensor, so dust is inferred from trends, never measured.
- The updater's checksum proves the download matches what's on GitHub. It isn't a code signature.
- Vanguard might object to PawnIO being installed at all. If Valorant complains, uninstall PawnIO; only power tuning needs it.
- On purpose, it doesn't stop Windows services, kill apps or run registry "debloat" scripts.

## Licence and credits

GPL-3.0. Built on [G-Helper](https://github.com/seerge/g-helper) by seerge, with [PresentMon](https://github.com/GameTechDev/PresentMon) by Intel (MIT) and [PawnIO](https://pawnio.eu). See [NOTICE.md](NOTICE.md). Not affiliated with ASUS, AMD, NVIDIA, Riot Games or Sonos, Inc.
