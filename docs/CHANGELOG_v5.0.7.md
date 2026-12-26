# OmenCore v5.0.7

**Release Date:** Not released yet
**Type:** Fix release: a saved fan curve replaced by an older one at every start, fans held at 100 % while the laptop
cools, fan calibration measured against a running curve, CPU temperature switching between two sensors, fan cleaning
failing on boards without EC fan control, and fans not handed back when Windows shuts down.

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

## Added

- **Diagnostics: raw AMD power table** (#298). On AMD systems with PawnIO, `tuning-safety.txt` in the diagnostics export
  now has the version and first 256 values of the processor's power table. It is read-only and needs no extra tool. This
  is what is needed to show the real limits on processors whose table OmenCore cannot interpret yet, such as the
  Ryzen 7 7445HS.
- **Notice when saved settings are not applied at startup** (#300). On OMEN 16 and Victus models "Restore last hardware
  settings on startup" also needs "Allow startup restore on OMEN 16/Victus". Without it nothing was restored, and only
  the log said so. The main window now says it, with a button to the setting.
- **Screen reader names** for the buttons, lists and input boxes on the Optimizer, Games, game profile and quick popup
  windows.
