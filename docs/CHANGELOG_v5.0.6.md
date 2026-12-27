# OmenCore v5.0.6

**Release Date:** 2026-12-22
**Type:** Fix release: the Linux GUI crashing at startup, fan curves held at 1800 RPM on 8E35, false thermal
emergencies from a brief reading, CPU temperature that could stay stuck on an old value, keyboard colour on single-zone keyboards reported as failed
and restored late, AMD power limits offered on CPUs OmenCore does not recognise; a fan watchdog task for killed or
crashed sessions; and a readability and clean-up pass on the Windows UI.

## Fixed

- **Linux: the 5.0.5 GUI crashed at startup** (#292, #293). A dependency update moved `Tmds.DBus.Protocol` to
  0.95, whose API the UI framework (Avalonia 11.3) does not use, so the GUI failed inside its X11 setup with a
  `TypeLoadException` before showing a window. OmenCore no longer references that package directly, so it gets the
  0.21.3 version Avalonia itself requires, which also carries the CVE-2026-39959 fix. A new CI job starts the
  published GUI under X11 and fails if it exits within 20 seconds. catidegla traced the same cause
  independently on #293. *Implemented, pending confirmation.*
- **Victus 16-s1xxx (`8C9C`): Apply to Keyboard reported a failure although the keys changed colour** (#283). The
  readback check compared all four colour slots, but a single-zone keyboard is only sent the first one, so the other
  three never matched. Only the zones that were sent are compared now. Found and diagnosed by the reporter.
  *Implemented, pending confirmation.*
- **Saved keyboard colour was only restored when the RGB page was first opened** (#283). The restore ran when the
  Lighting page's data was first loaded, which happened on first use. When keyboard colour restore is on, that now
  happens during startup. The existing checks still apply: the RGB restore category must be on, and the backlight
  must have been on when you left. *Implemented, pending confirmation.*
- **Lighting page on single-zone keyboards and on boards where EC keyboard writes are blocked** (#283). The page no
  longer suggests turning on Experimental EC Keyboard on boards where that setting is blocked because it turned the
  backlight off (8C9C). The keyboard card also no longer describes a single-zone keyboard as 4-zone.
- **AMD power limits were offered on CPUs whose family OmenCore does not recognise** (#298, Victus 15-fb3xxx `8DD0`,
  Ryzen 7 7445HS). The firmware refused every write there, and the log called it "partially applied". The STAPM/Tctl
  card is now hidden when the CPU family is unknown, and the explanation says the CPU is not supported yet. The log
  now says nothing was applied. The 7445HS (Family 25, Model 124) is now recognised: it uses the same SMU
  commands as Phoenix, as RyzenAdj also treats it, and the owner read its power table with them. Limit writes on it
  are *implemented, pending confirmation*: the owner saw the firmware move the limits back on its own.
- **OMEN 16-ap0xxx (`8E35`): Custom fan curves could not go below about 1800 RPM** (#297). Since 5.0.4, any curve
  point below fan level 18 was raised to 18, so the curve's 25% ran at 1800 RPM where the reporter's laptop had run
  at about 1300 RPM before. Curve levels are written as asked again. The stopped-fan check added in the same release
  still forces full speed if a fan that was spinning reads 0 RPM while warm. *Implemented, pending confirmation.*
- **A brief high temperature reading could still start the thermal emergency** (#286, OMEN 16-wf1xxx `8C77`). One
  97 °C reading at 2-5% load, about 40 seconds after startup and with the firmware sensor at 40 °C, forced the fans
  to 100%. The emergency now needs the reading to stay at or above its threshold for 10 seconds, as well as on two
  consecutive polls. Custom fan curves, which forced 100% on a single reading, follow the same rule. Below the
  emergency, thermal protection still raises the fans from its ramp threshold (90 °C by default) after 5 seconds.
  *Implemented, pending confirmation.*
- **CPU temperature could stay on an old value** (two Discord reports on 5.0.5: 82-83 °C shown while HWiNFO read
  40-58 °C, on an OMEN 16-ap0053dx and a Victus 15 `8DCD`). When the background sensor process stopped answering,
  OmenCore kept passing on its last reading as if it were new, with no time limit. A reading is now reused for at most
  10 seconds, a sensor process that stays silent for 20 seconds is replaced, and the five-minute pause after failed
  restarts now ends (before, it lasted until OmenCore was restarted). *Implemented, pending confirmation:* neither
  report came with a log, so please export diagnostics if you still see it.
- **Fan and power control could stop until OmenCore was restarted.** After five failed calls in a row, for example
  while the Windows WMI service restarted, OmenCore stopped sending commands to the BIOS for the rest of the session.
  It now tries again once a minute. *Implemented, pending confirmation.*
- **Choosing a saved fan curve from the tray left the preset box on the Custom page blank**, and the choice was not
  remembered (Discord, 5.0.5). The box also went blank whenever a built-in profile was active; it now says
  "Choose a preset".
- **Games page: the "Search games..." hint never appeared**, and the selected game was not highlighted.
- **Linux GUI: an unreadable settings file could make loading repeat without end.** It now falls back to defaults.

## Added

- **Linux: keyboard animations** (#284). `omencore-cli keyboard --animation wave --speed 5` sets the effects of the
  `omen-rgb-keyboard` driver (breathing, rainbow, wave, pulse, chase, sparkle, candle, aurora, disco, spectrum), with
  an optional colour. *Implemented, pending confirmation.*
- **Linux GUI: interface scale setting** (#234), 100-250%, under Settings > Display. It applies at the next start. A
  scale set through `AVALONIA_GLOBAL_SCALE_FACTOR` still wins. *Implemented, pending confirmation.*
- **Ten-minute trend lines** for CPU temperature, GPU temperature and memory on the General page.
- **Fan watchdog** (roadmap I.3). A new installer option, on by default, adds a scheduled task that runs every
  5 minutes. It does nothing unless the last OmenCore session ended without a clean exit (killed, crashed or cut off
  mid-shutdown) and no OmenCore is running. In that case it hands the fans back to the BIOS once, so a killed session
  can no longer leave them on its last levels. The next launch's unclean-exit warning says when this happened. Fan
  writes stay blocked on desktops. With the default Windows task settings it does not run while the laptop is on
  battery. *Implemented, pending confirmation.*
- **A second rule for ACPI temperature zones that are not the CPU.** 5.0.5 drops a zone that reads 20 °C or more
  below the CPU sensor. A zone that stays below 40 °C through two minutes of CPU load above 50% is now dropped too,
  which also covers boards where no other CPU sensor answers. The same rule is in Ohman 1.4.x.
- **Supported-model table** at `docs/model-database/SUPPORTED_MODELS.md`, generated from the model database by a
  test that fails when the two disagree. The website links to it.
- **Dependency checks.** CI fails on any known-vulnerable NuGet package, direct or transitive, and each release
  attaches an SPDX software bill of materials.

## Changed

- **Windows UI readability pass** (from a UI audit):
  - Secondary grey text is lighter, raising its contrast on the dark panels from about 3.7:1 to 5.1:1.
  - The smallest labels went from 9 to 10 px; the "CONTROL CENTER" tagline went from 8 to 10 px.
  - The sidebar CPU and GPU temperatures are coloured by how hot they are, instead of always red and blue.
  - The Tuning page keeps its controls within 1200 px on wide windows, so slider values stay next to their labels.
  - About 140 colours typed directly into the pages now use the app's shared colours. On screen this mostly affects
    panel backgrounds and grey text. Windows high-contrast mode now reaches those panels too.
  - Settings shows the result of an action (export, import, fan cleaning, EC reset, battery limit, bloatware removal)
    in a status line at the top of the page instead of a pop-up. Questions before destructive actions stay pop-ups.
    The export messages no longer show a literal "\n".
    The Fan page does the same for share codes, preset import/export and curve validation, using its existing status box.
  - Settings search lists the tab each setting is really on, now finds thermal protection, fan cleaning, EC reset
    and the OSD, and opens the tab when you click a result.
  - The title bar is shorter: Export and Import are icon buttons, and About moved to Settings > About.
  - Text boxes, check boxes, radio buttons, sliders, scroll bars, expanders and table headers now follow the dark
    theme everywhere. Many were still the white Windows defaults, most visibly in Settings > Advanced.
  - The Games page uses the app's colours and buttons, and cards on the Lighting and Custom pages line up.
  - General shows the current mode and fan mode once, in the header badge, instead of twice.

- **Dependency update:** Avalonia 11.3.24 for the Linux GUI (#296).

## Investigated, Not Fixed Yet

- **Victus 16-s0xxx (`8BD4`): fans ramp to 5000 RPM after a level write** (#291). This matches #226 and the
  hand-back work tracked in the 5.0.0 roadmap (K.17). The opt-in setting that skips the level-20 hint still needs an
  owner's before-and-after run before it can become the default.
- **OMEN 16-xd0xxx (`8BCD`): zone order** (#244). The reporter sees the left-most zone change as WASD. The exact
  order is still to be confirmed before the layout changes.
