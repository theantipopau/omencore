# OmenCore v5.0.5

**Release Date:** 2026-12-14
**Type:** Fix release: the uninstaller changing fan speeds on OMEN desktops, AMD CPUs held at 25 W, GPU temperature without NVAPI, CPU temperature on the Victus 16-r0xxx Intel, OpenRGB fixes, fan curves on 8BBE, the thermal protection
threshold range.

## Fixed

- **Uninstalling or upgrading OmenCore changed the fan speeds on OMEN desktops** (Discord, OMEN 45L `8A96`). Fan
  writes are blocked on desktops, but the uninstaller's step that hands the fans back to the BIOS did not check that
  and wrote a laptop fan level (2000 RPM). Versions 5.0.0 to 5.0.4 do this when uninstalled, and when upgraded by an
  installer older than this one. The block now sits where every fan command is sent to the firmware, the installer
  skips the step on desktops, and Fan Boost and fan verification, which did not check either, are refused there.
  **Desktop owners: upgrade with the 5.0.5 installer before uninstalling.** *Implemented, pending confirmation.*
- **Victus 16-s1xxx (`8C9C`): keyboard colour had no effect, and experimental EC writes turned the backlight off**
  (#283). The keyboard has one colour zone, and the reporter's RGB payload probe showed it ignores the layout OmenCore
  sent. It now gets the one-zone layout that works on `8BD4`. EC keyboard writes, which left the backlight off until
  an EC reset, are blocked on this board even with the experimental setting on. *Implemented, pending confirmation.*
- **Victus 16-r0xxx Intel: CPU temperature could read a fixed 27.9 °C** (#279, also seen in #198 and #227). The
  firmware's ACPI zone `TZ00_0` on these boards is a skin sensor that sits at 27.9 °C, and its name marks it as the
  CPU zone. At idle it was within 18 °C of the real CPU reading, so it took over as the CPU temperature, which kept
  fan curves low and hid heat from thermal protection. An ACPI zone may now replace the CPU reading only when it is
  at most 10 °C cooler than it (warmer readings keep the 18 °C window). *Implemented, pending confirmation on 8BBE.*
- **CPU temperature could stay frozen when the backup sensor was slow** (#282, Victus 15-fb3xxx `8E5F`). When the
  firmware CPU zone froze, OmenCore asked the LibreHardwareMonitor worker for a reading but gave up at the same
  500 ms the worker itself waits before answering with its last sample. Any slow answer therefore counted as a
  timeout and switched the backup off for 30 s or more, leaving the frozen value on the tray and in the fan logic.
  OmenCore now waits 150 ms longer, so a slow worker hands back its last sample instead. *Implemented, pending
  confirmation on 8E5F.*
- **Guided Fan Verification's RGB check could leave the keyboard a different colour** (#225, OMEN 16 `8A13`). After
  the test pattern it restored the colours saved on the Lighting page, not the ones the keyboard was showing, so a
  keyboard set red by Sync All RGB or temperature / performance-mode lighting came back white. It now restores the
  last colours OmenCore sent to the keyboard, and the saved ones only if nothing was sent this session.
  *Implemented, pending confirmation.*
- **"Charge limit (WMI command refused)" on every switch to a performance mode** (Discord, Victus 16-s0xxx `8BD4`).
  That board reports the battery care state but refuses to change it, and a mode that had remembered "full charge"
  sent the write anyway. The write is now skipped when the laptop is already in the remembered state. Boards that
  refuse the write still cannot change the charge limit from a mode.
- **Thermal protection threshold below 75 °C was ignored.** Settings accepts 70 to 95 °C, but the fan service raised
  anything under 75 to 75. It now uses the value as set.
- **A false "fan stopped" emergency forced the fans to 100%** (#286, OMEN 16-wf1xxx `8C77`). On boards without a
  readable tachometer, the fan speed shown is an estimate from the level the BIOS asked for. When the BIOS stopped the
  fans at low temperature, that estimate read 0, and a brief 78 °C reading as the GPU woke up tripped the stalled-fan
  check. That check now uses measured fan speeds only. Implemented, pending confirmation.
- **A cold ACPI zone kept taking the CPU reading back** (#286 `8C77`, also #279 `8BBE` and #282 `8E5F`). The zone
  reads 27.9 °C while the CPU sensor reads 55 to 79 °C, and each time the CPU sensor was slow to answer the zone took
  over again and the reading froze. After the CPU sensor has shown it to be 20 °C or more too cold three times
  running, the zone is left out for the rest of the session. Implemented, pending confirmation.
- **Monitoring: the power figure and its history chart disagreed** (#177). The figure added a 15 W baseline and
  guessed from load, while the chart used measured CPU and GPU power; both use the measured value now. The range under
  each history chart also showed the chart's padded axis (for example -7.8 W or -640 rpm) instead of the lowest and
  highest values recorded.
- **Thermal protection settings were hard to find** (#181). They sat in Settings → Appearance; the Fan Hysteresis and
  Thermal Protection card is now at the top of Settings → Advanced.
- **WMI objects from each firmware call and sensor poll were not released** (from Prototype-v42alpha's fork). The
  results of every HP BIOS command and of the per-poll WMI sensor queries are now disposed, so the Windows WMI host
  (`WmiPrvSE.exe`) is not left holding them between garbage collections.
- **OMEN 17-ck0xxx: CPU temperature uses the CPU sensor** (from Prototype-v42alpha's fork, board `88FE`), as the
  17-ck1 and 17-ck2 already do, because the BIOS temperature can read far below the die. Pending confirmation.
- **Linux: keyboard zone colour failures gave no reason** (#284, OMEN Slim 16 `8D40`). When the zone files are not
  writable, `omencore-cli keyboard` now prints the system's error and says how to fix the permission (the
  omen-rgb-keyboard driver's udev rule gives those files to the `input` group).
- **OpenRGB devices: protocol, LED count and Spectrum fixes** (PR #270 by Kenyi001). OmenCore now negotiates the
  OpenRGB SDK protocol (up to version 4) and parses controller data in the layout the server actually uses, takes each
  device's LED count from the controller data instead of a fixed default, sends the correct `UPDATELEDS` size, switches
  devices to Direct mode before writing colours, and uses a device's own Spectrum Cycle mode for the Rainbow scene
  where it has one. OMEN Red is sent to OpenRGB devices as pure red (the brand colour looked pink through peripheral
  diffusers); the laptop keyboard keeps the brand colour. The Lighting page gains an OpenRGB status badge and a Scan
  button; OmenCore still connects to OpenRGB only on demand.
- **Network optimizations wrote TCP values where Windows doesn't read them** (PR #276 by Kenyi001). TCP No Delay and
  ACK Frequency now also write `TCPNoDelay` and `TcpAckFrequency` under each network interface key, where Windows reads
  them, and revert restores or removes each one. Disable Nagle keeps only its global `TCPDelAckTicks` value, so
  reverting one optimization no longer undoes another.
- **AMD CPUs held at 25 W on every launch** (#285, OMEN 16-c0xxx `8902` with a Ryzen 7 5800H). "Reset to Defaults"
  on the AMD power-limit card wrote 25 W to all four SMU limits and saved it, the tuning safety rollback saved 25 W
  too, and a saved limit was reapplied at every launch even with startup tuning restore turned off. A 45 W H-series
  CPU then ran at 25 W. Reset and rollback now forget the saved limits instead (the firmware's own limits return
  after a restart), and saved limits are only reapplied when startup tuning restore is on. If your AMD laptop felt
  slower with OmenCore, press Reset to Defaults on the Tuning page once and restart.
- **GPU temperature without NVAPI came from a BIOS sensor stuck near 27 °C** (#285, Radeon RX 6600M). Laptops with an
  AMD discrete GPU, or with no NVIDIA driver, only had the BIOS GPU sensor, which on the `8902` reads the same value on
  every index while the GPU die sits at 50-60 °C. The die temperature from the hardware worker is now used there.
  Laptops where NVAPI works are unchanged. *Implemented, pending confirmation.*
- **Quick Access buttons were cut off** (PR #276 by Kenyi001). The popup's button layout no longer truncates labels.

## Changed

- **Less work while the window is idle.** The loading spinner on the Dashboard, Fan Control, Lighting and Settings
  pages ran its animation all the time, even when hidden, which kept the window redrawing; it now runs only while it
  is shown. The sidebar's live status card no longer has a drop shadow, which redrew the whole card on every
  temperature update. An unused 2.3 MB logo is no longer built into the program file.

## Corrections

- **The 5.0.4 notes credited the display-off GPU pause with fixing a `0x9F` blue screen.** Further testing by ASSE03
  (#280) showed the crash also happens without OmenCore in discrete-only graphics mode, and switching the BIOS graphics
  mode to Hybrid fixed it. The pause stays as a precaution; the 5.0.4 notes now say so, with a known-issue entry.

## Model database

- **Victus 16-r0xxx Intel (`8BBE`): fan curves on**, after a 6/6 Guided Fan Verification pass on 5.0.4 (88/100,
  fan-level evidence, #279). GPU Power Boost and the MUX switch stay off: the firmware answering those commands is not
  evidence that they work.
- **OMEN 16-c0xxx AMD with Radeon RX 6600M (`8902`): exact entry** (#285). It previously fell back to the 2020-2021
  OMEN 15/17 profile, which hid fan curves. Curves and four-zone colour are on, as on the sibling `8912`; MUX and GPU
  Power Boost stay off. Not user-verified yet.
- **OMEN 16-wf1xxx Intel (`8C77`): white keyboard backlight** (#289). The owner reports a single white backlight
  (off, low, high), and the firmware agrees, so the colour controls are hidden on this board. It had been matched to
  the four-zone `8C76` by model name. Colour still shows on any `8C77` whose firmware reports a colour keyboard.
- **OMEN 16-wf0xxx Intel (`8BAC`) and Victus 16-s1xxx AMD (`8C9D`): exact entries**, from owner verifications on the
  Ohman project (P4R1H/Ohman #172 and #175): modes, Max, manual levels, curves and keyboard lighting worked there. Fan
  curves are on; EC fan control, MUX and GPU Power Boost stay off. Not verified in OmenCore yet.

## Investigated

- **Fans pinned at a fixed level after a hand-back on 55-level boards** (roadmap K.17). Owner A/B tests of the
  experimental "Do not pin a fan level when returning to Auto" setting now disagree by board:
  - On the OMEN 16-wf1xxx (`8C77`, #289) the fans settled back down after Guided Fan Verification.
  - On the OMEN 16-c0xxx (`8902`, #285) they stayed at the level 55 the verification's 100% test had written, until
    OmenCore was started again.

  The setting stays off by default and experimental; the result is recorded per board.
- **Dock power on the OMEN 17-db1xxx** (#277). With the cables connected in the order that works, the firmware still
  reports the supply as 45 W USB-C (adapter status 5), so the warning on the Power Adapter card is the firmware's
  answer. OmenCore reads that value and cannot change which input the firmware uses. The laptop drawing about 140 W in
  a game is within what the CPU and GPU limits allow; a 230 W adapter is a ceiling, not a target.

## Dependency updates

- Dependabot updates: Avalonia 11.3.23 (Linux GUI), NAudio 2.4.0 with the audio-reactive lighting buffer set through
  its constructor (#288), `System.Management` 10.0.16, Tomlyn 0.20.0, `Tmds.DBus.Protocol` 0.95.2, and
  `Microsoft.Extensions.DependencyInjection` 10.0.16 (#290).
