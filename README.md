# G14 Pilot v0.9: one-screen plugin-style control, frame-rate capture, steady clocks, smarter heat-soak warnings, fan curves, cockpit dashboard, tray icon

Logs your G14's temps, clocks, fans and GPU throttle flags while you game, explains *why* performance dropped, suggests what to try,
and (optionally, off by default) runs the **Sonos System**: it picks each game's CPU settings from the game's profile and what earlier sessions taught it,
applies them **once, at a quiet moment while the game loads**, leaves the CPU alone while you play, puts everything back when the game closes,
and learns from how the session went. It can also tidy the background while you play (the optimiser), and now run your fans.

## What's new in v0.9

- **One screen, like an audio plugin.** The main window is now a single faceplate that never scrolls: CPU and GPU temperature knobs, a glass screen with what Sonos is
  thinking, a glowing 5-minute temperature trace and fps / 1% low / stutters, a thermal-headroom bar, a fan-mode knob (click a label, click the knob to step, or scroll on it),
  three switches (steady clock, frame rate, optimiser) and level meters for clocks and fans. It scales to any window size.
- **Light and dark.** The moon button switches between a brushed-aluminium light faceplate and a dark one; your choice is remembered.
- **Pro settings are hidden.** The menu button holds the detail pages (live details, fan curves, sessions, game profiles, Sonos settings, diagnostics) plus watch-by-hand and quit.
  Those pages are unchanged and stay dark for now; "◀ Pilot" goes back.
- **Downloads from GitHub.** Every push builds the installer on GitHub and attaches it to a Release named after the version.

## What's new in v0.8.5

- **Frame-rate capture.** While a game runs, G14 Pilot starts Intel's open-source PresentMon (MIT licence, bundled in `tools\`) for that game only. It reads the
  frame events Windows already records, so nothing is injected into the game; it runs at below-normal priority and stops when the game closes. The Live page shows fps,
  1% low and stutters (a frame over 2.5x the recent median and over 20 ms); each session's numbers are saved with it, and the thinking box sums them up when the game closes.
  Off while Valorant runs. One switch on the Sonos page. If PresentMon is missing, it says so and everything else carries on.
- **Diagnostics file** (Sonos page): one zip on your Desktop with settings, what Sonos learned, the last 5 sessions, Windows' unexpected-shutdown records (Kernel-Power 41),
  the Vanguard check and the power plan. Nothing is uploaded.
- **Automatic builds.** `.github/workflows/build.yml` runs the self-tests and builds `G14Pilot-Setup.exe` on GitHub for every push; tagging `v0.8.5` makes a Release with the installer.
- Not yet tested on the real laptop: the PresentMon command line in particular. If the Sonos page says capture is unavailable or shows 0 fps in a game, create a diagnostics file.
- `G14Pilot --sim-fps` tests the parsing and maths.

## What's new in v0.8.3

- **Riot Client detection.** While the Riot Client (the launcher, where Vanguard does its start-up checks) is open, or Valorant is running, Sonos puts everything it had changed back and keeps its hands
  off the Ryzen kernel driver until both are closed (shown in the thinking box). Fans and the clock cap only step aside for Valorant itself. Side effect: if you leave the Riot Client open while playing
  another game, Sonos's power tuning is paused for that game.
- **Vanguard check** (Sonos page, or `G14Pilot --vanguard`): reads, without changing anything, whether Vanguard's own driver (vgk) and service (vgc) are running, and whether PawnIO is loaded, then says what it means.
  Valorant's "your game requires a system restart" means vgk isn't running. G14 Pilot can't start it, and it doesn't load or block Vanguard's driver; the usual cure is a full restart, then reinstalling Vanguard.
- `G14Pilot --sim-guard` tests the matching.

## What's new in v0.8.2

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

## What's new in v0.8.1

- **Fans were capped below G-Helper's.** Suspected cause: the laptop's firmware limits fan speed in Balanced and Silent modes, and G-Helper runs it in Turbo. v0.8 never touched the
  performance mode. Fans now shows the laptop's current mode, warns when it is a capped one, and has a tick-box **"Switch the laptop to Turbo while fan control is on"**
  (original mode put back on quit, crash-safe). Fans also shows the highest RPM seen this run per fan, to compare against G-Helper. This is a diagnosis from the symptoms, not
  something I could confirm on the hardware: if the RPM is still low in Turbo mode, tell me the numbers shown on the Fans page.
- **One-click install.** Double-click `Install-G14Pilot.bat`: it installs the .NET SDK and Inno Setup if missing, builds, closes any running copy (fans and power limits restored first)
  and starts the installer. (A ready-made Setup.exe can't be built off Windows.)

## What's new in v0.8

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
  The tooltip shows CPU/GPU temperature and the fan preset; watchdog warnings pop up from it. `--no-tray` turns it off. **This was written without a Windows machine to test on** (see Honest limits).
- **Vanguard guard narrowed.** The "leave the kernel driver alone" guard now looks for the Valorant game itself, not the always-running Vanguard background service,
  which would have kept Sonos permanently switched off if Vanguard runs all the time.

## What's new in v0.7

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

## What changed in v0.6 (still true)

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

## What you need first

1. **PawnIO driver** (skip if G-Helper's Ryzen power limits already work for you):  `winget install namazso.PawnIO`
2. **Administrator rights.** The installer asks for them once and registers a scheduled task so the logger starts at sign-in with the right privileges
   (no UAC prompt after that). The Start Menu shortcut reuses it.
3. In **G-Helper > Fans + Power**, untick **Apply Fan Curve** if you turn on Sonos fan control, and untick **Apply Power Limits** (and don't apply a G-Helper undervolt/temperature limit at the same time),
   or G-Helper will overwrite what G14 Pilot sets (G14 Pilot checks at game end whether its limit stuck and won't learn from a session where it didn't).

## Build and install (Windows 11)

Easiest: double-click **Install-G14Pilot.bat** (does everything below). Manual route:

```
winget install Microsoft.DotNet.SDK.8
winget install JRSoftware.InnoSetup
powershell -ExecutionPolicy Bypass -File .\build.ps1
```
Then run `dist\G14Pilot-Setup.exe` (UAC prompt once; SmartScreen may warn: More info, Run anyway) and open **G14 Pilot Dashboard** from the Start menu.
An existing version is stopped (restoring any changed settings) and replaced; logs and settings are kept.

## First-time use (in this order)

1. Play a normal session with live control **off** for a baseline.
2. Live page > **Auto power tuning** panel. The line under the intro should say **Route: Ryzen SMU (PawnIO driver)** and **running as administrator: yes**.
3. Click **Run self-test** from the desktop (not during a game). It sets the CPU limits 1 W lower, checks the CPU reports exactly that,
   puts them back and checks again.
4. **Turn on live control** (Sonos tab). The first session of a game with no starter type only *watches* (nothing is changed) and then starts learning; catalog games start from their starter profile.
   Open **Profiles > What it has learned** to see what each game will start with next time, and **Forget** to reset one.
5. Optional: set a **CPU temp limit** (e.g. 88) in a game's profile. It is applied once at the start. Leave undervolt learning off until you've had a few clean sessions.

If anything looks wrong: **Restore normal limits now** (or Quit). Worst case, re-apply your profile in G-Helper or reboot (the undervolt and limits reset on reboot).

## Honest limits

- **v0.8 fans and tray are untested on real hardware.** The fan logic (safety line, presets, Auto, watchdog, crash recovery, G-Helper conflict, heat soak, health trends) was run against a simulated laptop
  (`G14Pilot --sim-fans`, about 55 checks) and the dashboard in a browser. The ATKACPI calls are ported line for line from G-Helper but I haven't run them on a G14, and the tray (raw Windows API) was only compiled, not run.
  First run: pick Silent or Normal first, watch the RPM move on the Fans page, and keep G-Helper's own fan curve ticked *off*. If the laptop rejects a curve it falls back to its own and says so.
- Whether firmware reports a custom curve back correctly is unknown; if it doesn't, you get a note and the watchdog still works, but the "something changed my curve" check is off.

- **Not tested on real hardware by me.** The SMU code is G-Helper's, ported unchanged, but whether your laptop's power table reads back is exactly what the self-test finds out.
- **Valorant:** the kernel driver is never touched while it runs. Vanguard might still object to PawnIO merely being *installed*; if Valorant complains, uninstall PawnIO (G14 Pilot then simply shows the route as unavailable).
- GPU levers (clock cap, GPU undervolt) and fan curves are **not** in this version. So for a CPU-bound game like CS2 the "undervolt the GPU to free CPU headroom" idea is not possible yet; CPU limits, temperature limit and undervolt are.
- Not done on purpose: stopping Windows services (Update, Search, SysMain), killing apps, registry "debloat" scripts. The gain is small and the risk of breaking something is not.
- The undervolt applies to all CPU cores equally and isn't verified. Even tiny values can be unstable on some chips; that is why it is opt-in and capped.
- Crash detection compares Windows uptime with the time the session started. It can tell "the PC restarted" from "G14 Pilot was closed", but not whether the game, Windows or the undervolt caused the restart, so it blames the undervolt first.

## Developer mode (console output)

```
dotnet run -- --probe         # in an ADMIN terminal: shows the power route, driver status and what the CPU reports (read-only)
dotnet run -- --once          # which sensors work + one reading
dotnet run -- --simulate      # fake session (add --scenario rocketleague for the short one)
dotnet run -- --sim-learn     # the learning rules, crash backoff and starter profiles over made-up sessions (no hardware)
dotnet run -- --sim-opt       # the optimiser against throwaway processes and fake settings, including crash recovery
dotnet run -- --sim-fans      # fan safety line, presets, Auto, watchdog, crash recovery, heat soak, health trends (simulated laptop)
G14Pilot.exe --quit           # stop a running copy (restores your settings)
```
Data lives in `%LocalAppData%\G14Pilot\` (`logs\`, `control.json`, `profiles.json`, `pilot.json`, `control-state.json`, `learned.json`, `optimiser.json`, `optimiser-state.json`, `crash.log`).
Licence: GPL-3.0 (see LICENSE and NOTICE.md).
