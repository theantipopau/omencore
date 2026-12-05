# OmenCore v5.0.4

**Release Date:** 2026-12-01
**Type:** Fix release: keyboard lighting repainted red by performance modes, Linux fan speed capped on the 8D40, Linux
GUI keyboard lighting on DKMS four-zone boards, a fan floor while the CPU temperature is frozen, a minimum fan level
and a stopped-fan guard, Custom tab always available, clearer OMEN Gaming Hub guidance, lighter window drawing.

## Fixed

- **Switching performance mode repainted the keyboard "Omen Red"** (Discord). "Remember current settings" on a mode
  always recorded the first built-in lighting profile ("Omen Red"), whatever the keyboard was showing, including with
  lighting turned off. Every switch to that mode then painted the keyboard red, and it did so even with keyboard
  lighting turned off in Settings. Modes no longer record lighting, a mode's lighting is skipped while keyboard
  lighting is turned off, and the lighting name already saved in existing modes is cleared when 5.0.4 first loads
  the config (a copy of the old config is kept as `config.json.schema1.bak`).
- **OMEN Gaming Hub guidance disagreed with itself** (Discord). The standalone check said OmenCore "can coexist" with
  a running Gaming Hub, the Settings warning said it conflicts and should be removed, and Bloatware Manager said to
  keep it. All three now say the same thing: OmenCore does not need Gaming Hub, a running Gaming Hub can override
  OmenCore's fan and lighting settings, and it is best removed once OmenCore's fans, lighting and OMEN key are checked
  on that laptop.
- **Linux GUI: fan curves topped out at 60 % on the OMEN Slim 16 `8D40`** (#248). The GUI drove the fans through
  `fan1_target`, but this driver runs the fans from the manual duty (`pwm1`), which stayed at 153 of 255 from an
  earlier write, so Aggressive plateaued at about 3600 RPM of a 6000 RPM maximum. The GUI now writes the manual duty
  first, as the CLI already does. *Implemented, pending confirmation on 8D40.*
- **The Custom tab disappeared when switching away from the Custom profile** (Discord). Its settings, such as GPU
  boost, apply in every mode, so it is now shown with the other advanced tabs.
- **System Optimizer: reverting a network tweak could leave the registry value in place.** When the registry key
  existed but the value did not, no backup was recorded, so revert did not remove the value. Value names are also
  matched without regard to case now, as Windows does.
- **Linux GUI: no keyboard lighting card on boards using the DKMS hp-wmi four-zone nodes** (Discord, OMEN 16 `8901`).
  The DKMS `hp-wmi` driver exposes lighting as `/sys/devices/platform/hp-wmi/fourzone_color` and
  `fourzone_brightness` without an LED class directory. The CLI already drove those files, but the GUI only looked for
  a `kbd_backlight` LED directory, so it hid the card. The GUI now detects those nodes and writes them the same way
  the CLI does. *Implemented, pending confirmation on 8901.*
- **NVIDIA GPU left alone while the display is off** (fork by ASSE03). While Windows reports the display off,
  OmenCore now pauses the NVAPI and engine-counter reads, the hardware monitor's NVIDIA sensors in both processes
  and the GPU clamp watch. The BIOS GPU temperature keeps feeding the fans, and if the display signal is
  unavailable polling continues as before. Ported from ASSE03's fork with credit.
  *Correction (#280):* this was first described as the fix for a `0x9F` blue screen (DRIVER_POWER_STATE_FAILURE,
  "DXG power IRP timeout") on display-off. Later testing on the same laptop (OMEN 15, RTX 3070 Laptop,
  discrete-only graphics mode) showed the crash also happens with OmenCore never started, and on a newer NVIDIA
  driver with PCIe ASPM off. Switching the BIOS graphics mode from Discrete to Hybrid fixed it there. The pause
  stays as a precaution; it is not the fix.

## Known issues

- **`0x9F` blue screen ("DXG power IRP timeout") when the display turns off, in discrete-only graphics mode**
  (#280). Seen on an RTX 3070 Laptop with and without OmenCore running; an NVIDIA driver or firmware power
  transition problem. Switching the BIOS graphics mode to Hybrid fixed it on the reporter's laptop. The crash
  buckets were `0x9F_3_DXG_POWER_IRP_TIMEOUT_IMAGE_pci.sys` and `0x9F_3_IMAGE_pci.sys`, with `dxgkrnl` waiting on
  the NVIDIA driver (`nvlddmkm`) in the kernel dump.
- **Linux: fan curves hidden on boards with a hwmon pwm duty but no fan target** (Discord, OMEN 16 `8901` on the
  DKMS hp-wmi driver). The capability check counted `pwm1_enable` but not the writable `pwm1` duty beside it, so it
  reported "profile-only" and the GUI hid curves and manual speeds, while the same diagnose report said OmenCore can
  drive `pwm_enable=1` plus `pwm1`. A writable duty with its enable file now counts as manual control; `8BCD` stays
  downgraded. *Implemented, pending confirmation on 8901.*
- **A frozen CPU temperature could keep a fan curve low and hide overheating** (follows #274). When the CPU
  temperature stays exactly the same through a change in load and no live sensor has replaced it, OmenCore already
  logged it as frozen, but the fan curve and thermal protection kept using the stuck value. Fan curves now run at
  60 % or more until the reading moves again, and the log says when that starts and stops. Turning thermal
  protection off in Settings turns this off too. When the hardware worker's sensor has taken over (as on 88D2), the
  reading is live and nothing changes.
- **Keyboard lighting type read on more boards.** When the firmware refuses the keyboard lighting type query sent
  with no input, OmenCore asks again with four zero bytes, which the Ohman project found some boards (8BD4) answer.
  Read-only. *Implemented, pending confirmation.*

- **Fan curves could ask for a fan speed the firmware does not hold.** On boards whose fan levels are in
  hundreds of rpm (most OMEN and Victus models before the percentage-scale firmware), a low curve point became a
  level under 18 (1800 rpm), which the firmware may answer by stopping the fan or leaving it where it was. Any
  non-zero level below 18 is now raised to 18; 0 % still means 0, and percentage-scale boards are unchanged. The
  Ohman project found and refuses the same range. *Implemented, pending confirmation.*
- **A fan that stopped while the laptop was warm waited for the emergency temperature.** If a fan that has
  reported a speed this session reads 0 rpm for 15 seconds while the hottest sensor is at 75 °C or more,
  thermal protection now sets the fans to 100 % straight away and logs "FAN STOPPED". Fans that never reported a
  speed are ignored, since some boards always read 0, and mode switches and diagnostic runs are excluded. Turning
  thermal protection off in Settings turns this off too. *Implemented, pending confirmation.*

## Added

- **Power gain** (OMEN Gaming Hub's "Smart Performance Gain"), under GPU Power Boost on the Advanced page. It adds 0
  to 15 W to the shared CPU and GPU power budget that NVIDIA Dynamic Boost draws from. It only appears where the
  firmware declares a base budget, and it is not offered where the firmware flags a different command layout
  (two-byte PL4), since the bytes there are not known. The firmware cannot be asked for the current value, so
  OmenCore re-sends the saved value at startup. Command layout from the Ohman project's documented OMEN Gaming Hub
  log. *Implemented, pending confirmation.*
- **Lower refresh rate on battery** already works through power automation: give the battery performance mode a
  refresh rate with "Remember current settings", and the AC mode its own.

## Changed

- **Linux GUI draws its window on the CPU by default**, which keeps the graphics driver out of a program that mostly
  sits in the tray. The Ohman project measured 239 MB to 126 MB hidden with the same Avalonia change; we have not
  measured ours yet. `OMENCORE_GUI_RENDER_MODE=gpu` uses the graphics card as before.
- **Lighter window drawing.** The cards (including the live monitoring cards), the grouped panels and the in-game
  OSD no longer carry drop shadows. A shadow made Windows re-render the whole card off-screen and blur it every
  time a value inside changed; on the dark theme it was barely visible. Cards keep their border, and the accent
  border on hover. The temperature chart now keeps its lines and grid and only moves the points, and it stops
  drawing while hidden (another tab, or the window in the tray). Unused animation definitions were removed.
- **The main window is a normal window again.** It was a see-through (layered) window so it could draw its own
  rounded corners, which made Windows composite every redraw in software. Windows now draws the frame shadow and, on
  Windows 11, the rounded corners; resizing works from every edge instead of the corner grip, and a maximized window
  fills the screen without the old size cap.
- **Colours from the palette.** 112 hard-coded status, accent and grey text colours across the pages now use the
  app's colour tokens (green, orange, blue, the text greys), so they follow Windows high-contrast mode. Each one
  matched its token exactly or within a few shades. Background colours are unchanged for now.
- **Issue templates.** New GitHub bug report and model support forms ask for the diagnostics export and, where
  OMEN Gaming Hub is installed, its own log, which shows exactly what HP sends to that laptop (a tip from the Ohman
  project).

## Model database

- **OMEN 16-b0xxx (`88F4`, 2021 Intel) and OMEN 16-c0xxx (`8912`, 2021 AMD)** have entries of their own. Before,
  they got the conservative fallback with no fan curves and no keyboard colour. Owner reports on the Ohman project
  (another OMEN Gaming Hub alternative) show both boards with V1 firmware that accepts software fan levels, two fans and
  a four-zone keyboard, and their owners confirmed curves, manual levels and lighting there. Fan curves and four-zone
  colour are on; MUX and GPU Power Boost stay off until an OmenCore report confirms them. *Implemented, pending
  confirmation on OmenCore.*
- The OMEN 16-am0xxx and 16-am1xxx entries now record their board ids from the same reports (`8D3F`, `8E71`),
  and that GPU power had no visible effect on that `8E71`.

## Dependency updates

- Patch and minor updates from the Dependabot NuGet group (#275): `Microsoft.Extensions.*` 8.0.1, `System.Text.Json`
  8.0.6, `System.Drawing.Common` 4.7.3, `System.Management` 10.0.15, `System.ServiceProcess.ServiceController` 9.0.23,
  `CommunityToolkit.Mvvm` 8.4.2, `RGB.NET` 3.2.0. Held back: NAudio 2.4.0 (breaks the build), and the larger Avalonia
  11.3, LiveCharts 2.2, Tomlyn 0.20 and Tmds.DBus 0.95 updates.
