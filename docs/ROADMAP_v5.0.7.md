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

## 2. Open questions

- **Calibration level check**: a level read back above the request is only logged. Some boards hold a minimum speed, and
  failing the step there would block saving a valid calibration.
- **Victus GPU boost**: on 8DD0 the firmware accepted Maximum and read it back, although OmenCore treats the control as
  unsupported there. A before-and-after GPU power reading from an owner decides whether 8DD0 should opt in.
- **GPU wake loop** (#299): the worker sees D0 and D3 on alternate polls. It skips NVML in D3, so either
  another program wakes the GPU or the poll made in D0 is involved. Next step: wait until D0 has lasted a few seconds
  before polling again. If the pattern stays, OmenCore's polling is not the cause.

## 3. Not in this cycle

- PR #303's other changes (storage sensors off, longer stale and connect timeouts, watchdog changes) and PR #302 (8A4D
  data is useful, but it also changes the Performance curve on every board and adds an ungated GPU boost write).
- Review items: show when startup restore is blocked, accessibility names on four views, translations (PR #294), font
  exceptions in the #300 log.
- Carried: #272, `docs/DESIGN_FAN_WRITE_LEASE.md`, signing.
