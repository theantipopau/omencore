# OmenCore v5.0.5

**Release Date:** not yet released
**Type:** Fix release: the uninstaller changing fan speeds on OMEN desktops, CPU temperature on the Victus 16-r0xxx Intel, fan curves on 8BBE, the thermal protection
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

## Corrections

- **The 5.0.4 notes credited the display-off GPU pause with fixing a `0x9F` blue screen.** Further testing by ASSE03
  (#280) showed the crash also happens without OmenCore in discrete-only graphics mode, and switching the BIOS graphics
  mode to Hybrid fixed it. The pause stays as a precaution; the 5.0.4 notes now say so, with a known-issue entry.

## Model database

- **Victus 16-r0xxx Intel (`8BBE`): fan curves on**, after a 6/6 Guided Fan Verification pass on 5.0.4 (88/100,
  fan-level evidence, #279). GPU Power Boost and the MUX switch stay off: the firmware answering those commands is not
  evidence that they work.
