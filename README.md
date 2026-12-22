# G14 Pilot

**A cooler, steadier, quieter ASUS ROG Zephyrus G14 while you game, without you fiddling with settings.**

G14 Pilot watches your laptop's temperatures, clocks and fans while a game runs, tells you in plain words when something is wrong, and (if you switch it on) quietly tunes the laptop for each game using the **Sonos System**.
It is built for the G14 GA401 (Ryzen 9 5900HS + RTX 3060) on Windows 11, and borrows its low-level code from [G-Helper](https://github.com/seerge/g-helper).

It is made to be **simple to use, easy to learn and deep when you want it to be**: one screen with the basics, and everything else hidden behind a menu.

---

# Part 1: Using it

## 1. Download and install

1. Open this repository on GitHub and click **Releases** (right-hand side on a computer, or under the repo name on a phone).
   Open the newest one, **G14 Pilot v0.9.1** (the number goes up with each version).
2. Under **Assets**, download **`G14Pilot-Setup.exe`**.
   *This repository is private, so you need to be signed in to GitHub on the computer you download with.*
3. Double-click the file on your G14.
   - Windows asks for administrator permission once. That is normal: the installer sets up a small background task that starts G14 Pilot at sign-in with the rights it needs, so you never see this prompt again.
   - If Windows SmartScreen says "Windows protected your PC", click **More info**, then **Run anyway**. The installer isn't code-signed yet, which is what triggers this.
4. Tick **Open the dashboard** on the last page (or open **G14 Pilot Dashboard** from the Start menu). A tray icon also appears by the clock.

No Release listed? Open the **Actions** tab, click the latest **Build installer** run and wait for the green tick (about 5 to 10 minutes). Once it has finished, the Release appears. If it shows a red cross instead, screenshot the error and send it over.

**Updating:** download and run the newest installer. It stops the old copy (putting any changed settings back first), replaces it, and keeps your logs, profiles and everything Sonos has learned.
**Uninstalling:** Windows **Settings → Apps → Installed apps → G14 Pilot → Uninstall**. It stops the app, restores your settings and removes the background task. Your data folder (`%LocalAppData%\G14Pilot`) is left behind so you can delete it yourself if you want.

## 2. The main screen

One screen, no scrolling, and it resizes to fit any window. The **moon/sun button** switches between dark and light.

| What you see | What it means |
|---|---|
| **Two big knobs: CPU and GPU temperature** | The ring is teal when cool, amber when warm and red when hot. Small marks show where the temperature started, its average, and the recent worst, so a glance tells you if something is off. |
| **The glass screen in the middle** | What Sonos is thinking, in plain words (the latest line plus the two before it), a glowing 5-minute temperature trace, and big readouts: **fps, 1% low and stutters** while a game runs (or clock and load when it isn't). |
| **Thermal headroom bar** | How many degrees you have to spare before the CPU starts holding back. |
| **Fan knob** | **Stock** (the laptop's own curve), **Silent**, **Normal**, **Gaming** or **Auto**. Click a label, click the knob to step through, or scroll on it. |
| **Three switches** | **Steady clock** (stop the CPU yo-yoing between fast and slow), **Frame rate** (fps capture), **Optimiser** (tidies the background while you play). |
| **Four level meters** | CPU clock, GPU clock, CPU fan, GPU fan. |
| **Footer line** | Quiet unless something matters, e.g. heat soak, a fan that looks dusty, or Vanguard problems. |
| **Menu button (top right)** | Every other page, plus *Watch now* and *Quit*. |

That is all you need day to day. Leave it running, play your games, and glance at it.

## 3. The menu pages (when you want more)

- **Live details**: every sensor, clocks, findings and charts.
- **Fan curves**: edit the Silent, Normal and Gaming curves, the night-time schedule and the heat-soak advice.
- **Sessions**: every past game with what was found; click one for the graphs.
- **Game profiles**: per-game settings, what Sonos learned, and **Add a game** (choose the game's `.exe`). About 30 popular games are recognised automatically.
- **Sonos settings**: the power-tuning switch and self-test, steady clock, frame-rate capture, optimiser, the **Vanguard check** and **Create diagnostics file**.

"◀ G14 PILOT" at the top of any page takes you back to the main screen.

## 4. Getting the most out of it (first week)

1. **Just play.** Out of the box it only watches and logs, so you get a baseline. Nothing is changed on your laptop.
2. **Fans (optional).** In **G-Helper → Fans + Power**, untick **Apply Fan Curve** (or quit G-Helper), then pick **Normal** or **Gaming** on the fan knob. Watch the RPM move. If anything feels wrong, click **Stock**.
3. **Steady clock.** Leave this on. After a game or two, Sonos learns whether the CPU yo-yos and, if so, keeps it at one steady speed for that game. It uses a normal Windows power-plan setting, so there is no driver involved.
4. **Power tuning (optional, the big one).**
   1. Install the PawnIO driver once: `winget install namazso.PawnIO` (skip this if G-Helper's Ryzen power limits already work for you).
   2. In G-Helper, untick **Apply Power Limits** (and don't apply a G-Helper undervolt at the same time), or the two will fight.
   3. **Menu → Sonos settings → Run self-test** (from the desktop, not during a game). It nudges the limit by 1 W, checks the CPU agrees, then puts it back.
   4. Switch on **live control**. From then on, each game starts from a sensible profile, the settings are applied **once** while the game loads, and put back when it closes. After each session it learns what worked.
5. **Leave the undervolt learning off** until you've had a few clean sessions. It is opt-in for a reason (see "Safety").

If anything looks wrong at any point: **Menu → Sonos settings → Restore normal limits now**, or just **Quit**. Worst case, re-apply your G-Helper profile or reboot; the undervolt and limits reset on reboot.

## 5. What it protects you from

- **Nothing risky is changed mid-game.** Changes are applied once, at a quiet moment while the game loads (CPU under 35% load and under 88 °C), and never as the CPU is flat out. The undervolt is never written under load.
- **It learns gently.** One small step at a time after a clean session, and it backs off after a crash. If the PC restarts during a session, the next session gets a safer setting, and a second restart switches tuning off for that game until you press **Forget**.
- **Everything is put back.** Original settings are saved to disk before anything is changed, and restored when the game closes, when you quit, and at the next start if the app was killed.
- **Fans can't be set unsafely.** Every fan curve passes a safety line before it reaches the laptop, and a watchdog hands the fans back to the laptop's own curve if temperatures get dangerous while the fans aren't keeping up.
- **It stays out of Valorant.** While Valorant (or the Riot Client, where Vanguard does its checks) is open, Sonos steps aside and leaves the Ryzen driver alone. If that bothers you, it is fine: it switches itself off for that game.
- **It never touches** Spotify, Bluetooth, Discord, audio, antivirus or anti-cheat, and never closes or stops your apps.
- **Nothing is uploaded.** Everything stays on your PC.

## 6. If something isn't right

| Problem | Try this |
|---|---|
| Valorant says **"Your game requires a system restart"** | Menu → Sonos settings → **Check Vanguard now**. It almost always means Vanguard's driver isn't running: do a full restart (not Fast Startup), then reinstall Vanguard. G14 Pilot can't start it for you. |
| Fans feel weaker than G-Helper | Open **Fan curves**, check the laptop's performance mode, and tick **Switch the laptop to Turbo while fan control is on**. If RPM is still low, send the numbers on that page. |
| Fan control fights G-Helper | Untick **Apply Fan Curve** in G-Helper (or quit it). G14 Pilot tells you if it spots this. |
| fps shows 0 or "capture unavailable" | Frame capture needs administrator rights (the installed background task provides them) and the bundled PresentMon. Re-run the installer if it's missing, and if it still fails, create a diagnostics file. |
| Power tuning says *Unavailable* | PawnIO isn't installed or the self-test hasn't been run. See step 4 above. |
| CPU stuck near 96 °C and never improves | It may be dust or dried thermal paste. Sonos says so when the cap still can't steady the clock at its lowest setting. |
| Anything else | **Menu → Sonos settings → Create diagnostics file.** It makes one zip on your Desktop (settings, what was learned, last 5 sessions, Windows' unexpected-shutdown records, Vanguard check). Nothing is uploaded; send it over. |

## 7. Known to be unproven

This was built without direct access to your laptop. It is thoroughly tested against simulated hardware, but these have not all been proven on a real G14 yet, so report anything odd:
the PresentMon (fps) command line, the fan Turbo option, the steady-clock cap being obeyed, the tray icon, and the new main screen inside the real app window.
Power tuning's self-test is exactly what proves your laptop reads its limits back correctly.

---

# Part 2: Technical

## How it works

- A single C# (.NET 8) program: a background logger and tuner, a local dashboard server (`HttpListener`, port 5114 or the next free one, API calls need an `X-Pilot: 1` header), and a tray icon. The dashboard is one embedded HTML file, opened in an Edge/Chrome `--app=` window so it looks like a standalone program.
- **Sensors:** CPU/GPU temperature, clocks, load, power, fan RPM and GPU throttle flags, logged per game session to `%LocalAppData%\G14Pilot\logs\`.
- **Sonos power tuning:** Ryzen SMU limits through the PawnIO driver (code ported from G-Helper), applied once per game start and restored at game end. Learning rules are in `Control/`.
- **Fans:** ASUS ATKACPI fan curves (same 16-byte format and device IDs as G-Helper), with a safety line, watchdog, crash recovery and fan-health trends (`Fans/`, `Service/Insights.cs`).
- **Steady clock:** Windows power plan "Maximum processor frequency" via `powercfg`, no driver (`Clock/`).
- **Optimiser:** process priority changes and notification muting, no driver, fully reversible (`Optimiser/`).
- **Frame capture:** Intel PresentMon console (MIT licence) bundled in `tools\`, started per game session, never injected into the game (`Fps/`).
- **Guard:** Valorant or the Riot Client open means the Ryzen driver is released; Valorant itself also pauses fans, clock and fps (`Control/Profiles.cs`, `Control/VanguardCheck.cs`).

## Building from source (Windows 11)

Easiest: double-click **`Install-G14Pilot.bat`**. It installs the .NET SDK and Inno Setup if missing, builds, closes any running copy (restoring settings) and starts the installer.

Manual route:

```
winget install Microsoft.DotNet.SDK.8
winget install JRSoftware.InnoSetup
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Then run `dist\G14Pilot-Setup.exe`.

**Automatic builds:** `.github/workflows/build.yml` runs all the self-tests, builds `G14Pilot-Setup.exe` and publishes a GitHub Release named after the `Version` in `G14Pilot.csproj` on every push to `main` (the same Release is updated if the version hasn't changed). To ship a new version, bump the version in `G14Pilot.csproj` and `installer/G14Pilot.iss` and push.

## Developer commands

```
dotnet run -- --probe         # in an ADMIN terminal: power route, driver status, what the CPU reports (read-only)
dotnet run -- --once          # which sensors work + one reading
dotnet run -- --simulate      # fake session (add --scenario rocketleague for the short one)
dotnet run -- --sim-learn     # learning rules, crash backoff, starter profiles over made-up sessions
dotnet run -- --sim-opt       # optimiser against throwaway processes and fake settings, incl. crash recovery
dotnet run -- --sim-fans      # fan safety line, presets, Auto, watchdog, crash recovery, heat soak, health trends
dotnet run -- --sim-clock     # steady-clock learning, verification and recovery
dotnet run -- --sim-guard     # Valorant / Riot Client matching
dotnet run -- --sim-fps       # frame-time parsing and 1% low / stutter maths
dotnet run -- --vanguard      # read-only Vanguard driver check
dotnet run -- --fake-sensors --scenario heatsoak --interval 0.05 --data-dir ./tmp   # dashboard on fake data
G14Pilot.exe --quit           # stop a running copy (restores your settings)
```

Data lives in `%LocalAppData%\G14Pilot\`: `logs\`, `control.json`, `profiles.json`, `pilot.json`, `control-state.json`, `learned.json`, `clock.json`, `clock-state.json`, `optimiser.json`, `optimiser-state.json`, `crash.log`.
Licence: GPL-3.0 (see `LICENSE` and `NOTICE.md`).

## Honest limits

- **Fans, tray and the main screen are untested on real hardware.** The fan logic (safety line, presets, Auto, watchdog, crash recovery, G-Helper conflict, heat soak, health trends) runs against a simulated laptop (`--sim-fans`, 63 checks). The ATKACPI calls are ported line for line from G-Helper but haven't been run on a G14 by me, and the tray (raw Windows API) was only compiled. Whether firmware reports a custom curve back correctly is unknown; if it doesn't, the watchdog still works but the "something changed my curve" check is off.
- **The SMU code is G-Helper's, ported unchanged**, but whether your laptop's power table reads back is exactly what the self-test finds out.
- **Valorant:** the kernel driver is never touched while it runs. Vanguard might still object to PawnIO merely being *installed*; if Valorant complains, uninstall PawnIO (G14 Pilot then shows the route as unavailable).
- GPU levers (clock cap, GPU undervolt) are **not** in this version, so for a CPU-bound game like CS2 the "limit the GPU to free CPU headroom" idea isn't possible yet.
- Not done on purpose: stopping Windows services (Update, Search, SysMain), killing apps, registry "debloat" scripts. The gain is small and the risk of breaking something is not.
- The undervolt applies to all CPU cores equally and isn't verified. Even tiny values can be unstable on some chips, which is why it is opt-in and capped.
- Crash detection compares Windows uptime with the time the session started. It can tell "the PC restarted" from "G14 Pilot was closed", but not whether the game, Windows or the undervolt caused the restart, so it blames the undervolt first.
- The weak-fans explanation (firmware speed limits in Balanced and Silent modes) is a diagnosis from the symptoms, not something confirmed on the hardware.

## Version history

### v0.9.1

- **One look everywhere.** Every menu page now uses the same panels, switches, screens and type as the main screen, in both light and dark.
- **New colours.** Dark is slate grey with teal; light is a softer cream with darker text. Teal means fine or active, amber getting hot, red at the limit.
- **Less reading.** Long explanations on the Sonos page are folded under "How it works".
- The main screen no longer says "All good" while the CPU is being held back by heat.

### v0.9
- **One screen, like an audio plugin.** The main window is now a single faceplate that never scrolls: CPU and GPU temperature knobs, a glass screen with what Sonos is
  thinking, a glowing 5-minute temperature trace and fps / 1% low / stutters, a thermal-headroom bar, a fan-mode knob (click a label, click the knob to step, or scroll on it),
  three switches (steady clock, frame rate, optimiser) and level meters for clocks and fans. It scales to any window size.
- **Light and dark.** The moon button switches between a brushed-aluminium light faceplate and a dark one; your choice is remembered.
- **Pro settings are hidden.** The menu button holds the detail pages (live details, fan curves, sessions, game profiles, Sonos settings, diagnostics) plus watch-by-hand and quit.
  "◀ G14 PILOT" goes back.
- **Downloads from GitHub.** Every push builds the installer on GitHub and attaches it to a Release named after the version.

### v0.8.5
- **Frame-rate capture.** While a game runs, G14 Pilot starts Intel's open-source PresentMon (MIT licence, bundled in `tools\`) for that game only. It reads the
  frame events Windows already records, so nothing is injected into the game; it runs at below-normal priority and stops when the game closes. The Live page shows fps,
  1% low and stutters (a frame over 2.5x the recent median and over 20 ms); each session's numbers are saved with it, and the thinking box sums them up when the game closes.
  Off while Valorant runs. One switch on the Sonos page. If PresentMon is missing, it says so and everything else carries on.
- **Diagnostics file** (Sonos page): one zip on your Desktop with settings, what Sonos learned, the last 5 sessions, Windows' unexpected-shutdown records (Kernel-Power 41),
  the Vanguard check and the power plan. Nothing is uploaded.
- **Automatic builds.** `.github/workflows/build.yml` runs the self-tests and builds `G14Pilot-Setup.exe` on GitHub for every push; every push to `main` publishes a Release with the installer.
- Not yet tested on the real laptop: the PresentMon command line in particular. If the Sonos page says capture is unavailable or shows 0 fps in a game, create a diagnostics file.
- `G14Pilot --sim-fps` tests the parsing and maths.

### v0.8.3
- **Riot Client detection.** While the Riot Client (the launcher, where Vanguard does its start-up checks) is open, or Valorant is running, Sonos puts everything it had changed back and keeps its hands
  off the Ryzen kernel driver until both are closed (shown in the thinking box). Fans and the clock cap only step aside for Valorant itself. Side effect: if you leave the Riot Client open while playing
  another game, Sonos's power tuning is paused for that game.
- **Vanguard check** (Sonos page, or `G14Pilot --vanguard`): reads, without changing anything, whether Vanguard's own driver (vgk) and service (vgc) are running, and whether PawnIO is loaded, then says what it means.
  Valorant's "your game requires a system restart" means vgk isn't running. G14 Pilot can't start it, and it doesn't load or block Vanguard's driver; the usual cure is a full restart, then reinstalling Vanguard.
- `G14Pilot --sim-guard` tests the matching.

### v0.8.2
- **Heat soak now needs the clock to fall, not just a high temperature.** The warning only appears when the CPU is hot with the fans flat out *and* its clock is being held back:
  sliding well below the best it sustained this session (5% or more, over 3-minute averages) or dropping suddenly again and again (3+ times in 10 minutes), or the GPU reporting a thermal slowdown.
  A CPU that sits at 96 C but keeps its clock is just at its ceiling; Sonos says so once instead of telling you to stop. The warning quotes the clock numbers it based itself on.
- **Clock steadiness (Sonos).** A CPU that boosts to 3800 MHz, overheats, falls to 1800 and repeats feels worse than one that holds 3000. Sonos watches every session; if the clock swung by 600 MHz or more
  while the CPU was hot (or dropped repeatedly), it remembers the session's *average* clock as a steady cap for that game and applies it **once, when the game starts** (never mid-game). After every
  session it nudges the cap: 200 MHz down if it still swings, 100 MHz up after two clean sessions that ran cool, and if a step up swings again it goes back and never tries above that again.
  The lowest cap is 2600 MHz; if it still swings there, Sonos tells you that's a cooling problem (dust or thermal paste), not a settings one.
  - It uses Windows' own power-plan setting "Maximum processor frequency" (`powercfg`), so **no driver is involved** and nothing can crash the PC the way an undervolt can. The original value is saved
    to disk first and restored when the game closes, when you quit, and at next start if the app died.
  - It checks itself: if the CPU keeps running well above the cap after 90 s of load (some PCs ignore this setting), the cap is removed and clock management switches itself off, with a note.
  - It stays out of Valorant (anti-cheat guard) and any game whose profile is set to hands-off.
  - One switch on the Sonos page, no other options. Per-game results are listed there, with a reset button.
  - Not tested on a real G14 yet (only against a simulated CPU): report what the Sonos page shows after a couple of long sessions.
- Check it with `G14Pilot --sim-clock` (and `--sim-fans`, whose heat-soak tests now include a steady-but-hot CPU that must *not* warn).

### v0.8.1
- **Fans were capped below G-Helper's.** Suspected cause: the laptop's firmware limits fan speed in Balanced and Silent modes, and G-Helper runs it in Turbo. v0.8 never touched the
  performance mode. Fans now shows the laptop's current mode, warns when it is a capped one, and has a tick-box **"Switch the laptop to Turbo while fan control is on"**
  (original mode put back on quit, crash-safe). Fans also shows the highest RPM seen this run per fan, to compare against G-Helper. This is a diagnosis from the symptoms, not
  something I could confirm on the hardware: if the RPM is still low in Turbo mode, tell me the numbers shown on the Fans page.
- **One-click install.** Double-click `Install-G14Pilot.bat`: it installs the .NET SDK and Inno Setup if missing, builds, closes any running copy (fans and power limits restored first)
  and starts the installer. (A ready-made Setup.exe can't be built off Windows.)

### v0.8
- **Fan curves (new Fans tab), off by default.** Three presets, each an editable 8-point curve for the CPU and the GPU fan: **Silent** (late night), **Normal** (everyday),
  **Gaming** (maximum effort). Modes: **Auto** (Gaming while a game runs, Silent between 23:00 and 07:00 when no game is running, Normal otherwise; the hours are editable),
  a fixed preset, or **Stock** (the laptop's own curve, nothing touched). Drag the dots or use the arrow keys; the dashed line is the curve the laptop was using when Sonos took over.
  Ported from G-Helper's ATKACPI fan-curve calls (same 16-byte curve format, same device IDs). **Untick "Apply Fan Curve" in G-Helper (or quit it) while this is on**, or the two fight;
  Sonos detects G-Helper running and says so, and gives up (rather than fighting) if something keeps changing the curve.
- **Fan safety.** (1) Every curve passes a **safety line** before it reaches the laptop, wherever it came from: speeds can't be below 0% at 60 °C, 25% at 70, 40% at 75, 55% at 80,
  70% at 85, 85% at 90, 100% at 95; temperatures must rise steadily; the last point is always 100% (so anything hotter than the curve runs flat out). Too-quiet points get raised, not rejected.
  (2) A **watchdog** hands the fans back to the laptop's own curve for 10 minutes if the CPU/GPU reaches 98/92 °C for 5 s on a custom curve, or it is hot (CPU 80+/GPU 75+) for 10 s with
  the fans barely turning (under 1500 RPM). You get a tray message and a banner. (3) The laptop's own curve is restored on quit, and a note is written to disk *before* a curve is applied, so
  a crash or kill is cleaned up on the next start. (4) If the laptop's performance mode is changed (Fn+F5, G-Helper) the curve is re-applied. (5) With Valorant running the driver is left alone
  (Gaming is set once as the game starts).
- **Is max fan bad for the fans?** Not by itself: they are built to run flat out for hours. What wears them is running hours and dust; what shortens a laptop's life is sustained heat.
  So flat out *when it's hot* is the right trade; the Gaming preset starts at 30% and only reaches 100% at 86 °C, instead of pegging everything all the time.
- **Heat soak advice.** If the CPU/GPU stays hot with the fans flat out for 8+ minutes you get "Heat soak building", at 18+ minutes "Strong heat soak detected" with a suggested rest
  (5 / 10 / 15 minutes), because the whole chassis has warmed through and a short pause resets it much faster than it built up. Switch it off or change the threshold in Fans.
- **Fan health and dust.** The laptop has no airflow or dust sensor, so this is inferred, and labelled as such. After each long session on a custom curve it records (a) RPM per % of commanded
  speed and (b) the CPU temperature at the same load with fans flat out. About five sessions in, it flags a fan turning 8%+ slower for the same command (dust, bearing, connector) or a CPU
  running 4 °C+ hotter at the same load (dust or dried paste). Needs a custom curve, because it has to know what the fan was told to do.
- **New cockpit dashboard.** Two big glowing gauges (CPU and GPU temperature, same green/yellow/red zones, start/average/recent-worst marks and "i"/"!" badges as before), the clock dials and
  fan bars beneath, a short temperature trace in the middle, and a gear-style strip to pick the fan mode. The Live page now also works when no game is running.
- **"What Sonos is thinking" box.** A glowing box (blue = waiting, green = watching, cyan = just changed something, amber = needs your attention) with the last few things Sonos noticed or did,
  also on the Sonos tab. A chip in the header shows the same state on every page.
- **System tray icon.** The icon sits by the clock: left-click opens the dashboard, right-click gives Fans (Auto/Silent/Normal/Gaming/Stock), Sonos power tuning, Sonos optimiser and Quit.
  The tooltip shows CPU/GPU temperature and the fan preset; watchdog warnings pop up from it. `--no-tray` turns it off. **This was written without a Windows machine to test on** (see Honest limits above).
- **Vanguard guard narrowed.** The "leave the kernel driver alone" guard now looks for the Valorant game itself, not the always-running Vanguard background service,
  which would have kept Sonos permanently switched off if Vanguard runs all the time.

### v0.7
- **Writes only happen at a quiet moment.** Suspected cause of the v0.5 crash: an undervolt or power cut landing while the CPU was flat out at its
  thermal limit. Now the preset waits until CPU load is under 35% (and the CPU is under 88 °C) for two readings in a row, normally during launch or loading.
  If the CPU never goes quiet, after 90 s only the power/temperature limits go in (the kind of change G-Helper makes at any time).
  **The undervolt is never written under load**: it keeps waiting for a quiet moment (a menu or loading screen) for up to 10 minutes, then skips that session.
  The undervolt is still written once per game start and put back once at the end: as few changes as possible.
- **Game catalog and characteristics.** About 30 popular games are recognised automatically (CS2, Valorant, Rocket League, Fortnite, Apex, Cyberpunk, Elden Ring and more).
  Each has a type: **CPU-bound / frame-capped**, **balanced** or **GPU-bound**. The type sets the starting point: GPU-bound games start with the CPU limited to 50 W
  (the CPU has headroom to give back, which also cools the shared heatpipes) and aim 5 degrees cooler; CPU-bound games start at your normal limit and aim 1 degree warmer.
  After each session the real load (average CPU and GPU use, typical temperatures) is recorded; once a game has been played, what it actually does replaces the guess.
  Both the starter type and the observed one show in Profiles, and you can set the type yourself.
- **Add any game by its .exe.** Profiles > Add a game: choose the .exe file (only its name is used), or pick it from the programs running now. It gets a starter
  profile straight away and is tuned from its own sessions. The starter list is a first guess from my knowledge of those games, not measurements on your laptop.
- **Sonos tab.** The active system (power tuning + optimiser) has its own tab. The Live page shows a one-line status.
- **Optimiser (off by default).** While a game runs it lowers the priority of known background apps (OneDrive, updaters, Teams, widgets...), raises the game to High
  priority, and can mute notification pop-ups. A "find what's busy right now" scan lets you add your own apps. A one-time switch turns Xbox Game Bar's background recording off (with undo).
  It never closes, pauses or stops anything, uses no driver, and never touches Spotify, Discord, audio, Bluetooth, antivirus or anti-cheat. Everything it changed is saved
  to disk first and put back on game close, on quit, and on the next start after a crash. Games set to "never touch the driver" (Valorant) have their own process left alone.
  Realistic gain: a few percent and steadier 1% lows when something else is busy; it can't help a game that is simply thermal-limited.

### v0.6 (still true)
- **One write at game detection, then nothing.** The driver is closed again straight after. While you play there is no driver traffic.
- **It learns between sessions.** After a session of 8+ minutes: CPU ran hot (90th percentile at or above the game's target + 2) = next limit 5 W lower;
  stayed cool (max at or below target - 6) = 2 W back; otherwise unchanged. Never below "Never go below" watts.
- **Undervolt is opt-in and slow.** Off by default. If you turn on "Also learn an undervolt": first step after 3 clean sessions, then one 2-step
  change per 2 clean sessions, never beyond -10 (adjustable). Clean = the game ran and closed normally and the PC didn't restart.
- **Crash backoff.** The preset is written to disk *before* it is applied. If the PC has restarted since a session began, that session counts as a crash:
  the game's undervolt resets to 0 and is capped 2 steps *below* the value that failed (-4 failed: never beyond -2; -2 failed: undervolt blocked for that game).
  A restart with no undervolt active puts the game in "safe mode" (power limit only); a second one switches it off for that game until you press Forget.
- **Upgrading:** old v0.5 undervolt values were cleared and live control switched off once (v0.6). Turn it on again after the self-test.
- Valorant guard, self-test, saved originals, restore-on-close and hard bounds (power 25-120 W, undervolt 0 to -25, temperature limit 75-95) are unchanged.
