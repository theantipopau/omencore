# OmenCore v5.0.7 Roadmap

**Changelog:** `docs/CHANGELOG_v5.0.7.md`. 5.0.6 shipped 2026-12-22. This cycle is a fix release from the diagnostics
attached to #297-#300 and the review of PRs #302 and #303. Everything below is *implemented, pending confirmation*
unless it says otherwise.

## 1. Fixes (evidence and status)

| Issue | Board | Cause | Change |
|---|---|---|---|
| #300 | any | `RestoreAdHocCustomCurveFromConfig` copied `CustomFanCurve` over the saved "Custom" preset; `SaveCustomPreset` never updated it | the saved preset wins when it has a curve |
| #297 | 8E35 | `PerformFanCalibrationAsync` took no fan write lease | lease for the whole run, preset restored after it, warning when a step settles above its level |
| #299 | 8DD0 | ACPI zone froze and retook CPU authority 51-55 times per session | after 3 freezes the LHM worker is read first (`PreferWorkerAfterFreezes`); firmware stays as backup |
| #299 | 8DD0 | `FanCleaningService` chose EC on any board with a working EC driver | gated on `SupportsFanControlEc` |
| #299 | any | fan hand-back only ran in `MainViewModel.Dispose`, after `OnSessionEnding`; the explicit one in `OnExit` resolved `FanService` from DI, where it is not registered, so it never did anything | `FanService.HandBackForSessionEnd` from `OnSessionEnding`; the dead call is removed |
| #299 | Victus | the Victus boost rule was only checked when detecting the control | `ModelCapabilityDatabase.VictusBlocksGpuPowerBoost`, used by detection and both startup paths |
| PR #303 | any | every new ramp-down target restarted `_lastFanChangeRequest`; holds skipped the due refresh | timer kept while still ramping down; holds re-send the current speed when a refresh is due |
| #298 | 7445HS | PM table `0x4C0009` has no measured layout, and SmuProbe is not shipped | raw table dump in `tuning-safety.txt` |
| #300 | 8C2F | `StartupRestorePolicy` guard was only logged | `IsBlockedByModelGuard`; notice in the main window, clearer status in Settings |
| #300 | 8C2F | a listed font could not be opened; every layout pass threw, and the handler showed the crash dialog and shut down | `FontRecovery` switches broken text to a working font and logs the font |
| #299 | 8DD0 | the worker polled the GPU on every short wake | `GpuPowerStateProbe.IsAsleepOrJustWoke`: telemetry waits for 5 s awake |
| review | - | no accessible names on four views | names added; `AccessibleNamesTests` keeps them |

### Background work, sensors and motion (2027-01-02)

Ten improvements from a review of the sensor, resource and interface code. None has run on HP hardware yet.

| Item | Where | Checked |
|---|---|---|
| Sensor retry with back-off | `SensorRetry`, `WmiBiosMonitor` | unit tests |
| Worker asked when no CPU temperature source answers | `WmiBiosMonitor` | code only |
| Native memory, clock, load and battery reads | `NativeSystemStatus` | unit tests; clock equals the WMI value on the development PC |
| Worker poll pacing (1 s, 3 s, 30 s) | `WorkerPollPacing` | unit tests |
| Icons at display size, eight unused files removed | `Assets` | about 30 MB less decoded, calculated from the dimensions |
| `DOTNET_GCgen0size` = 4 MB for the worker | `HardwareWorkerClient` | benchmark: 105 to 60 MB private. Concurrent GC off and ConserveMemory=5 did not help and were left out |
| Aggressive collection 5 s after hiding the window | `App.ReturnMemoryWhenHidden` | not measured in the app |
| "Fan levels set" at Info only on a change | `HpWmiBios.SetFanLevel` | 1218 of 2549 lines in one export |
| State transitions | `Utils/Motion.cs`, `ModernStyles.xaml` | rendered off screen, including a reversal halfway |
| Idle page preparation | `MainWindow.PrepareCommonPagesAsync` | 1 to 2 MB of heap a page in a test harness |

`Motion.Background` and `Motion.BorderBrush` write the element's own value: use them only inside control templates, and
convert every trigger for that property together.

Linux GUI (avkila, Discord, 2026-12-10): three copies, black window, growing memory, on 5.0.4 or older. 5.0.4 code with an
unreadable settings file reproduces the growth (108 to 185 MB in 20 s, about 3 cores) and current code does not (33 to
37 MB, idle). Their settings file and `gui-startup.log` were never seen, so the cause is unconfirmed. #118 stays open.
Linux QA now starts the GUI with an unreadable settings file and fails above 400 MB.

## 2. Open questions

- **Calibration level check**: a level read back above the request is only logged. Some boards hold a minimum speed, and
  failing the step there would block saving a valid calibration.
- **Victus GPU boost**: on 8DD0 the firmware accepted Maximum and read it back, although OmenCore treats the control as
  unsupported there. A before-and-after GPU power reading from an owner decides whether 8DD0 should opt in.
- **GPU wake loop** (#299): the 5 s wait is also the test. If the worker log still shows D0 and D3 on alternate polls,
  telemetry polling is not what wakes the GPU.
- **Font failure** (#300): the log line `Font cannot be used` in the next export names the font.

## 3. Not in this cycle

- PR #303's other changes (storage sensors off, longer stale and connect timeouts, watchdog changes) and the rest
  of PR #302: the changed Performance curve (every board), the thermal policy fallback and `UserVerified` for `8A4D` (no
  before/after measurement). Taken from it: the `8A4D` GPU boost and CPU temperature source, and the finding that a
  mode's GPU boost level never reached the firmware, now written behind the same support check as the page.
- Translations: PR #294 (pkq66882) already covers the whole UI, with about 3,980 texts in English, Chinese, Russian and
  Turkish. A second set of translations would only collide with it. Against this branch it conflicts in 19 files, about
  130 places, mostly from the 5.0.6 UI pass. It should be merged at the start of a minor version, not in a fix release.
- Repository settings: Dependabot alerts and protection of `main` (no force push, no deletion) are on.
- Precompiled code (ReadyToRun), measured 2027-01-02: no gain beyond the noise on the development PC, 24 MB larger
  program file and 13 MB more memory. Not used.
- Time before the first line of our code is 1 to 13 s in the field exports. The single-file package is a possible
  cause, not measured on a cold start yet.
- Carried: #272, `docs/DESIGN_FAN_WRITE_LEASE.md`, signing.

## 4. Open issues, 2026-12-26

53 issues were open. Closing or commenting needs the owner's go-ahead.

**Closed since**

| Issue | Why |
|---|---|
| #234 | the reporter confirmed the interface scale works in 5.0.6 |
| #215 | 88F7 verified 6/6 and recorded in the 5.0.1 changelog; the undervolt question can be its own issue |
| #34 | the feature exists (Settings, Power Automation); no reply since October |
| #192 | the updater's hash error was fixed in September; no reply since |

**New since 2026-12-26:** #306 (Victus 15-fa2082WM `8DCD`: CPU temperature and fan speed stop updating; cause found in
the exports and fixed for 5.0.7, ask for a retest after release).

**Merged 2027-01-02:** PR #304 (Spanish) and PR #305 (bloatware restore result) from JeanCaicedo, PR #301 (test library).
PR #294 stays open for the start of 5.1. PR #295 changes how thermal protection releases the fans on every board, so it
needs a run on an `8F1C` and a second board first.

**Discord, same `8DCD` owner, 2027-01-02:** Custom card running the previous curve, duplicate "Custom" preset, modes not
using what they remember, calibration results lost. Fixed for 5.0.7, pending their retest. A profile chosen
on the General page, in the tray or by a rule while a new curve is being checked is applied too: the check's fan write
lease carries a callback (`yieldToFanChoice`), and `FanService` ends the check, applies the choice and repeats it once
the check has stopped. Any other lease (guided verification, calibration, cleaning) still blocks a preset.

**Can be merged into one tracking issue** (Linux: `hp-wmi` does not list the board, nothing OmenCore can write to):
#219 (keep), #28, #76, #84, #99. #242 and #256 (languages) can follow PR #294.

**Fix shipped, waiting for the reporter:** #143, #177, #181, #222, #225, #274, #282, #284, #285, #286, #291, #293.

**Fix in 5.0.7, ask for a retest after release:** #297, #298, #299, #300.

**Waiting for data from the reporter:** #142, #157, #217, #224, #226, #230, #240, #244, #246.

**Our work to do:** #14 (Primax per-key keyboard), #130 (17-db1180ng keyboard backlight), #179 and #189 (8D87 on
Linux), #227 (one-zone keyboard, 2000 RPM), #231 (fan speed register), #243 (Battery Care through `0x2B`), #269 (60 %
step), #272 (skin temperature limit), #118 (blank window on Linux).

**Answered, limited by firmware or out of scope:** #26, #122, #131, #236, #239, #245, #277.
