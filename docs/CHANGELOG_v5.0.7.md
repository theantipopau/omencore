# OmenCore v5.0.7

**Release Date:** Not released yet
**Type:** Fix release: a saved fan curve replaced by an older one at every start, fans held at 100 % while the laptop
cools, fan calibration measured against a running curve, CPU temperature switching between two sensors, fan cleaning
failing on boards without EC fan control, and fans not handed back when Windows shuts down. Sensors that recover after
a read error, less memory and background work, and short transitions in the interface.

Each fix below is *implemented, pending confirmation* until an owner of an affected laptop has tested it.

## Fixed

- **A saved custom fan curve went back to an older one after a restart** (#300). Saving a preset called "Custom" (the
  default name) stored it, but a second copy, the last curve sent with Apply, was not updated and replaced the saved
  one at the next start. The saved preset now wins. Presets already saved are used again without saving them anew.
- **Fans could stay at 100 % while the temperature was falling** (PR #303). Each lower target restarted the ramp-down
  delay, so with a steadily cooling laptop the delay never ran out. The delay now keeps running while the target keeps
  falling. The 30-second refresh that stops the firmware from taking the fans back is also sent while the curve is
  deliberately holding its speed. Found by Kenyi001.
- **Fan calibration was disturbed by the active fan curve** (#297). The curve kept sending its own level during the
  run, so the measured speeds belonged to the wrong setting. The curve is now paused for the whole calibration and your
  preset is applied again afterwards; before, the fans were left on Auto. The log notes any step where the fan settled
  above the requested level.
- **CPU temperature switched between two sensors all session, and held the fans at 60 %** (#299, Victus 15-fb3xxx
  `8DD0`). The firmware reading froze, the CPU's own sensor took over, and the firmware reading came back as soon as it
  moved. After three freezes in a session the CPU's own sensor is now read first, and the firmware reading is
  only used when that sensor does not answer.
- **CPU temperature and fan speed could stay at one value for hours** (#306, Victus 15-fa2xxx `8DCD`; the rule came
  with 5.0.5). On laptops whose firmware reports no CPU temperature, OmenCore reads a Windows thermal zone. Each new
  reading was checked against the zone's own previous one, and a drop of more than 10 °C between two readings was
  refused as an error, and so was every reading after it. In the reporter's logs the temperature stayed at 81.1 °C for
  over two hours after a short peak, with the fans held to match. A quick rise of more than 18 °C could stick in the
  same way. The zone is now only checked against a current reading from another sensor. If no sensor at all answers for
  30 seconds, the temperature is marked with `*` as old, and fan curves hold at least 60 % until a reading returns
  (unless thermal protection is off).
- **The Custom card ran the previous preset's curve and saved it as a new preset called "Custom"** (Discord, Victus 15
  `8DCD`). After Quiet, for example, the curve editor still held the Quiet curve, so the fans stayed low. The card now
  returns to the saved preset you used last. "Remember current state" stores that preset's own name instead of
  "Custom", and an extra "Custom" copy of it is no longer created at each start. A copy that already exists stays in
  the list; delete it if you do not need it.
- **A fan mode chosen just after applying a custom curve was ignored** (Discord, same laptop). OmenCore checks a new
  curve for several seconds, and any choice in that time was skipped or undone although its card showed as selected.
  Your choice now ends the check and is applied, whether you make it on the fan page, the General page, in the tray or
  with a hotkey, and whether you or a power or automation rule makes it.
- **Modes did not use what you told them to remember** (Discord, same laptop). Only the list on the tuning page did. The
  cards on the General page, the tray and the mode hotkeys ignored it, and the cards and tray profiles set their own fan
  preset, such as Auto. They now apply the remembered settings first and use their own fan and GPU defaults only where
  nothing is remembered. Switching by power source or by rule works as before.
- **GPU Power Boost chosen by a mode was shown but not sent to the laptop** (found by Kenyi001, PR #302). The General
  cards, the tray profiles and modes that remember a level only changed the value on screen and the fan curve; the
  firmware got it at the next start, if settings are restored at startup. The level is now sent right away, and only
  where the firmware supports it. Pending confirmation on a laptop.
- **OMEN 16-k0xxx (`8A4D`)**, from the owner's measurements (PR #302, Kenyi001): the CPU temperature comes from the CPU's
  own sensor, because the firmware value is a shared zone that stayed at 46-53 °C with the CPU at 65-95 °C, and GPU Power
  Boost is listed as supported (80, 115 and 140 W).
- **Fan calibration results were easy to lose.** They had to be saved with a separate button, calibrating the second
  fan removed the first one's result, and "Clear Data" cleared nothing. A successful run is now saved automatically,
  each fan is kept, and the page names the fans that have been measured. If a run is not saved because the laptop's
  fan reading could not confirm the speeds, it says so.
- **Bloatware Manager said "Restored" when nothing was restored** (PR #305 by JeanCaicedo). Store apps could not be
  restored at all, because their location was never found before removal. Restore now works from a saved location, and a
  failure is shown with its reason. Store apps removed with an older version have no saved location.
- **Fan cleaning failed with "Failed to enable max fan via EC Access"** (#299). It wrote to the embedded controller
  whenever the driver worked, even on boards whose fans are not controlled that way. Those boards now use the HP
  firmware command.
- **Fans were not always handed back to the BIOS when Windows shut down or restarted** (#299). The hand-back ran at the
  end of OmenCore's exit, and Windows often ended the process first. It now runs as soon as Windows announces the end
  of the session, and the fan curve stops writing at that point.
- **GPU Power Boost was sent at startup on Victus models where OmenCore says it is not supported** (#299). The two
  startup paths now follow the same rule as the page. If you saved a boost level on such a Victus in an older version,
  it is no longer applied at startup.
- **A Windows font that could not be opened closed OmenCore** (#300). One log shows the same font error dozens of times
  in a row, and each one was treated as a crash. The affected text now switches to a font that works, OmenCore keeps
  running, and the log names the font. Why Windows could not open it is not known.
- **NVIDIA GPU waking and sleeping about every 0.7 seconds** (#299, seen on `8DD0`; many changes also logged on
  `8E35`). OmenCore already left the GPU alone while it slept, but read it again as soon as it woke. It now waits until
  the GPU has been awake for 5 seconds, so GPU readings start up to 5 seconds after a real wake. If the
  GPU still wakes this often, another program is the cause.
- **The sidebar temperatures stopped updating after you opened the Monitoring page.** Leaving that page switched off
  the data that the sidebar and the Diagnostics page also show, so they kept the last value until Monitoring was opened
  again. In one export 4,969 of 5,073 readings were dropped this way. The fan curve was not affected.
- **The hardware worker was stopped and started again every five minutes** (since 5.0.6). The new "Hand the fans back"
  task runs every five minutes, and when it ended it also stopped the worker of the running OmenCore. Each restart
  scans the hardware again, and readings are missing for a moment. Opening OmenCore a second time did the same.
- **One read error switched a sensor off until the next restart.** This applied to the Windows thermal zone, the CPU
  load counter and the SSD temperature. They are now tried again after 10 seconds, then less often, up to every 10
  minutes.
- **No CPU temperature although the hardware worker could read one.** When no built-in source answers three times in a
  row, OmenCore now asks the worker.
- **RAM showed 8 or 16 GB when Windows did not answer the query.** The size was made up. Memory, CPU clock and battery
  power now come from direct Windows calls, which are also cheaper than the repeated WMI queries.
- **The logo was missing on HP Spectre laptops.** The picture was never included in the program.
- **Settings and the bloatware list did not move while you dragged the scrollbar**, only when you let go.
- **"Reduce motion" only applied to switching pages.** It now covers buttons, switches, cards, notifications, the
  hotkey overlay and the loading spinner, and follows the Windows animation setting in the same places.
- **Linux: several copies of the GUI could run at once**, each with its own memory and sensor polling (Discord, avkila).
  Starting it again now brings the open window to the front. The report also describes a black window with memory that
  keeps growing. 5.0.6 fixed a loop that looks like this when the settings file cannot be read; whether it was the
  cause there is not confirmed.

## Lighter in the background

- **Dashboard data is no longer prepared while the window is hidden.** If the Monitoring page had never been opened, it
  was updated with every reading, plus once a second, for the whole session, also in the tray.
- **The graphics device is released while OmenCore is in the tray**, and taken again when you open the window. In a
  test window this lowered private memory from 101 MB to 72 MB; the saving depends on the graphics driver.
- Dragging a point in the fan curve editor no longer draws a separate shadow for every point.
- **The hardware worker slows down when nobody reads it**: every 3 seconds after 15 seconds, every 30 seconds after a
  minute. A new request wakes it, and it never answers with a reading older than 5 seconds.
- **The worker frees memory more often**, however it was started. In a test program with a steady load this lowered
  private memory from 105 MB to 60 MB; the worker itself has not been measured.
- **Memory is returned to Windows** a few seconds after the window goes to the tray.
- **Icons are stored at the size they are shown.** Three logos took about 30 MB once decoded.
- **The red temperature warning pulses three times and then stays red.** It used to pulse for as long as the laptop was
  hot, which kept the window redrawing. Buttons and switches no longer draw a shadow.
- **Faster start.** Starting the hardware worker, NVIDIA setup and three slow fan readings no longer hold up the
  window. In the field logs these took about 2 to 3 seconds together; the new start time has not been measured on an HP
  laptop yet.
- **A shorter log**: "Fan levels set" is written when the levels change, not at every refresh. It was almost half of
  the lines in one export.

## Smoother

- Buttons, switches, tabs and the preset and mode cards fade or slide between their states in about 0.1 seconds.
- The Custom, Tuning and Settings pages are prepared while OmenCore is idle with its window open, so they open faster
  the first time.

## Added

- **Spanish interface** (PR #304 by JeanCaicedo, #256). It covers the texts that can be translated today: navigation,
  window buttons and part of the settings. `omencore-cli config --validate` also accepts `zh` and `es` now.
- **Diagnostics: raw AMD power table** (#298). On AMD systems with PawnIO, `tuning-safety.txt` in the diagnostics export
  now has the version and first 256 values of the processor's power table. It is read-only and needs no extra tool. This
  is what is needed to show the real limits on processors whose table OmenCore cannot interpret yet, such as the
  Ryzen 7 7445HS.
- **Notice when saved settings are not applied at startup** (#300). On OMEN 16 and Victus models "Restore last hardware
  settings on startup" also needs "Allow startup restore on OMEN 16/Victus". Without it nothing was restored, and only
  the log said so. The main window now says it, with a button to the setting.
- **Screen reader names** for the buttons, lists and input boxes on the Optimizer, Games, game profile and quick popup
  windows.
