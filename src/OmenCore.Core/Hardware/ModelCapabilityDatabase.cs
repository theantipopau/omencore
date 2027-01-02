using System;
using System.Collections.Generic;
using System.Linq;

namespace OmenCore.Hardware
{
    /// <summary>
    /// Model-specific capability configuration.
    /// Stores known feature support for each HP OMEN/Victus model.
    /// </summary>
    public class ModelCapabilities
    {
        /// <summary>HP Product ID (e.g., "8A14", "8BAD", "8CD1").</summary>
        public string ProductId { get; set; } = "";
        
/// <summary>Human-readable model name.</summary>
        public string ModelName { get; set; } = "";
        
        /// <summary>Model name pattern for matching (e.g., "17-ck2" matches "OMEN by HP Laptop 17-ck2xxx").</summary>
        public string? ModelNamePattern { get; set; }

        /// <summary>
        /// When set, this entry's capabilities only apply to systems with this CPU vendor.
        /// HP reuses WMI model-name patterns across genuinely different chassis/board revisions
        /// (e.g. board 8BBE reports the same "16-r0xxx" name as the AMD-only 8C2F entry, but is
        /// Intel — GitHub #172), so a name-pattern fallback match must not cross vendor lines for
        /// entries whose capability flags were derived assuming a specific vendor. Leave null for
        /// entries that don't depend on CPU vendor (or haven't been proven to).
        /// </summary>
        public CpuUndervoltProviderFactory.CpuVendor? RequiredCpuVendor { get; set; }

        /// <summary>Model year (approximate).</summary>
        public int ModelYear { get; set; }
        
        /// <summary>Model family classification.</summary>
        public OmenModelFamily Family { get; set; } = OmenModelFamily.Unknown;
        
        // ═══════════════════════════════════════════════════════════════════════════════════
        // Fan Control Capabilities
        // ═══════════════════════════════════════════════════════════════════════════════════
        
        /// <summary>Whether WMI BIOS fan control is supported.</summary>
        public bool SupportsFanControlWmi { get; set; } = true;
        
        /// <summary>Whether direct EC fan control is supported.</summary>
        public bool SupportsFanControlEc { get; set; } = true;

        /// <summary>
        /// Whether direct EC-register CPU PL1/PL2 and GPU TGP power-limit writes (via
        /// PowerLimitController) are confirmed safe on this model. Defaults to false and is
        /// deliberately NOT tied to SupportsFanControlEc: that flag also gates real, working EC
        /// fan control on many boards, while PowerLimitController's EC_CPU_PL1/PL2/EC_GPU_TGP
        /// register addresses are explicitly documented as unconfirmed placeholders that vary
        /// per model ("EXAMPLE - varies by model!" in PowerLimitController.cs) and can, per that
        /// file's own warning, cause system instability. Reusing SupportsFanControlEc as the
        /// gate for this meant every board that didn't explicitly opt out got this unconfirmed,
        /// higher-risk write path attempted by default (found via GitHub #159's 8A44 field
        /// report). Only set true once a model's real PL1/PL2/GPU-TGP register addresses have
        /// been confirmed via datasheet or field-verified readback.
        /// </summary>
        public bool SupportsEcPowerLimits { get; set; } = false;

        /// <summary>Whether custom fan curves are supported.</summary>
        public bool SupportsFanCurves { get; set; } = true;
        
        /// <summary>Whether independent CPU/GPU fan curves are supported.</summary>
        public bool SupportsIndependentFanCurves { get; set; } = true;
        
        /// <summary>Whether RPM readback is available.</summary>
        public bool SupportsRpmReadback { get; set; } = true;

        /// <summary>
        /// EC RAM offsets of the fan tachometers, one per fan, each a 16-bit little-endian raw
        /// RPM value at <c>offset</c> / <c>offset + 1</c>. Null (the default) means no EC
        /// tachometer is known for this model and RPM comes from WMI, as before.
        ///
        /// Deliberately independent of <see cref="SupportsFanControlEc"/>. That flag gates EC
        /// *writes*; this is a read, and the two have different risk profiles and different
        /// evidence behind them - board 8D87 has EC fan control disabled and still has perfectly
        /// readable tachometers. Nothing here may be used to derive a write address.
        ///
        /// Why this exists: on boards where the V2 command GetFanRpmDirect (0x38) is refused,
        /// the only remaining RPM source is GetFanLevel x 100, which is the *commanded* level
        /// echoed back. Under BIOS-automatic fan control nothing has been commanded, so that
        /// reads 0 while the fans are physically turning - measured on 8D87 as 0 RPM reported
        /// against 2760 RPM actual. An estimate derived from a command can never verify that a
        /// command took effect; a tachometer can.
        ///
        /// Populate this only from a measured capture on the model in question. The legacy
        /// single-byte offsets (0x34/0x35, krpm units) are NOT a safe default: on 8D87 they land
        /// in the middle of the ASCII serial number and decode as a plausible-looking 6500 RPM.
        /// </summary>
        public ushort[]? EcFanTachometerOffsets { get; set; }
        
        /// <summary>Number of fan zones (typically 2: CPU + GPU).</summary>
        public int FanZoneCount { get; set; } = 2;
        
        /// <summary>Maximum fan speed percentage supported.</summary>
        public int MaxFanSpeedPercent { get; set; } = 100;

        /// <summary>
        /// Optional model-specific max fan level override (0-100). Null means auto-detect.
        /// </summary>
        public int? MaxFanLevel { get; set; }
        
        /// <summary>Minimum fan speed percentage (some models don't allow 0%).</summary>
        public int MinFanSpeedPercent { get; set; } = 0;
        
        // ═══════════════════════════════════════════════════════════════════════════════════
        // Performance Mode Capabilities
        // ═══════════════════════════════════════════════════════════════════════════════════
        
        /// <summary>Whether OEM performance modes are available.</summary>
        public bool SupportsPerformanceModes { get; set; } = true;

        /// <summary>
        /// True when this model needs the WMI thermal/performance policy write to hold OEM
        /// performance behavior if direct EC/MSR power-limit writes are unavailable.
        /// </summary>
        public bool AllowDecoupledWmiThermalPolicyFallback { get; set; } = false;

        /// <summary>
        /// Optional override for WMI V1 auto-mode floor clearing. Null follows the conservative
        /// profile default; true allows SetFanLevel(0,0) after Default/Auto handoff.
        /// </summary>
        public bool? AllowV1AutoModeFloorClear { get; set; }

        /// <summary>
        /// Optional model-specific override for how many low Max-mode telemetry checks must be
        /// observed before reasserting SetFanMax(true). Null uses the controller default.
        /// </summary>
        public int? MaxModeDropChecksBeforeReapply { get; set; }

        /// <summary>
        /// True on boards where WMI <c>GetFanLevel</c> answers with the level (0-55) the firmware
        /// is commanding right now and not with a tachometer reading. Under Max it ramps to a
        /// ceiling, and it is the only observable evidence of whether a hand-off back to the
        /// BIOS released the fans. The WMI controller therefore watches it after every
        /// Auto/Quiet hand-off that started at the maximum: the release is re-asserted, and only
        /// then reported, while the machine is cool - at running temperature the BIOS runs the
        /// fans near maximum by itself. Off by default: the evidence is from one board (8F1C).
        /// </summary>
        public bool ConfirmFanHandoffByLevelReadback { get; set; } = false;
        
        /// <summary>Available performance mode names.</summary>
        public string[] PerformanceModes { get; set; } = new[] { "Default", "Performance", "Cool" };
        
        /// <summary>Whether system throttling state can be read.</summary>
        public bool SupportsThrottleDetection { get; set; } = true;
        
        // ═══════════════════════════════════════════════════════════════════════════════════
        // GPU Capabilities
        // ═══════════════════════════════════════════════════════════════════════════════════
        
        /// <summary>Whether GPU MUX switch is present.</summary>
        public bool HasMuxSwitch { get; set; } = false;
        
        /// <summary>Whether GPU Power Boost control is available via WMI.</summary>
        public bool SupportsGpuPowerBoost { get; set; } = true;

        /// <summary>
        /// The board's firmware Auto under-cools in Performance mode and HP's own software supplies the missing curve
        /// (GitHub #189), so OmenCore may offer to run that curve. Default false: a board needs its factory tables
        /// (<see cref="FactoryFanCurve"/>) and a real-hardware check first. Still opt-in per user even where true.
        /// </summary>
        public bool SupportsAutomaticFanCurve { get; set; } = false;
        
        /// <summary>Whether GPU can be disabled entirely.</summary>
        public bool SupportsGpuDisable { get; set; } = false;
        
        /// <summary>Whether Advanced Optimus is supported.</summary>
        public bool SupportsAdvancedOptimus { get; set; } = false;
        
        // ═══════════════════════════════════════════════════════════════════════════════════
        // Lighting Capabilities
        // ═══════════════════════════════════════════════════════════════════════════════════
        
        /// <summary>Whether keyboard backlight is present.</summary>
        public bool HasKeyboardBacklight { get; set; } = true;
        
        /// <summary>Whether 4-zone RGB is supported.</summary>
        public bool HasFourZoneRgb { get; set; } = true;
        
        /// <summary>Whether per-key RGB is supported.</summary>
        public bool HasPerKeyRgb { get; set; } = false;
        
        /// <summary>Whether light bar is present (some OMEN models).</summary>
        public bool HasLightBar { get; set; } = false;
        
        /// <summary>Preferred lighting control method.</summary>
        public string PreferredLightingMethod { get; set; } = "WmiBios";
        
        // ═══════════════════════════════════════════════════════════════════════════════════
        // Undervolt/Power Capabilities
        // ═══════════════════════════════════════════════════════════════════════════════════
        
        /// <summary>Whether CPU undervolting is possible (not all Intel CPUs support it).</summary>
        public bool SupportsUndervolt { get; set; } = true;
        
        /// <summary>Whether TCC offset adjustment is available.</summary>
        public bool SupportsTccOffset { get; set; } = true;
        
        /// <summary>Whether power limit adjustment is available.</summary>
        public bool SupportsPowerLimits { get; set; } = true;
        
        // ═══════════════════════════════════════════════════════════════════════════════════
        // Other Capabilities
        // ═══════════════════════════════════════════════════════════════════════════════════
        
        /// <summary>Whether webcam kill switch is present.</summary>
        public bool HasWebcamKillSwitch { get; set; } = false;
        
        /// <summary>Whether network boost feature is available.</summary>
        public bool SupportsNetworkBoost { get; set; } = true;
        
        /// <summary>Whether overboost (extreme performance) mode exists.</summary>
        public bool SupportsOverboost { get; set; } = false;

        // ═══════════════════════════════════════════════════════════════════════════════════
        // Model-specific TDP overrides (null = use global config/default values)
        // These are used by PerformanceModeService to scale PL1/PL2/GPU limits correctly
        // for models whose firmware uses different power envelopes than the global defaults.
        // ═══════════════════════════════════════════════════════════════════════════════════

        /// <summary>CPU sustained PL1 watts for Performance mode. Null = use config default.</summary>
        public int? PerformanceCpuPl1Watts { get; set; }

        /// <summary>CPU boost PL2 watts for Performance mode. Null = use config default.</summary>
        public int? PerformanceCpuPl2Watts { get; set; }

        /// <summary>CPU sustained PL1 watts for Balanced mode. Null = use config default.</summary>
        public int? BalancedCpuPl1Watts { get; set; }

        /// <summary>CPU sustained PL1 watts for Eco/Quiet mode. Null = use config default.</summary>
        public int? EcoCpuPl1Watts { get; set; }

        /// <summary>GPU TGP watts for Performance mode. Null = use config default.</summary>
        public int? PerformanceGpuTgpWatts { get; set; }

        /// <summary>GPU TGP watts for Balanced mode. Null = use config default.</summary>
        public int? BalancedGpuTgpWatts { get; set; }

        /// <summary>Notes about this model's quirks or limitations.</summary>
        public string? Notes { get; set; }
        
        /// <summary>Whether this configuration has been verified by users.</summary>
        public bool UserVerified { get; set; } = false;
    }
    
    /// <summary>
    /// Database of known HP OMEN/Victus model capabilities.
    /// Built from reverse engineering and community reports.
    /// </summary>
    public static class ModelCapabilityDatabase
    {
        private static readonly Dictionary<string, ModelCapabilities> _knownModels = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _ambiguousProductIds = new(StringComparer.OrdinalIgnoreCase)
        {
            // HP reuses 8BB1 across OMEN 17 and Victus 15-fa1xxx boards, so the WMI
            // model name is required to select the safer capability profile.
            "8BB1",

            // HP reuses 8BCA across the OMEN 16 (2023) Intel wf0xxx SKU and an AMD xf0xxx
            // SKU on the same board/chassis design - GitHub #163 / Discord (Trirez), a Ryzen 7
            // 7840HS + RTX 4070 machine resolving to the Intel wf0xxx profile via exact
            // ProductId, with no way to control the keyboard because the resolved profile
            // doesn't match the real hardware. The WMI model NAME does differ between the two
            // ("16-wf0xxx" vs "16-xf0xxx"), even though HP's own baseboard/ProductId reporting
            // does not - see the 8BCA-AMD entry below.
            "8BCA"
        };
        
        /// <summary>
        /// Boards on HP's <c>Vibrance25C1</c> platform - the 2025 OMEN MAX family that shares one
        /// firmware base and one EC layout with <c>8D87</c>, the board that layout was reverse
        /// engineered on.
        ///
        /// This is a <b>scope list for raw EC offsets, not a capability claim.</b> Only 8D87 has been
        /// measured; the others are listed because they share the firmware, so an offset derived from
        /// 8D87 is plausible on them and definitely wrong off-platform. Anything that writes a raw EC
        /// offset derived from this platform should refuse to run on a board outside this list.
        ///
        /// Note that it is deliberately not a set of database entries: HP's own software gates power
        /// features on the runtime <c>Default 0x28</c> capability query rather than on board ID, and
        /// inventing three unmeasured profiles here would assert fan, RGB and MUX behaviour nobody
        /// has confirmed. Prefer <see cref="HpWmiBios.SystemDesignData"/> for capability; use this
        /// list only to bound raw-offset access.
        /// </summary>
        public static readonly IReadOnlyList<string> Vibrance25C1BoardIds = new[]
        {
            "8D87", // OMEN MAX 16-ak0xxx AMD - the measured board
            "8D88",
            "8DD5",
            "8DD6"
        };

        /// <summary>
        /// True when the board is on the <c>Vibrance25C1</c> platform. See
        /// <see cref="Vibrance25C1BoardIds"/> for what this does and does not license.
        /// </summary>
        public static bool IsVibrance25C1Board(string? productId) =>
            !string.IsNullOrWhiteSpace(productId) &&
            Vibrance25C1BoardIds.Contains(productId, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Default capabilities used when model is not in the database at all — no ProductId
        /// match, no WMI model-name pattern match, no family match either.
        ///
        /// GitHub #182 (board 8603, OMEN 17-cb0xxx, 2019-era i9-9880H + RTX 2080): this used to
        /// claim SupportsFanCurves/SupportsIndependentFanCurves/SupportsGpuPowerBoost/
        /// HasFourZoneRgb = true "so the app can still operate" — but those are write-capable,
        /// hardware-specific claims, not baseline operability. The reporter's own OmenMon probe
        /// showed the BIOS GetGpuPower() call failing outright ("Command not available") on this
        /// exact hardware, directly contradicting the "Supported" badge OmenCore was showing for
        /// GPU Power Boost. Same class of bug SupportsEcPowerLimits was already fixed for
        /// (GitHub #159) — an unconfirmed write path attempted by default on every board that
        /// didn't explicitly opt out, just for a different feature. Only the two things actually
        /// safe to assume for *any* HP OMEN/Victus laptop stay true here: basic WMI BIOS fan-mode
        /// switching and OEM performance profiles. Everything with its own write path (fan
        /// curves, EC fan control, GPU power boost, undervolt, TCC offset, direct power limits)
        /// defaults to false until a real board entry confirms it, same as every named entry in
        /// this file already does.
        /// </summary>
        public static ModelCapabilities DefaultCapabilities { get; } = new ModelCapabilities
        {
            ProductId = "DEFAULT",
            ModelName = "Unknown OMEN",
            ModelYear = 2023,
            Family = OmenModelFamily.Unknown,
            SupportsFanControlWmi = true,
            SupportsFanControlEc = false,
            SupportsFanCurves = false,
            SupportsIndependentFanCurves = false,
            SupportsRpmReadback = true,
            FanZoneCount = 2,
            SupportsPerformanceModes = true,
            PerformanceModes = new[] { "Default", "Performance", "Cool" },
            SupportsGpuPowerBoost = false,
            SupportsUndervolt = false,
            SupportsTccOffset = false,
            SupportsPowerLimits = false,
            HasKeyboardBacklight = true,
            HasFourZoneRgb = false,
            Notes = "Truly unrecognized model (no ProductId, name-pattern, or family match) - conservative defaults, most write-capable features hidden until this board is added to the database"
        };
        
        static ModelCapabilityDatabase()
        {
            InitializeDatabase();
        }
        
        private static void InitializeDatabase()
        {
            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN 15 Series (15.6" laptops, 2020-2021)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8A14",
                ModelName = "OMEN 15 (2020) Intel",
                ModelYear = 2020,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = true,
                Notes = "Well-tested model with full WMI BIOS support"
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8A15",
                ModelName = "OMEN 15 (2020) AMD",
                ModelYear = 2020,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = true,
                SupportsFanCurves = true,
                SupportsUndervolt = false, // AMD CPUs don't support Intel-style undervolting
                HasFourZoneRgb = true,
                UserVerified = true
            });

            // Discord report (2026-05-23): OMEN 15-dc1077tx / ProductId 8574.
            // This legacy board reports non-functional WMI BIOS command paths but reliable
            // EC fan control via PawnIO. Keep RGB conservative (backlight only) until
            // multi-zone behavior is field-verified for this exact ProductId.
            AddModel(new ModelCapabilities
            {
                ProductId = "8574",
                ModelName = "OMEN 15-dc1xxx (2019) Intel",
                ModelNamePattern = "15-dc1",
                ModelYear = 2019,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = true,
                SupportsRpmReadback = true,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = true,
                HasKeyboardBacklight = true,
                HasFourZoneRgb = false,
                SupportsUndervolt = true,
                SupportsTccOffset = false,
                SupportsPowerLimits = false,
                UserVerified = false,
                Notes = "Discord field report - OMEN 15-dc1077tx (ProductId 8574): WMI BIOS command path not functional, EC fan control and PawnIO undervolt runtime available; RGB kept conservative until exact keyboard protocol is verified."
            });

            // Discord field report (2026-06-15): OMEN by HP Laptop 15-dh0xxx / ProductId 8600.
            // v3.7.1 resolved this board through FAMILY_LEGACY, leaving fan modes barely effective
            // except Max and showing missing/stale telemetry when PawnIO was absent (CPU stuck near
            // 28C, CPU power 0W, fan RPM 0). Keep direct EC writes disabled until PawnIO-backed
            // readback proves the legacy register layout; route Quick Profiles through the OEM WMI
            // thermal-policy path as the safest exact-board first pass.
            AddModel(new ModelCapabilities
            {
                ProductId = "8600",
                ModelName = "OMEN 15-dh0xxx (2019) Intel",
                ModelNamePattern = "15-dh0",
                ModelYear = 2019,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = true,
                HasKeyboardBacklight = true,
                HasFourZoneRgb = false,
                SupportsUndervolt = true,
                SupportsPowerLimits = false,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "Discord wafflist 2026-06-15 - OMEN by HP Laptop 15-dh0xxx / ProductId 8600. Exact conservative legacy profile added after FAMILY_LEGACY fallback, barely-effective fan modes except Max, missing PawnIO, CPU temp stuck near 28C, CPU power 0W, and fan RPM 0. Direct EC writes and RPM readback remain disabled until PawnIO/readback validation confirms the board path; WMI thermal-policy fallback enabled for Quick Profiles."
            });

            // GitHub #120: HP OMEN Laptop 15-en0038ur (2020 AMD, Ryzen 7 4800H + RTX 2060)
            // Product/Baseboard ID 8787. Reporter confirmed WMI ColorTable lighting, accepted
            // basic fan commands, MUX, and GPU power controls; fan RPM readback still reports 0.
            AddModel(new ModelCapabilities
            {
                ProductId = "8787",
                ModelName = "OMEN 15-en0038ur (2020) AMD",
                ModelNamePattern = "15-en",
                ModelYear = 2020,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #120 - HP OMEN Laptop 15-en0038ur, ProductId 8787. Initial support from diagnostics; fan RPM readback remains pending verification."
            });

            // GitHub #239 (2026-10-28): OMEN 15-en0002AX, ProductId 8786, BIOS F.16, thermal policy V0, 4.5.0 export. It resolved
            // to the 8787 sibling by name pattern and inherited curves, MUX and GPU power boost that nothing here shows.
            // Measured: FanSetLevel returns code 46 and FanGetLevel code 45 on every call (the firmware has no direct level
            // control), SetFanMax is accepted but unverified. 4.5.0 sent the V1 mode bytes to this V0 firmware; 4.5.1 sends
            // the legacy ones, which is untested here.
            AddModel(new ModelCapabilities
            {
                ProductId = "8786",
                ModelName = "OMEN 15-en0002AX (2020) AMD",
                ModelYear = 2020,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #239 - OMEN 15-en0002AX, ProductId 8786, BIOS F.16, thermal policy V0, 4.5.0 export. Direct fan-level writes and reads are refused by the firmware (return codes 46 and 45), SetFanMax is accepted but unverified, so curves are off; Default/Performance/Cool use the legacy mode bytes from 4.5.1 (4.5.0 sent the V1 bytes), untested on this board. MUX and GPU boost are not claimed (the 8787 sibling's flags were being inherited)."
            });

            // GitHub #228 (korokhidup, 2026-10-12): OMEN 15-en1xxx, ProductId 88D1, Ryzen 5 5600H + RTX 3060 Laptop, BIOS F.30.
            // Until now it resolved by model name to the 8787 entry at Low confidence. Measured in the export: thermal policy V1,
            // software fan control supported, 2 fans, max level 55, level readback works, RPM is Estimated, keyboard topology
            // FourZoneWithoutNumpad (0x02). Not measured: MUX, GPU power boost, undervolt, any visible keyboard colour change.
            AddModel(new ModelCapabilities
            {
                ProductId = "88D1",
                ModelName = "OMEN 15-en1xxx (2021) AMD",
                ModelNamePattern = "15-en1",
                RequiredCpuVendor = CpuUndervoltProviderFactory.CpuVendor.AMD,
                ModelYear = 2021,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #228 (2026-10-12) - OMEN 15-en1xxx, ProductId 88D1 (Ryzen 5 5600H, RTX 3060 Laptop, BIOS F.30). Measured: thermal policy V1, software fan control supported, 2 fans, max level 55, level readback works, RPM Estimated, keyboard topology FourZoneWithoutNumpad. 2026-10-24 (4.5.0): Guided Fan Verification 6/6 (82/100, RPM still estimated from level) and the reporter confirms the keyboard colours visibly change, so keyboard RGB is field-confirmed; fans stay unverified. MUX, GPU boost and undervolt are not measured and left off. Previously borrowed the 8787 profile by model name."
            });

            // Discord field report (2026-06-12): OMEN Laptop 15-ek0xxx / ProductId 878C
            // (i7-10750H + GTX 1650 Ti). v3.7.1 resolved this board through FAMILY_LEGACY;
            // Quick Profile Performance/Balanced/Quiet left fans near 1900 RPM even at 99C,
            // while Custom -> Max could wake the coolers. Keep direct EC writes disabled and
            // route profile changes through the OEM WMI thermal-policy path until PL limits are
            // verified from readback logs.
            AddModel(new ModelCapabilities
            {
                ProductId = "878C",
                ModelName = "OMEN 15-ek0xxx (2020) Intel",
                ModelNamePattern = "15-ek0",
                ModelYear = 2020,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = true,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "Discord Sky 2026-06-12 - OMEN Laptop 15-ek0xxx / ProductId 878C, i7-10750H + GTX 1650 Ti. Exact conservative legacy WMI profile added after Performance/Balanced/Quiet left fans near low RPM at 99C while Custom Max worked; direct EC writes disabled and WMI thermal-policy fallback enabled pending PL1/PL2 readback validation."
            });

            // OMEN Laptop 15-ek0xxx, ProductId 878A (i7-10750H + RTX 2060, BIOS F.22). GitHub #218,
            // 4.4.0 export. Same chassis model as 878C above, which supplies the sibling flags. From
            // this export itself: WMI thermal policy V1, two fans, 55 levels, fan-mode writes accepted
            // (conservative handoff, non-strict readback), fan LEVEL readback works, fan RPM readback returned null (so no RPM
            // readback claimed). Not exercised, so left off: custom curves (no Guided Fan Verification
            // yet), MUX (WMI reports one) and GPU boost. RGB follows 878C: the firmware topology probe
            // answered "Normal", but a 2020 board can answer 0 simply because it predates the probe
            // (the keyboard-colour suppression rule is gated to 2021+ for exactly that reason).
            AddModel(new ModelCapabilities
            {
                ProductId = "878A",
                ModelName = "OMEN 15-ek0xxx (2020) Intel (RTX 2060)",
                ModelNamePattern = "15-ek0",
                ModelYear = 2020,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "GitHub #218 - OMEN Laptop 15-ek0xxx, ProductId 878A, i7-10750H + RTX 2060, BIOS F.22, SKU 12C19UA. WMI V1, two fans, 55 levels; fan-mode writes accepted and fan level readback works (mode readback is non-strict), RPM readback null. Curves, MUX, GPU boost and undervolt unexercised. Flags otherwise mirror sibling 878C. 4.5.0 export (#218, 2026-10-24): SetFanLevel is refused by this firmware (return code 46 at levels 16 and 33) while SetFanMax and fan-mode writes succeed, so direct per-level fan control is not available here and Guided Fan Verification cannot pass; the reporter says the keyboard has a single fixed bright-red backlight (no colour zones), consistent with the topology probe answering Normal. Both recorded as evidence; flags unchanged."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "88D2",
                ModelName = "OMEN by HP Laptop 15z-en100 (2021) AMD",
                ModelNamePattern = "15z-en100",
                ModelYear = 2021,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #132/#146 - ProductId 88D2 / 15z-en100. Conservative legacy WMI V1 profile; direct EC writes disabled and independent curves held off pending field verification. #146 separately reports fans stuck at 100% until an OmenCore restart clears it - not a capability-flag issue, needs a diagnostics export captured during the actual stuck state to trace further."
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8BAD",
                ModelName = "OMEN 15/17 (2021) Intel",
                ModelYear = 2021,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasFourZoneRgb = true,
                UserVerified = true,
                Notes = "Discord report on an OMEN 17 CK-2013nl - this ProductId is shared across the 15\" and 17\" 2021 Intel chassis (KeyboardModelDatabase's own 8BAD entry already correctly says \"OMEN 15/17 (2021-2023) Intel\"; this capability entry's ModelName said only \"OMEN 15\", misidentifying a real 17\" owner's laptop). Renamed to match; no capability flags changed."
            });
            
            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN 16 Series (16.1" laptops, 2021+)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8BAF",
                ModelName = "OMEN 16 (2021) Intel",
                ModelYear = 2021,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = true
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8BB0",
                ModelName = "OMEN 16 (2021) AMD",
                ModelYear = 2021,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                UserVerified = true
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8CD0",
                ModelName = "OMEN 16 (2022) Intel",
                ModelYear = 2022,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                SupportsAdvancedOptimus = true,
                HasFourZoneRgb = true,
                UserVerified = true
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8CD1",
                ModelName = "OMEN 16 (2022) AMD",
                ModelYear = 2022,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsUndervolt = false,
                SupportsAdvancedOptimus = true,
                HasFourZoneRgb = true,
                UserVerified = true
            });

            // OMEN 16 (2022) - n0xxx series (AMD)
            // GitHub Issue #112: Product ID 8A44 missing from capability database.
            AddModel(new ModelCapabilities
            {
                ProductId = "8A44",
                ModelName = "OMEN 16 (2022) n0xxx AMD",
                ModelNamePattern = "16-n0",
                ModelYear = 2022,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "GitHub #112 — OMEN 16-n0xxx. Capabilities inferred from adjacent OMEN 16 generations; needs user verification."
            });

            // OMEN 16 (2022) - n0xxx series (AMD) Hades board variant
            // GitHub Issue #121 report: Product ID 8A43 was being inferred through 8A44 pattern fallback.
            AddModel(new ModelCapabilities
            {
                ProductId = "8A43",
                ModelName = "OMEN 16 (2022) n0xxx AMD",
                ModelYear = 2022,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 60,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "GitHub #121 / Discord 2026-05-25 — Hades 8A43 exact ProductId profile added to avoid model-name-pattern inference. HP serial lookup reports OMEN Gaming Laptop 16-n0002ni / 6G103EA. Fan diagnostics show practical V1 ceiling near level 60 (GPU ~60, CPU ~58), so max fan level override is set to 60 for safer verification/normalization."
            });

            // OMEN 16 (2022) - k0xxx series (Intel Alder Lake i7-12700H + RTX 3060 Laptop GPU, Board 8A4D, BIOS F.29)
            // Hendricks board variant. Thermal policy V1, 2 fans, max fan level 55.
            AddModel(new ModelCapabilities
            {
                ProductId = "8A4D",
                ModelName = "OMEN by HP Gaming Laptop 16-k0xxx",
                ModelNamePattern = "16-k0",
                ModelYear = 2022,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                SupportsPerformanceModes = true,
                PerformanceModes = new[] { "Default", "Performance", "Cool" },
                AllowDecoupledWmiThermalPolicyFallback = false,
                UserVerified = false,
                Notes = "HP OMEN Gaming Laptop 16-k0xxx (8A4D), Intel i7-12700H + RTX 3060 Laptop GPU, BIOS F.29. Thermal policy V1, 2 fans, max fan level 55, WMI BIOS fan control with level readback (RPM estimated from level to prevent null-readback errors), 4-zone RGB keyboard backlight. MUX switch, GPU Power Boost, and independent fan curves set to false pending switch and tachometer readback evidence."
            });
            
            // OMEN 16 (2023) - wf series
            // 8BCA is ambiguous (see _ambiguousProductIds) - this entry is only reached when
            // the WMI model name does NOT match the "16-xf0" pattern below.
            AddModel(new ModelCapabilities
            {
                ProductId = "8BCA",
                ModelName = "OMEN 16 (2023) wf0xxx Intel",
                ModelYear = 2023,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = true
            });

            // OMEN 16 (2023) - xf0xxx AMD variant, sharing ProductId 8BCA with the wf0xxx
            // Intel SKU above (GitHub #163 / Discord report, Trirez: HP OMEN 16 XF0079AX,
            // Ryzen 7 7840HS + RTX 4070). Same board/chassis, same ProductId per HP's own
            // baseboard reporting, but a different WMI model name ("16-xf0xxx" vs "16-wf0xxx")
            // - which is what GetPreferredCapabilities uses to pick this entry once 8BCA is
            // marked ambiguous, the same mechanism already used for 8BB1/Victus 15-fa1xxx.
            //
            // Capabilities here are the Intel sibling's chassis-level defaults (fan control
            // method, MUX, four-zone RGB) rather than a guess - these are EC/WMI features of
            // the shared board design, not CPU-vendor-dependent. SupportsUndervolt is the one
            // deliberately different: false, because this part has no Intel MSR undervolt path
            // (matches every other AMD entry in this database). UserVerified stays false since
            // only the WMI model name and CPU/GPU pairing are confirmed so far - the keyboard
            // and MUX behavior on this specific variant haven't been independently checked.
            AddModel(new ModelCapabilities
            {
                ProductId = "8BCA-AMD",
                ModelName = "OMEN 16 (2023) xf0xxx AMD",
                ModelNamePattern = "16-xf0",
                ModelYear = 2023,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #163 — HP OMEN 16 XF0079AX (Ryzen 7 7840HS + RTX 4070), ProductId 8BCA shared with the wf0xxx Intel SKU. Disambiguated by WMI model name (16-xf0xxx). Capabilities carried over from the wf0xxx sibling (same board/chassis) except SupportsUndervolt=false (AMD, no Intel MSR path); not yet independently confirmed on this specific variant."
            });

            // OMEN 16 (2024) - wf1 series (Intel) — Issue #68: ProductId 8BAB, Board 8C78, BIOS F.29
            // Same WMI fan control path as wf0xxx (8BCA). V2 percentage-based fan levels.
            AddModel(new ModelCapabilities
            {
                ProductId = "8BAB",
                ModelName = "OMEN 16 (2024) wf1xxx Intel",
                ModelNamePattern = "16-wf1",
                ModelYear = 2024,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 100,          // V2 percentage-based (same generation as wf0xxx)
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "OMEN 16-wf1xxx (2024 Intel) — Board 8C78. Added for Issue #68. Set UserVerified=true after community confirmation."
            });

            // OMEN 16-WF1015ns / 9U8J3EA (2024 Intel) — ProductId 8C76, System SKU CND4311VNJ
            // Discord field report + logs (2026-05-04): i9-14900HX + RTX 4080 Laptop GPU,
            // BIOS F.19, WMI Thermal Policy V1, 2 fans, classic MaxFanLevel=55, 4-zone RGB,
            // MUX + GPU Power Boost available. Exact ProductId entry avoids low-confidence
            // model-name inference and prevents the wrong sibling assumptions (8BAB V2/100-level).
            AddModel(new ModelCapabilities
            {
                ProductId = "8C76",
                ModelName = "OMEN 16 (2024) wf1xxx Intel",
                ModelNamePattern = "16-wf1",
                ModelYear = 2024,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "Discord HUrON / HP OMEN 16-WF1015ns 9U8J3EA — ProductId 8C76, i9-14900HX + RTX 4080, BIOS F.19, WMI V1/classic 55-level fan control. Exact entry replaces low-confidence inferred sibling match."
            });

            // OMEN 16-wf1xxx (2024 Intel) — ProductId 8C77, crash report (2026-07): FileNotFoundException
            // on Custom Fan Curve tab ~6 s after applying Quiet mode. Reporter: OMEN 16 (2024), BIOS F.19,
            // Intel. Same BIOS and model-name family as confirmed 8C76 sibling (i9-14900HX, V1 WMI/55-level).
            // Without this exact entry the DB fell through to the 8BAB pattern match (V2, MaxFanLevel=100),
            // sending 100-point percentage commands to a V1 WMI stack — mismatch that likely caused the crash.
            // Profile is deliberately conservative (mirrors 8C76); set UserVerified=true after confirmation.
            AddModel(new ModelCapabilities
            {
                ProductId = "8C77",
                ModelName = "OMEN 16 (2024) wf1xxx Intel",
                ModelNamePattern = "16-wf1",
                ModelYear = 2024,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "OMEN 16-wf1xxx (2024 Intel) — ProductId 8C77, BIOS F.19. Crash report 2026-07: FileNotFoundException on Custom Fan Curve/Quiet mode (8BAB V2 mismatch). Profile mirrors confirmed 8C76 sibling; V1 WMI 55-level fan control."
            });

            // OMEN 16-wd0xxx (2023 Intel) — ProductId 8BA9. Discord report 2026-09-02 (GHOST):
            // i7-13620H + RTX 4060 Laptop GPU, 16GB DDR5-5200. Diagnostics bundle confirmed via
            // live capability probe (not just this AddModel entry): WMI BIOS fan control (2 fans,
            // classic 55-level range, Thermal Policy V1, SW fan control + BIOS OC both true per
            // system-design readout), MUX switch available via WMI BIOS, GPU Power Boost available
            // via WMI BIOS, 4-zone RGB (FourZoneWithoutNumpad topology), Intel undervolt runtime-
            // ready via PawnIO. Previously resolved only as "Unknown OMEN16 Model" via the (already
            // conservative, see GitHub #182 fix above) family fallback — this exact entry replaces
            // that with a named identity and the same conservative-until-verified flags. Not a
            // capability change: every flag here mirrors what the live probe already granted this
            // board every session; this only fixes the "Model Not Yet Field-Confirmed"/family-
            // fallback identity, not any functional gap. Not from a full field-validation-script
            // pass (no Direct/curve/RGB-color test log attached) — UserVerified stays false.
            AddModel(new ModelCapabilities
            {
                ProductId = "8BA9",
                ModelName = "OMEN 16-wd0xxx (2023) Intel",
                ModelNamePattern = "16-wd0",
                ModelYear = 2023,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "Discord GHOST 2026-09-02 — HP OMEN by HP Gaming Laptop 16-wd0xxx, ProductId 8BA9, i7-13620H + RTX 4060. Exact entry replaces low-confidence OMEN16 family fallback with a named, still-conservative identity; flags mirror what the live capability probe already confirmed each session."
            });

            // OMEN 16 (2024) - xf series
            AddModel(new ModelCapabilities
            {
                ProductId = "8B2J",
                ModelName = "OMEN 16 (2024) xf0xxx Intel",
                ModelYear = 2024,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                SupportsOverboost = true,
                HasFourZoneRgb = true,
                Notes = "2024 model - may have WMI quirks on older BIOS versions"
            });
            
            // OMEN 16 (2024) - xd series (AMD)
            // Community report: Product ID 8BCD, RTX 4050 + AMD Radeon iGPU
            // V1 ThermalPolicy, 2 fans, WMI fan control works.
            // Field validation indicates fan-level ceiling reaches 63 (~6300 RPM).
            AddModel(new ModelCapabilities
            {
                ProductId = "8BCD",
                ModelName = "OMEN 16 (2024) xd0xxx AMD",
                ModelNamePattern = "16-xd0", // For model name matching "OMEN 16-xd0xxx"
                ModelYear = 2024,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                MaxFanLevel = 63,
                SupportsPerformanceModes = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                AllowV1AutoModeFloorClear = true,
                UserVerified = false,
                Notes = "Discord 2026-05-20 + field follow-up 2026-05-29; Discord 2026-06-05/06 - OMEN 16-xd0xxx / ProductId 8BCD (Ryzen + RTX 4050). V1 WMI fan control with practical fan-level ceiling near 63 (~6300 RPM); direct EC and independent curves disabled pending register-layout validation. V1 auto-mode floor clear is enabled to release stale manual fan floors after load/profile handoff."
            });
            
            // OMEN 16 (2025) - ap0xxx series (AMD Ryzen AI + RTX 50-series)
            // Community report: Product ID 8D24, AMD Ryzen AI 9 365 + RTX 5060 Laptop GPU
            // BIOS F.11, V1 ThermalPolicy, MaxFanLevel=55, 2 fans, Secure Boot enabled
            // PawnIO: found in registry but driver init needs reboot after first install
            AddModel(new ModelCapabilities
            {
                ProductId = "8D24",
                ModelName = "OMEN 16 (2025) ap0xxx AMD",
                ModelNamePattern = "16-ap0",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false, // EC layout unverified on this generation
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = false, // AMD Ryzen AI — no Intel MSR undervolt
                UserVerified = false,
                Notes = "2025 AMD model (Ryzen AI 9 365 + RTX 5060). V1 fan control, MaxFanLevel=55. PawnIO requires reboot after first install to activate driver."
            });

            // OMEN 16 (2025) - ap0xxx AMD, alternate board/ProductId reported by RC1 testers.
            // Community reports cover multiple configurations on this board: Ryzen AI 9 365 + RTX 5060,
            // and Ryzen 9 8940HX + RTX 5060 (system SKU BP1Q1UA#ABA). 1H85430PWY is the latter
            // system's ComputerSystemProduct.IdentifyingNumber, not its support product SKU.
            AddModel(new ModelCapabilities
            {
                ProductId = "8E35",
                ModelName = "OMEN 16 (2025) ap0xxx AMD",
                ModelNamePattern = "16-ap0",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = true,
                Notes = "Community reports: OMEN Gaming Laptop 16-ap0xxx / ProductId 8E35, including Ryzen AI 9 365 + RTX 5060 and Ryzen 9 8940HX + RTX 5060 (system SKU BP1Q1UA#ABA; system product identifying number 1H85430PWY). Same WMI V1 fan profile as 8D24; EC direct remains disabled until validated. GitHub #195 ran a controlled Quiet-vs-Performance test confirming Direct EC writes are disabled AND the WMI thermal-policy fallback was not attempted (AllowDecoupledWmiThermalPolicyFallback was off), matching a 0.0 W CPU package power difference between modes - Performance mode was doing nothing on this board. Enabled here so Performance mode has a path to actually change anything; narrowly conditioned in PerformanceModeService on EC limits being unavailable, so it can't override a working EC path. Field follow-up on 4.4.0 (#195, 2026-09-25): five alternating Balanced/Performance segments during gameplay with LibreHardwareMonitor as an independent reader - Balanced package power plateaued at ~66-72 W max, Performance peaked at 78-80 W with ~+3.5 W average and higher temps, versus 0.0 W difference before this flag. Supports a real effect; exact firmware limit values still unread (RyzenAdj could not initialize), so UserVerified stays false. Follow-up 2026-09-27 (#195, ZenMaster PM-table readback, 187/187 samples over ~2 h of gaming): Balanced held STAPM/fast/slow at 75/75/65 W in every sample; Performance is the only mode that ever reached 80/80/80 W, alternating with 75/75/65 every ~20 s to a few minutes with no OmenCore writes in between and no clear temperature link, i.e. a firmware-side governor. Direct evidence the fallback unlocks the higher limit set. Guided Fan Verification + RGB 2026-09-27 (#195): level writes verified at 30%/60% on both fans with audible response; four-zone ColorTable red/green/blue/yellow confirmed by eye and restored. 100% plateaued at level 48/55 under SetFanMax on a build predating the direct-level fallback - the one item left before UserVerified. 4.5.0 re-run (#237, 2026-10-29, second board): Guided Fan Verification 6/6 (77/100) with the 100% steps treated as the firmware ceiling (CPU 48/55, GPU 51/55) and the reporter hearing every step including the GPU fan at 60%, which closes that item; UserVerified is now true."
            });

            // OMEN 16 (2025) - ap0xxx AMD, lower CPU/GPU tier of the same board family.
            // GitHub Issue #188: ProductId 8D26, SKU 5CD5399MYY, AMD Ryzen AI 7 350 + Radeon 860M
            // iGPU + RTX 5070 Laptop dGPU, BIOS F.13. Was falling back to 8D24 via model-name
            // pattern match (Low confidence, "Model Not Yet Field-Confirmed" banner); reporter
            // confirms hardware already works correctly under that fallback, so this gives it an
            // exact-match entry with the same capabilities rather than continuing to rely on the
            // fuzzy family/name-pattern fallback for a board that's now been identified directly.
            AddModel(new ModelCapabilities
            {
                ProductId = "8D26",
                ModelName = "OMEN 16 (2025) ap0xxx AMD",
                ModelNamePattern = "16-ap0",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #188 - OMEN Gaming Laptop 16-ap0xxx / ProductId 8D26 / SKU 5CD5399MYY (Ryzen AI 7 350 + Radeon 860M iGPU + RTX 5070). Same WMI V1 fan profile as 8D24; reporter confirms hardware already works correctly under that fallback. EC direct remains disabled until validated. GPU Power Boost is not confirmed on this board: #188 did not test it, and the Ohman project reports that OGH's own log on 8D26 sends only the performance mode with no GPU power gain (third-party, not checked by us)."
            });

            // OMEN 16 (2024) - am0xxx series (AMD Ryzen 7/8xxx + discrete GPU)
            // GitHub Issue #111: ProductId 8D2F, WMI model "OMEN Gaming Laptop 16-am0xxx"
            // Falls back to OMEN16 family defaults without a specific entry — add to give accurate capabilities.
            AddModel(new ModelCapabilities
            {
                ProductId = "8D2F",
                ModelName = "OMEN 16-am0xxx (8D2F)",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                AllowDecoupledWmiThermalPolicyFallback = true,
                AllowV1AutoModeFloorClear = true,
                UserVerified = true,
                Notes = "GitHub #111 / Discord 2026-05-20 and 2026-05-21; Discord 2026-06-02 follow-up - OMEN Gaming Laptop 16-am0xxx, ProductId 8D2F. Exact board identity confirmed; product ID has appeared across AMD and Intel Core Ultra variants, so direct EC fan writes and independent curves remain disabled. WMI V1 fan/profile control is retained, WMI thermal-policy fallback is enabled for performance modes when EC/MSR power-limit writes are unavailable, and V1 auto-mode floor clear is enabled to let fans ramp down after load.",
            });

            // OMEN 16-am2xxx (2025, HyperX OMEN 16) - board 8F1C.
            // Field logs 2026-11-27 and 2026-12-03/04 (OmenCore 5.0.3, BIOS F.06): thermal
            // policy V1, MaxFanLevel 55, 2 fans, WMI fan control, RPM readback null. The owner
            // reports the fans staying at maximum after Max -> Auto/Quiet. What the logs show:
            //  - every command is accepted (2026-12-04 04:45:51: SetFanMax(false), Default and
            //    the level hint all succeeded within 0.2 s);
            //  - GetFanLevel answers with the level the firmware commands now, not with a
            //    tachometer: under Max it ramps 37 (7 s) -> 47 (11 s) -> 50 (15 s) and stays
            //    there (2026-11-27 18:41:31), and the readback does not simply hold the last
            //    write (33 written at 18:41:11, read back 28 after 7 s, then 16), so the UI
            //    speed (level x 100) is an estimate;
            //  - the level needs seconds to leave the maximum after an accepted hand-off: 43
            //    was read 4.4 s after one (2026-12-04 04:46:26.4) and the level was below 40
            //    seventeen seconds after another, so the fans are still audible right after the
            //    mode changes;
            //  - the one sustained wrong state on record was written by OmenCore itself: 16 s
            //    after a 98 C emergency the thermal release restored a stale 40 % and the
            //    keepalive repeated it every 20 s (2026-11-27 20:56:35). The release now
            //    restores the selection that is current.
            // No refused command is on record. The firmware Max flag (0x26) reads clear in
            // auto, and EC[0x62] reads 0x07 in auto, so it is not the legacy BIOS-control
            // toggle. Hand-offs are watched by level readback while the machine is cool
            // (ConfirmFanHandoffByLevelReadback).
            // The V1 floor clear (SetFanLevel(0, 0)) stays off, as it was in every field log:
            // a level written without the countdown extension does not hold on this board (33
            // written at 2026-11-27 18:41:11, read back 16 within 11 s), so the level-20 hint
            // of the hand-off leaves nothing to clear, and the write itself has no record here.
            // Everything else stays conservative until a field report confirms it: no direct EC
            // fan writes, no custom curves, no undervolt, no per-key RGB, no MUX.
            AddModel(new ModelCapabilities
            {
                ProductId = "8F1C",
                ModelName = "OMEN 16-am2xxx (8F1C)",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = false,
                SupportsUndervolt = false,
                SupportsTccOffset = false,
                SupportsPowerLimits = false,
                ConfirmFanHandoffByLevelReadback = true,
                UserVerified = false,
                Notes = "Field logs 2026-11-27 and 2026-12-03/04 (board 8F1C, 5.0.3, BIOS F.06, HyperX OMEN Gaming Laptop 16-am2xxx): WMI V1 fan control, MaxFanLevel 55, 2 fans, RPM readback null, 4-zone ColorTable keyboard, GPU Power Boost available via EC. The owner reports the fans staying at maximum after Max -> Auto/Quiet. Every command in the logs was accepted. GetFanLevel answers with the level the firmware commands now (it ramps to 50-52 under Max), so the displayed speed (level x 100) is an estimate, and the level needs several seconds to leave the maximum after a hand-off. The thermal release used to restore a stale manual 40% after an emergency; it now restores the current selection. Hand-offs back to the BIOS are watched by level readback while the machine is cool (ConfirmFanHandoffByLevelReadback). EC[0x62] reads 0x07 in auto, so it is not the legacy BIOS-control toggle here; no EC register writes are made. Performance modes still report 'nothing was applied (Direct EC writes disabled)' and the decoupled WMI thermal-policy fallback stays off (unverified). Direct EC fan writes, curves, undervolt and per-key RGB remain disabled pending a field report.",
            });

            // OMEN 16-ae0xxx (2025 Intel HX) - board 8CC0. GitHub Issue #204: OMEN Gaming Laptop
            // 16-ae0xxx, i7-14650HX, BIOS F.19, SKU CND4160KXF, thermal policy V1 with the firmware's
            // software-fan-control bit set. Was resolving via OMEN16 family fallback (Low confidence),
            // whose log showed "Performance mode: nothing was applied (Direct EC writes disabled)".
            // Flags follow the same-generation, same-thermal-policy 8D2F entry (verified) where the
            // WMI thermal-policy fallback is what actually makes Performance take effect, but stay
            // conservative everywhere else: fan curves, GPU boost and RGB zone layout are not
            // claimed until a diagnostics run shows them working on this board.
            AddModel(new ModelCapabilities
            {
                ProductId = "8CC0",
                ModelName = "OMEN 16-ae0xxx (8CC0)",
                ModelNamePattern = "16-ae0",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "GitHub #204 - OMEN 16-ae0xxx, ProductId 8CC0, i7-14650HX + RTX 4060, BIOS F.19. Exact identity replaces OMEN16 family fallback. WMI fan/profile control retained (fans reached ~5800/6100 RPM in Performance in the reporter's bundle); WMI thermal-policy fallback enabled so Performance mode isn't a no-op when direct EC writes are unavailable, mirroring same-generation 8D2F. Fan curves, GPU boost and undervolt remain unclaimed pending a real verification run."
            });

            // OMEN 16 (2025) - am0xxx Intel Core Ultra H + RTX 50-series
            // GitHub Issue #124: HP Omen 16-am0168ng (Core Ultra 7-255H + RTX 5070)
            // reports broad model fallback / erratic fans when ProductId is not yet known.
            AddModel(new ModelCapabilities
            {
                ProductId = "am0xxx_intel_2025_unverified",
                ModelName = "OMEN 16 (2025) am0xxx Intel Core Ultra",
                ModelNamePattern = "16-am0",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "GitHub #124 - OMEN Gaming Laptop 16-am0168ng / 16-am0xxx (Intel Core Ultra 7-255H + RTX 5070). ProductId pending; direct EC writes disabled until real hardware confirms register layout. WMI thermal-policy fallback is enabled for performance modes when direct EC/MSR power-limit writes are unavailable. 2026-11-30: owner reports on the Ohman project (P4R1H/Ohman #25, #136) show board 8D3F for a 16-am0xxx with an i9-14900HX (not only Core Ultra), BIOS F.14: thermal policy V1, software fan control yes, 2 fans, four-zone lighting, graphics modes iGPU only, Discrete and Advanced Optimus. Consistent with this profile; 8D3F resolves here by model name."
            });

            // OMEN 16 (2025) - am1xxx series (Intel i9-14900HX + RTX 5070 Ti and similar)
            // Community report: OmenCore Performance mode applies 55W (Balanced level) instead of
            // 90W sustained PL1. Model falls back to global defaults which lack the 90W PL1 for
            // this generation. Product ID not yet confirmed — matched via ModelNamePattern until a
            // user reports their Product ID via the diagnostics screen.
            // Roadmap #26.
            AddModel(new ModelCapabilities
            {
                ProductId = "am1xxx_unverified",
                ModelName = "OMEN 16 (2025) am1xxx Intel",
                ModelNamePattern = "16-am1",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = true, // Intel i9-14900HX supports MSR undervolt
                // Model-aware TDP overrides (from OGH reference: 90W PL1 / 130W PL2 for Performance)
                PerformanceCpuPl1Watts = 90,
                PerformanceCpuPl2Watts = 130,
                BalancedCpuPl1Watts = 55,
                PerformanceGpuTgpWatts = 150,
                BalancedGpuTgpWatts = 115,
                UserVerified = false,
                Notes = "Roadmap #26 — OMEN Gaming Laptop 16-am1xxx (2025 Intel, i9-14900HX + RTX 5070 Ti). " +
                        "ProductId pending community confirmation. Performance mode TDP = 90W PL1 / 130W PL2 " +
                        "per OGH reference behaviour. Set UserVerified=true once Product ID confirmed. " +
                    "2026-11-30: owner reports on the Ohman project (P4R1H/Ohman #52, #130) show board 8E71 for a " +
                    "16-am1xxx (i9-14900HX, BIOS F.05/F.07): thermal policy V1, software fan control yes, 2 fans, fan table " +
                    "top level 52, keyboard type 1 (four zones), graphics modes iGPU only, Discrete and Advanced Optimus. " +
                    "That owner found GPU power (Base/Boost/Max) had no effect there, so GPU Power Boost is unconfirmed on 8E71."
            });

            // OMEN Slim 16 (2025) - an0xxx series
            // GitHub Issue #145: ProductId 8D40, WMI model "OMEN Slim Gaming Laptop 16-an0xxx",
            // SKU 1H85302L6K. Falls back to broad OMEN16 family defaults without a specific entry.
            // "Slim" is a new, thinner chassis line not previously seen in this database — do not
            // assume it shares EC register layout, MUX switch, GPU TGP boost range, undervolt
            // support, or keyboard RGB surface with the standard-chassis 16-ap0/am0 siblings just
            // because it shares the same 2025 WMI command generation. Reporter confirms core WMI
            // fan/profile control already works via family fallback, so that much is shared.
            AddModel(new ModelCapabilities
            {
                ProductId = "8D40",
                ModelName = "OMEN Slim 16 (2025) an0xxx",
                ModelNamePattern = "16-an0",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = false, // Keyboard/RGB surface unconfirmed on this new thin chassis
                SupportsUndervolt = false, // CPU vendor/model not yet confirmed
                UserVerified = false,
                Notes = "GitHub #145 - OMEN Slim Gaming Laptop 16-an0xxx, ProductId 8D40, SKU 1H85302L6K. Exact conservative profile: WMI V1 fan/profile control retained (matches working family-fallback behavior), direct EC writes and independent curves disabled pending register-layout evidence, MUX/RGB/undervolt left unclaimed until this new thin-chassis line's hardware surface is confirmed. Reported Battery Care (Charge Limit) WMI failure and Performance-mode persistence are tracked separately — see 3.8.1-BUG-REPORTS.md."
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN MAX Series (2025+ flagship models)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            // OMEN MAX 16 (2025) - ah0xxx series - Intel Core Ultra 9 275HX + RTX 5080/5090
            // GitHub Issue #61: Model not in database
            // GitHub Issue #60: EC registers have different layout on 2025 Max models!
            // Direct EC access causes EC panic (caps lock blinking) - use WMI only.
            AddModel(new ModelCapabilities
            {
                ProductId = "8D41",
                ModelName = "OMEN MAX 16 (2025) ah0xxx Intel",
                ModelNamePattern = "16-ah0", // For model name matching "OMEN MAX Gaming Laptop 16-ah0xxx"
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false, // EC registers have different layout! Writing causes EC panic.
                SupportsFanCurves = false, // No direct fan speed control via EC - uses ACPI platform_profile
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = true,
                FanZoneCount = 2,
                MaxFanLevel = 100,
                SupportsPerformanceModes = true,
                AllowDecoupledWmiThermalPolicyFallback = true,
                MaxModeDropChecksBeforeReapply = 1,
                PerformanceModes = new[] { "Default", "Performance", "Cool" },
                HasMuxSwitch = true, // Advanced Optimus / MUX switch available
                SupportsGpuPowerBoost = true, // RTX 50-series MAX configs support GPU Power Boost/PPAB paths
                SupportsAdvancedOptimus = true,
                HasKeyboardBacklight = true,
                HasFourZoneRgb = true, // 4-zone RGB keyboard
                HasPerKeyRgb = true,
                SupportsUndervolt = true, // Intel Core Ultra 9 275HX
                SupportsOverboost = true,
                UserVerified = true,
                Notes = "OMEN MAX Gaming Laptop 16-ah0xxx (2025) - Intel Core Ultra 9 275HX + RTX 5080/5090 variants. " +
                       "WARNING: EC registers have completely different layout than legacy OMEN models. " +
                       "Writing to legacy EC addresses (0x34, 0x62, etc.) corrupts EC state and causes " +
                       "caps lock blinking panic. Use WMI/ACPI platform_profile only. " +
                       "V2 fan commands forced. WMI thermal-policy fallback is enabled so Quick Profiles can hold OEM performance behavior when direct EC/MSR limits report unavailable. " +
                       "Discord 2026-06-07 v3.7.1 log shows Max mode levels repeatedly dropping under firmware control; use aggressive one-sample Max reassertion while staying on WMI-only paths."
            });
            
            // OMEN MAX 16t (2025) - 16t-ah000 variant - Intel Core Ultra 7 255HX + RTX 5070 Ti
            // GitHub Issue #60: Direct EC access causes EC panic
            // User confirmed ACPI platform_profile and hp-wmi hwmon pwm_enable work.
            AddModel(new ModelCapabilities
            {
                ProductId = "8D42", // Placeholder - actual product ID may differ
                ModelName = "OMEN MAX 16t (2025) ah000 Intel",
                ModelNamePattern = "16t-ah0", // For model name matching "OMEN MAX Gaming Laptop 16t-ah000"
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false, // EC registers have different layout! Writing causes EC panic.
                SupportsFanCurves = false, // No direct fan speed control - uses ACPI platform_profile
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = true,
                FanZoneCount = 2,
                MaxFanLevel = 100,
                MaxModeDropChecksBeforeReapply = 1,
                SupportsPerformanceModes = true,
                AllowDecoupledWmiThermalPolicyFallback = true,
                PerformanceModes = new[] { "Default", "Performance", "Cool" },
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                SupportsAdvancedOptimus = true,
                HasKeyboardBacklight = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = true,
                SupportsOverboost = true,
                UserVerified = true,
                Notes = "OMEN MAX Gaming Laptop 16t-ah000 (2025) - Intel Core Ultra 7 255HX + RTX 5070 Ti. " +
                       "EC register layout incompatible with legacy addresses. Use ACPI platform_profile " +
                       "(low-power/balanced/performance) and hp-wmi hwmon pwm_enable (0=full,2=auto) for fan control."
            });

            // OMEN MAX 16 (ak0003nr) - reported by user (AMD HX 375 + RTX 5080)
            // Newer MAX models use WMI ThermalPolicy V2 and incompatible EC register layout.
            AddModel(new ModelCapabilities
            {
                ProductId = "AK0003NR",
                ModelName = "OMEN MAX 16 (ak0003nr) AMD",
                ModelNamePattern = "max 16 ak0",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false, // EC register layout incompatible — prefer WMI V2/ACPI platform_profile
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = true,
                FanZoneCount = 2,
                MaxFanLevel = 100,
                SupportsPerformanceModes = true,
                PerformanceModes = new[] { "Default", "Performance", "Cool", "L5P" },
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                SupportsAdvancedOptimus = true,
                HasKeyboardBacklight = true,
                // False, corrected from an inherited true. This entry's ModelNamePattern
                // ("max 16 ak0") matches the same AMD OMEN MAX 16 hardware as the 8D87 entry
                // below, where the keyboard topology probe (Default 0x2B) returns RgbPerKey and
                // the four-zone commands were owner-observed driving the LIGHT BAR rather than the
                // keyboard. This entry was never UserVerified, so these two flags were defaults
                // rather than a report.
                HasFourZoneRgb = false,
                HasPerKeyRgb = true,
                HasLightBar = true,
                SupportsUndervolt = false, // AMD Ryzen — Intel-style undervolt unsupported
                UserVerified = false,
                // WARNING: this entry describes the same hardware as the 8D87 entry below and
                // disagrees with it on more than lighting - MaxFanLevel (100 here, measured 60
                // there), an "L5P" mode that HpWmiBios.FanMode cannot send, SupportsAdvancedOptimus
                // (true here, measured false there) and SupportsUndervolt (false here, measured
                // true there). Only the lighting flags were corrected, because only lighting was
                // in scope for the change that touched this. The rest is a real divergence and
                // whichever entry wins a lookup decides the behaviour.
                Notes = "OMEN MAX 16 ak0003nr — AMD HX 375 + RTX 5080. ThermalPolicy V2 (WMI V2) support; avoid EC writes that target legacy registers. " +
                        "Overlaps board 8D87; see the warning above before trusting the non-lighting fields here."
            });

            // OMEN MAX 16 (2025) - ak0xxx family (GitHub #117 / Product ID 8D87)
            //
            // Field-confirmed by the board's owner (BIOS F.07, EC 40.38) via ACPI decompilation plus
            // live measurement. See docs/8D87-OMEN-MAX-16-SUPPORT-PLAN.md. Two things worth knowing
            // before editing this entry:
            //
            //   * The firmware reports thermal policy V1 (Default 0x28 byte 3 = 0x01), but HpWmiBios
            //     force-switches this board to V2 on a model-name substring match. That switch is
            //     wrong here - the board refuses the V2 fan commands - and MaxFanLevel = 60 below is
            //     what currently contains the damage, because it reaches DetectMaxFanLevel as the
            //     model override and returns before the V2 branch. The diagnostics export prints
            //     both the firmware-reported and effective values when they disagree.
            //   * The EC here is memory-mapped, not at the legacy port offsets. The legacy EC map
            //     does not apply: 0x9F on this board is battery remaining capacity in mAh, not a GPU
            //     tachometer. The real fan tachometers are 0x70 (fan 1) and 0x5C (fan 2), both
            //     16-bit raw rpm in the state window at 0xFE700600. 0x7E is NOT the second
            //     tachometer - it is a commanded setpoint gated by the level byte at 0x5B, it reads
            //     0 whenever nothing has been commanded, and it stays fixed while the fan it
            //     supposedly measures changes speed. OmenCore has never inherited the legacy
            //     mistake; the note is here so nobody introduces it.
            AddModel(new ModelCapabilities
            {
                ProductId = "8D87",
                ModelName = "OMEN MAX 16 (2025) ak0xxx AMD",
                ModelNamePattern = "16-ak0",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false, // MAX-series EC layout diverges from legacy mappings
                // The EC mailbox power block at 0xF5-0xF8 (mailbox window, not the state window) was
                // forced to its high-power values with no effect - it is a mirror the SMU never reads
                // back. PowerLimitController's own 0xC0-0xC5 offsets are a different window and have
                // not been tested here, so this stays false for both reasons.
                SupportsEcPowerLimits = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = true, // measured: V1 0x2D tracks the EC tachometers at four points
                // Fan 1 at 0x70, fan 2 at 0x5C, both 16-bit little-endian raw RPM. Read through
                // the ACPI EC port pair, which aliases the MMIO state window: measured 2026-08-05
                // over PawnIO's LpcACPIEC - the same module PawnIOEcAccess loads - at 99.2%
                // agreement on stable bytes with 7 of 7 entropy-carrying anchors matching, 0x70
                // reading 2760 through both views simultaneously. Reads only; this board keeps
                // SupportsFanControlEc = false and nothing here implies a write address.
                EcFanTachometerOffsets = new ushort[] { 0x70, 0x5C },
                FanZoneCount = 2,
                // Measured, not inherited: 60. This board reports thermal policy V1 and REJECTS the
                // V2 fan commands outright - 0x37 returns RTCD 6 and 0x38 returns RTCD 4, at every
                // input and output buffer size tried. Fan levels therefore arrive through the V1
                // 0x2D fallback in krpm/100, not percent, so MaxFanLevel = 100 made
                // MapFanPercentToWmiLevel an identity: a request for 50% wrote raw level 50, which
                // is ~5000 rpm - near maximum, not half. Sampled against the EC tachometers and
                // OGH's own readout at four points (0/0, 22/2220, 47/4680, 60/6000), linear within
                // ~1%, ceiling 60. This value reaches DetectMaxFanLevel as the model override and
                // returns before the V2 branch, so it is what actually takes effect.
                // Same defect class as GetCapabilities_8C77_Wf1xxx_UsesExactV1WmiProfileNotV2Mismatch.
                MaxFanLevel = 60,
                // GitHub #189: firmware Auto parks at ~3,400/3,600 RPM with the CPU at 92-99 C in Performance mode;
                // Gaming Hub's userspace curve (tables in FactoryFanCurve) holds ~85 C. Implemented from the
                // reporter's extracted tables, NOT yet run by OmenCore on an 8D87 - hence opt-in and unverified.
                SupportsAutomaticFanCurve = true,
                MaxModeDropChecksBeforeReapply = 1,
                SupportsPerformanceModes = true,
                // Measured in watts, not return codes. SetFanMode (Default 0x1A) writes NPCF.MODE,
                // and the firmware consumes it as (MODE & 0x0F) - so the three mode bytes collapse
                // onto two profiles. With the OGHP gate armed, on the 330 W adapter:
                //
                //   Default     0x30 -> nibble 0 -> enforced.power.limit ~102 W (floating)
                //   Performance 0x31 -> nibble 1 -> enforced.power.limit  175.00 W (pinned)
                //   Cool        0x50 -> nibble 0 -> enforced.power.limit ~103 W  <- same as Default
                //
                // Performance was re-run as a positive control between every pair of readings and
                // hit 175.00 W every time, so the gate was up throughout; a dropped gate reads
                // 80.00 W and would otherwise masquerade as MODE 0. All three bytes return RTCD 0,
                // including the two that select the same profile, which is why acceptance was never
                // evidence here.
                //
                // "L5P" IS REMOVED, and it was inherited from the adjacent AK0003NR entry rather
                // than measured. HpWmiBios.FanMode has no L5P member at all, so the string could
                // never reach SetFanMode - it resolves only inside OghServiceProxy.ThermalPolicy,
                // a different transport. Listing it here advertised a mode the WMI path cannot
                // send. The firmware does have a fourth profile - MODE 4, reachable with a raw
                // byte whose low nibble is 4, measured at 175.00 W approached from MODE 0 - but it
                // is not L5P and no consumer project names it, so nothing is claimed for it here.
                PerformanceModes = new[] { "Default", "Performance", "Cool" },
                // Measured across a reboot in each direction. BIOS setup offers Hybrid / Discrete /
                // UMA; switching to Discrete moves Legacy 0x52 byte 0 from 0x00 to 0x01 and moves
                // the INTERNAL PANEL to the dGPU - in Discrete the sole display is the built-in
                // CMN1652 at its native 2560x1600 driven by the RTX 5080, with the Radeon reporting
                // no active mode and nvidia-smi reporting display_active = Enabled. The panel does
                // not merely stay lit, it changes which GPU lights it, which is what HasMuxSwitch
                // claims. Fully reversible: the restored capture matches the baseline on every WMI
                // and AMD_PBS_SETUP field.
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                // Measured false, and it was inherited true. Advanced Optimus is the *dynamic* kind
                // of switching - the display mux moves under live ACPI control with no reboot - and
                // that whole block is switched off in firmware: AMD_PBS_SETUP 0xB6 Smart Mux Support
                // = 0 (Disabled), 0xC7 Smart Mux Acpi Control = 0, 0xCA MDM Support Level = 0 (No
                // Support), 0xC8 Display Panel Multiplexer = 0.
                //
                // The mode switch above is what makes this conclusive rather than merely suggestive:
                // that block still read 0 in Discrete and again after returning to Hybrid. It stays
                // off through a switch that demonstrably works, so the routing decision is taken at
                // boot by firmware and there is no runtime control surface. A mux without Advanced
                // Optimus is exactly this board.
                SupportsAdvancedOptimus = false,
                // Measured via the keyboard topology probe - class 0x00020008, command 0x2B, null
                // input, 4-byte return - which returns 0x03 = NbKeyboardLightingType.RgbPerKey on
                // all ten of ten repeated reads. That is the probe HP itself gates on for this
                // platform.
                //
                // The Keyboard command class (0x00020009) command 0x01 is NOT the gate here, and
                // the earlier note that it "returns an 0xFF sentinel" understated the problem: it
                // is not a sentinel, it is an accumulator. Ten identical consecutive calls
                // returned 0x0F, 0x1F, 0x3F, 0x7F, 0xFF, and then 0xFF for every call after. It
                // grows until it saturates, which is why a later reading looks like a fixed 0xFF.
                // Nothing about the hardware changes between those calls, so the byte cannot be a
                // keyboard type - and once saturated its bit 0 reads "lighting supported" whether
                // or not that is true.
                //
                // Corroborated independently by the keyboard's own HID descriptors: it is a
                // 120-lamp HID LampArray of kind Keyboard, 342 x 125 mm, 8-bit RGB per lamp, with
                // per-lamp HID key bindings. See tools/LightingProbe.
                HasKeyboardBacklight = true,
                HasPerKeyRgb = true,
                // False, and deliberately explicit rather than left to the property default of
                // true. HP's own gate (FourZoneHelper.IsSupported) returns false for lighting type
                // 3, so the four-zone command path does not drive a per-key keyboard. Without this
                // line the entry claimed per-key AND four-zone simultaneously.
                //
                // What the four-zone path DOES drive here is the light bar. Owner-observed: issuing
                // the four-zone colour commands on this board visibly changes the light bar colour
                // and leaves the keyboard untouched. So "four-zone returned success" was never a
                // null result on this machine - it was landing on a different lighting surface than
                // the one being watched, which is a more misleading failure than an outright
                // refusal. Read this flag as "four-zone KEYBOARD", which is what it gates.
                HasFourZoneRgb = false,
                // True, owner-confirmed by the above: this chassis has a light bar and it is the
                // surface that responds to the four-zone commands. Previously left at the property
                // default of false, which the entry would now be asserting as verified.
                HasLightBar = true,
                // TRUE, and it was previously false with the comment "AMD Ryzen AI path does not use
                // Intel MSR undervolt" - which gave the wrong reason by conflating "not Intel MSR"
                // with "not undervoltable". This part undervolts fine via AMD Curve Optimizer;
                // owner-confirmed on this machine.
                //
                // The distinction this field has to keep straight: it describes what the HARDWARE
                // supports, not whether OmenCore's SMU backend can drive it today. Those are
                // separate gates and DeviceCapabilities.ShowUndervolt already ANDs both -
                //     CanUndervolt && UndervoltRuntimeReady && ModelConfig.SupportsUndervolt
                // - so a missing or unmapped SMU is caught by UndervoltRuntimeReady, which surfaces
                // AmdUndervoltProvider's own RuntimeBlockReason text. Setting this false as a proxy
                // for backend readiness suppressed the feature twice and hid the actionable message
                // behind a capability claim that was simply untrue.
                //
                // Nothing here rules Curve Optimizer out either: RyzenControl's exclusion is
                // (family == 0x1A && model >= 0x40), and this part reports AMD64 Family 26 Model 36
                // - family 0x1A, model 0x24 - so it is below that bound and not excluded.
                SupportsUndervolt = true,
                // Same reason as SupportsUndervolt, and previously left at the property default of
                // true: TCC offset is an Intel thermal-control-circuit knob and there is no such
                // register on a Ryzen AI 9 HX 375. Explicit rather than defaulted so the entry does
                // not claim an Intel-only capability on an AMD board.
                SupportsTccOffset = false,
                // Explicit, and it agrees with the property default. Default 0x28 byte 4 = 0x03:
                // bit 0 SwFanCtl set, bit 1 ExtremeMode SUPPORTED - but bit 2 ExtremeModeUnlock is
                // CLEAR. The SKU knows the feature and the firmware has not unlocked it, so the
                // effective capability is false. Recorded here so a later reader does not see
                // "ExtremeMode supported" in the capability block and flip this to true.
                SupportsOverboost = false,
                // TRUE. Every board-specific claim in this entry is now owner-verified on the
                // hardware itself, by outcome rather than by return code:
                //
                //   power / thermal policy   Default 0x28 decoded and cross-checked; V1 confirmed
                //                            by the V2 fan commands being refused outright
                //   EC layout                memory-mapped window located; port view cross-checked
                //                            against MMIO at 99.2% on stable bytes
                //   fan range                MaxFanLevel 60 sampled at four points, linear to ~1%
                //   fan curves               a commanded 100% reversed a coast-down, ~3500 -> 6000
                //                            rpm; 60% measured 3600 against an expected 3600, read
                //                            at the EC tachometers by an instrument outside the app
                //   RPM readback             0x70 / 0x5C tracking the rotor through a full ramp
                //   keyboard topology        probe 0x2B returns 3 = RgbPerKey, stable on reread
                //   both MUX flags           an actual BIOS mode switch and reboot, in both
                //                            directions, not inference from adapter activity
                //   performance modes        the sweep documented above, with a positive control
                //                            between every reading
                //
                // What is NOT claimed, so that this flag is not read as more than it is. The
                // remaining fields are property defaults that were never board-specific claims:
                // SupportsNetworkBoost and SupportsPowerLimits are untested here, and
                // SupportsIndependentFanCurves is set false as the conservative choice rather than
                // because independent curves were shown impossible. UserVerified is all-or-nothing
                // across the entry, so it is being flipped on the strength of the measured rows;
                // a defect in one of those defaults is a reason to fix the field, not to reset
                // this flag.
                UserVerified = true,
                Notes = "OMEN MAX Gaming Laptop 16-ak0xxx (GitHub #117), Product ID 8D87 — Ryzen AI 9 HX 375 + RTX 5080, BIOS F.07 / EC 40.38. Fully owner-verified on hardware. Performance modes measured in delivered watts: SetFanMode writes NPCF.MODE and the firmware consumes (MODE & 0x0F), so Default (0x30) and Cool (0x50) both select nibble 0 and deliver the same ~102 W GPU limit, while Performance (0x31) selects nibble 1 and pins enforced.power.limit at 175 W — Cool differs from Default as fan policy, not as a power tier. All three return RTCD 0, so acceptance was never the evidence. \"L5P\" has been removed: it was inherited from the adjacent AK0003NR entry and HpWmiBios.FanMode has no byte for it, so the WMI path could never send it. Fan curves measured: a commanded 100% drove the fans to 6000 rpm against a decaying baseline, and 60% measured 3600 rpm against an expected 3600, read at the EC tachometers independently of the app. Firmware reports thermal policy V1 and rejects the V2 fan commands (0x37/0x38), so fan levels come from the V1 0x2D fallback in krpm/100 — hence MaxFanLevel 60, measured, not 100. Keyboard is per-key RGB (topology probe 0x2B returns 3), so the four-zone keyboard path does not apply — the four-zone commands instead drive this chassis's light bar, owner-observed, which is why they appeared to succeed while the keyboard never changed. Display MUX confirmed by switching modes: BIOS offers Hybrid/Discrete/UMA, and in Discrete the internal panel is driven by the dGPU while Legacy 0x52 reads 0x01 — but it is routed at boot, not under live ACPI control, so Advanced Optimus is false. EC is memory-mapped, so legacy EC offsets do not apply; the EC mailbox power block was forced with no effect."
            });
            // -----------------------------------------------------------------------------------
            // OMEN 17 Series (17.3" laptops)
            // -----------------------------------------------------------------------------------

            // GitHub #182: HP OMEN 17-cb0xxx (i9-9880H + RTX 2080, BIOS AMI F.53), exact
            // ProductId 8603. Pre-dates the 2021-2023 OMEN17 family range (OmenModelFamily.Legacy
            // instead), so it was previously falling through to GetCapabilitiesByFamily's
            // "Unknown OMEN17 Model" path and inheriting whichever board happened to be that
            // family's dictionary-order template - which is how this board ended up showing
            // Custom fan curves / Independent fan curves / GPU Power Boost / 4-zone RGB / CPU
            // undervolting / power limits as all "Supported". Reporter's own OmenMon probe
            // (a completely independent tool from OmenCore) shows the BIOS's GetGpuPower() call
            // failing outright — "Command not available" — directly contradicting the GPU Power
            // Boost claim this board was showing. No confirming data for the other flags either,
            // so all default to the same conservative false the family-fallback fix above now
            // uses; this named entry mainly stops 8603 from depending on that fallback path at
            // all, and gives a fixed point future field data can update in place.
            AddModel(new ModelCapabilities
            {
                ProductId = "8603",
                ModelName = "OMEN 17-cb0xxx (2019)",
                ModelNamePattern = "17-cb0",
                ModelYear = 2019,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #182 — HP OMEN 17-cb0xxx (i9-9880H + RTX 2080), ProductId 8603. Was resolving via family fallback and inheriting an unrelated template board's capabilities; GPU Power Boost specifically confirmed non-functional on this hardware via an independent OmenMon BIOS probe (GetGpuPower() fails with 'Command not available'). Feature flags conservative pending field verification."
            });

            // OMEN 17 (2021) Intel - product ID 8BB1 is also shared with Victus 15-fa1xxx;
            // this ID is explicitly marked ambiguous so WMI model context can select the
            // Victus disambiguation entry (8BB1-VICTUS15) when needed.
            AddModel(new ModelCapabilities
            {
                ProductId = "8BB1",
                ModelName = "OMEN 17 (2021) Intel",
                ModelYear = 2021,
                Family = OmenModelFamily.OMEN17,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "8BB1 is shared with Victus 15-fa1xxx; OMEN 17 profile selected when model name lacks 15-fa1 substring"
            });

            // OMEN 17-ck0xxx (2021 Intel) — ProductId 88F7, GitHub #215 4.4.0 export (17-ck0323nw,
            // RTX 3060, BIOS F.51). Was family fallback. Live probe: WMI V1 thermal policy, 2 fans,
            // classic 55-level range; Guided Fan Verification level writes verified at 30%/60% on
            // both fans (the 100% miss is the SetFanMax-ignored pattern fixed in 4.4.1).
            // Firmware keyboard topology FourZoneWithoutNumpad; reporter confirms per-zone RGB
            // works. WMI reports a MUX switch, but it was never exercised - left off pending
            // confirmation, as are GPU boost (runtime detection still governs display) and undervolt
            // (Secure Boot blocked MSR in the export).
            AddModel(new ModelCapabilities
            {
                ProductId = "88F7",
                ModelName = "OMEN 17-ck0xxx (2021) Intel",
                ModelNamePattern = "17-ck0",
                ModelYear = 2021,
                Family = OmenModelFamily.OMEN17,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #215 - OMEN 17-ck0323nw, ProductId 88F7, RTX 3060, BIOS F.51. WMI V1, 2 fans, 55 levels; level writes verified at 30%/60% by Guided Fan Verification. FourZoneWithoutNumpad keyboard, per-zone RGB confirmed by reporter. MUX (WMI reports available), GPU boost and undervolt unexercised."
            });

            // OMEN 17-ck1xxx (2022) — GitHub #134/#144 field diagnostics.
            // WMI V1 fan levels are command/readback levels, not independent physical RPM.
            // Keep direct EC and independent curves disabled until board-safe registers are verified.
            AddModel(new ModelCapabilities
            {
                ProductId = "8A18",
                ModelName = "OMEN 17-ck1xxx (2022)",
                ModelNamePattern = "17-ck1",
                ModelYear = 2022,
                Family = OmenModelFamily.OMEN17,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "GitHub #134/#144 — WMI V1 control with worker-backed CPU temperature; fan-level fallback is estimated telemetry, not physical RPM. Direct EC remains unverified."
            });

            // OMEN 17-db1xxx (2025), ProductId 8E10 - AMD Ryzen AI 7 350 + RTX 5070/5060, BIOS
            // F.20. Two independent reports on this exact board: GitHub #130 (17-db1180ng,
            // RTX 5070 - Fan Calibration Wizard ran successfully, basic keyboard color control
            // confirmed working, dynamic scene streaming not working - a static-color-only
            // ColorTable protocol limitation shared by the whole 16-ap0xxx/17-db1xxx AMD
            // generation, not board-specific) and GitHub #171 (17-db1012nt, RTX 5060 - Guided
            // Fan Verification: 4/6 tests passed, 71/100, WMI backend, RPM estimated not
            // tachometer).
            //
            // MaxFanLevel is deliberately 45, not the nominal-looking 55 used by sibling AMD
            // boards: #171's own Guided Fan Verification measured this board's real Max-hold
            // level settling at 45 in practice ("expected level 55, got level 45" - the nominal
            // value the family template assumes is unreachable here). Setting the nominal 55
            // instead would make WmiFanController's Max-mode floor check
            // (MaxFanLevel * MaxModeAbsoluteLevelFloorRatio) permanently unwinnable on this
            // board, producing the exact endless "external reset suspected" reassert-loop
            // already tracked as a real, tracked stutter-causing bug on other real-max-below-
            // nominal-max boards - this would have introduced that same bug here, not merely
            // misreported a number.
            //
            // HasMuxSwitch and SupportsGpuPowerBoost are conservatively false, not inherited
            // from the 16-ap0xxx siblings (8D24/8D26/8E35) despite sharing a CPU generation -
            // #171's own maintainer reply explicitly declined to add an entry for this exact
            // board "before promoting... we like to have explicit confirmation of things like
            // RGB control actually working" for MUX/GPU-boost specifically, and neither report
            // confirms either. This is a different physical chassis (17" vs the siblings' 16")
            // and inheriting an unconfirmed advanced-feature flag from a same-CPU-generation
            // board is exactly the family-template-inheritance mistake #182's fallback fix
            // (see "Model Capability Fallbacks Were Optimistic" above) already corrected once.
            AddModel(new ModelCapabilities
            {
                ProductId = "8E10",
                ModelName = "OMEN 17-db1xxx (2025)",
                ModelNamePattern = "17-db1",
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN17,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                MaxFanLevel = 45,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #130/#171 - OMEN Gaming Laptop 17-db1xxx / ProductId 8E10 (Ryzen AI 7 350 + RTX 5070/5060), BIOS F.20. MaxFanLevel=45 per #171's Guided Fan Verification (real Max-hold ceiling, not the nominal 55 - using 55 would produce an unreachable Max-mode floor and an endless reassert loop on this board). MUX switch and GPU Power Boost conservatively false pending confirmation, not inherited from the 16-ap0xxx siblings' CPU-generation match. Direct EC and independent curves remain unverified."
            });

            // GitHub #125: HP Victus 15-fa1xxx i5-12450H / RTX 2050, exact ProductId 8C3F.
            // Misidentified as 8BB1 (OMEN 17 / Victus 15 ambiguous shared ID) causing a 10-minute
            // delay on fan speed changes. Direct entry eliminates the ambiguous-ID lookup path.
            AddModel(new ModelCapabilities
            {
                ProductId = "8C3F",
                ModelName = "HP Victus 15-fa1xxx (2022)",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #125 — HP Victus 15-fa1xxx (i5-12450H / RTX 2050), ProductId 8C3F. Direct entry to avoid 8BB1 ambiguous-ID path that caused fan control delays. Same conservative Victus profile as 8BB1-VICTUS15."
            });

            // Virtual product ID resolved via ModelNamePattern for ambiguous 8BB1 systems.
            // Matches WMI model names containing "15-fa1" (e.g., HP Victus 15-fa1xxx).
            AddModel(new ModelCapabilities
            {
                ProductId = "8BB1-VICTUS15",
                // GitHub #202: this board is not year-specific. Reporter's diagnostics resolved
                // here (WMI model "Victus by HP Gaming Laptop 15-fa1xxx", Baseboard ProductId 8BB1)
                // on a laptop confirmed by its own model number (fa1082wm) to be a 2024 unit, not
                // 2022 - the hardcoded "(2022)" this entry used to carry was simply wrong for their
                // machine. The 15-fa1 name-pattern match cannot distinguish which year of that
                // range it is looking at, so the name no longer claims one; the capability flags
                // below are unchanged and were never year-dependent.
                ModelName = "HP Victus 15-fa1xxx",
                ModelNamePattern = "15-fa1",
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "Victus 15-fa1xxx — single-color backlight; shares 8BB1 product ID with OMEN 17 (2021). Spans multiple model years (GitHub #202 confirms a 2024 fa1082wm unit resolves here), so no specific year is claimed."
            });

            // GitHub #178: HP Victus 15-fa2303TX (C2JQ3PA), exact ProductId 8E5E. Reporter's own
            // fan-verification diagnostic: "Backend: WMI BIOS | RPM source: Estimated", 3/6 tests
            // passed (60/100, Fair) — WMI fan-level control responds, but the app is reading back
            // its own commanded level, not a physical tachometer, and that estimate diverged from
            // reality at higher loads (CPU@60%, CPU@100%, GPU@100% all failed with "evidence:
            // None"). SupportsRpmReadback = false reflects that directly rather than claiming a
            // reliable RPM number this board hasn't demonstrated. Reporter confirms single-zone,
            // static-color-only keyboard backlight, matching the established 15-fa-series pattern.
            AddModel(new ModelCapabilities
            {
                ProductId = "8E5E",
                ModelName = "HP Victus 15-fa2303TX (2024)",
                ModelNamePattern = "15-fa2",
                ModelYear = 2024,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                SupportsUndervolt = false,
                UserVerified = false,
                Notes = "GitHub #178 — HP Victus 15-fa2303TX / C2JQ3PA, ProductId 8E5E. Fan-verification diagnostic showed WMI fan-level control responding but RPM readback is level-estimated, not a real tachometer, and diverged from expectations under load (3/6 tests passed). Single-zone, static-color-only keyboard backlight per reporter. Feature flags conservative pending further field verification."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8B9D",
                ModelName = "OMEN 17 (2023) Intel",
                ModelYear = 2023,
                Family = OmenModelFamily.OMEN17,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = true,
                HasLightBar = true,
                UserVerified = true
            });

            // OMEN 17-ck2xxx (2023) — WMI fans non-functional, use EC or OGH proxy
            AddModel(new ModelCapabilities
            {
                ProductId = "17CK2",
                ModelName = "OMEN 17-ck2xxx (2023)",
                ModelNamePattern = "17-ck2",
                ModelYear = 2023,
                Family = OmenModelFamily.OMEN17,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = true,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                SupportsAdvancedOptimus = true,
                HasFourZoneRgb = true,
                SupportsUndervolt = true,
                UserVerified = true,
                Notes = "OMEN 17-ck2 series (2023) � WMI ineffective, use OGH proxy or EC access"
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8B9E",
                ModelName = "OMEN 17 (2023) AMD",
                ModelYear = 2023,
                Family = OmenModelFamily.OMEN17,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasLightBar = true,
                UserVerified = true
            });

            
            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN Transcend Series (ultrabook-style, 2023+)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8C3A",
                ModelName = "OMEN Transcend 14 (2023)",
                ModelYear = 2023,
                Family = OmenModelFamily.Transcend,
                SupportsFanControlWmi = false, // Transcend often needs OGH proxy
                SupportsFanControlEc = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false, // Single fan design
                FanZoneCount = 1,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = false, // Per-key RGB on Transcend
                HasPerKeyRgb = true,
                Notes = "Transcend uses different WMI interface - may require OGH proxy for fan control"
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "8C3B",
                ModelName = "OMEN Transcend 16 (2023)",
                ModelYear = 2023,
                Family = OmenModelFamily.Transcend,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = true,
                SupportsFanCurves = true,
                HasMuxSwitch = true,
                HasFourZoneRgb = false,
                HasPerKeyRgb = true,
                Notes = "Transcend uses different WMI interface - may require OGH proxy for fan control"
            });

            // OMEN Transcend 14 (2024) - fb1xxx series
            // GitHub Issue #99 / Linux reports: board IDs 8C58 and 8E41 map to Transcend 14 family.
            AddModel(new ModelCapabilities
            {
                ProductId = "8C58",
                ModelName = "OMEN Transcend 14 (2024) fb1xxx",
                ModelNamePattern = "14-fb1",
                ModelYear = 2024,
                Family = OmenModelFamily.Transcend,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 1,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = false,
                HasPerKeyRgb = true,
                SupportsUndervolt = false,
                AllowV1AutoModeFloorClear = true,
                UserVerified = false,
                Notes = "GitHub #149 — OMEN Transcend 14 (2024) fb0xxx/8C58. Same Transcend 14 board family as 8E41; added AllowV1AutoModeFloorClear to match 8E41 profile. Prefer hp-wmi/ACPI paths; direct legacy EC writes are unsafe on Linux and unverified on Windows."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8E41",
                ModelName = "OMEN Transcend 14 (2024) fb1xxx",
                ModelNamePattern = "14-fb1",
                ModelYear = 2024,
                Family = OmenModelFamily.Transcend,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2, // #157 export: firmware reports 2 fans (the runtime already uses the firmware answer)
                SupportsRpmReadback = false,
                HasMuxSwitch = true,
                SupportsGpuPowerBoost = true,
                HasFourZoneRgb = false,
                HasPerKeyRgb = true,
                SupportsUndervolt = false,
                AllowV1AutoModeFloorClear = true,
                UserVerified = false,
                Notes = "GitHub #99 / Linux reports for 8E41 (Transcend 14-fb1xxx). Discord 2026-06-02 Windows field report confirms exact board identity and WMI V1 behavior; use profile-based control paths, allow V1 auto handoff floor clear, and avoid legacy EC writes or custom curves. 2026-10-16 (#157, BIOS F.05): firmware reports 2 fans, thermal policy V1, fan level readback works, RPM readback null (estimates only), keyboard topology FourZoneWithoutNumpad (0x02) with WMI ColorTable writes read back as verified; Guided Fan Verification 6/6 (88/100) on level evidence only. The per-key flag above contradicts that topology and is left as it was until a second export or a visual confirmation settles it; the runtime backend follows the live probe."
            });
            
            // ═══════════════════════════════════════════════════════════════════════════════════
            // HP Victus Series (entry-level gaming)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new ModelCapabilities
            {
                ProductId = "88D9",
                ModelName = "HP Victus 15 (2022) Intel",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false, // Single fan on some Victus
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasFourZoneRgb = false, // Single-zone white backlight
                HasKeyboardBacklight = true,
                Notes = "Victus has limited features compared to OMEN"
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "88DA",
                ModelName = "HP Victus 15 (2022) AMD",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                Notes = "Victus has limited features compared to OMEN"
            });

            // Victus 15 (2022) - fb0xxx series (AMD)
            // GitHub Issue #105: Product ID 8A3E missing from capability database.
            AddModel(new ModelCapabilities
            {
                ProductId = "8A3E",
                ModelName = "HP Victus 15 (2022) fb0xxx AMD",
                ModelNamePattern = "15-fb0",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #105 — Victus 15-fb0xxx. Conservative Victus profile (single-zone backlight)."
            });

            // Victus 15 (2022) fb0xxx AMD, board 8A3C. GitHub #271/#272 (beamchik): until now it reached 8A3E's entry only
            // through the shared "15-fb0" name, which says 1 fan where the firmware reports 2. No name pattern here, so
            // other 15-fb0 boards keep resolving as before.
            AddModel(new ModelCapabilities
            {
                ProductId = "8A3C",
                ModelName = "HP Victus 15 (2022) fb0xxx AMD",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                SupportsPerformanceModes = true,
                PerformanceModes = new[] { "Default", "Performance", "Cool" },
                UserVerified = false,
                Notes = "GitHub #271 (beamchik, 2026-11-24) - Victus 15-fb0xxx, BIOS F.23, Ryzen 7 5800H + RTX 3050 Ti, no MUX. " +
                    "Firmware reports 2 fans. Guided Fan Verification 6/6 twice (fan-level evidence; RPM readback returns null); " +
                    "levels reach 55/55 with some settling latency. Asymmetric single-fan requests each read back their own level, " +
                    "but independent curves are left off. Single-zone backlight. AMD STAPM writes are accepted and ignored on this " +
                    "firmware (#272), so sustained package power stays at 35 W."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8C30",
                ModelName = "HP Victus 15 (2023) fb1xxx",
                ModelNamePattern = "15-fb1",
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                SupportsPowerLimits = false,
                PerformanceModes = new[] { "Quiet", "Balanced", "Performance" },
                AllowDecoupledWmiThermalPolicyFallback = true,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "[#208/#220: firmware reports Fan Count 2 and the Guided Fan Verification shows two distinct fans (5400/5200 at 100%) - FanZoneCount corrected from 1.] GitHub #135/#139 diagnostics — Victus 15-fb1xxx exact ProductId 8C30. Conservative Victus profile: WMI fan/profile control retained, direct EC writes and CPU power-limit UI disabled, WMI thermal-policy fallback enabled for Performance/Balanced/Quiet pending before/after wattage readback; single-zone backlight assumed pending broader field verification."
            });

            // GitHub Issue #138: Victus 15 ProductId 8DCD reports Performance mode still
            // leaving the CPU EC-limited around 40W. Do not guess PL1/PL2 values from a
            // title-only report; use the conservative Victus 15 control profile so
            // Performance applies through the OEM WMI thermal-policy fallback instead of
            // direct EC writes until diagnostics confirm the exact power envelope.
            AddModel(new ModelCapabilities
            {
                ProductId = "8DCD",
                ModelName = "HP Victus 15 (8DCD)",
                ModelNamePattern = "Victus 15",
                ModelYear = 2024,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                AllowDecoupledWmiThermalPolicyFallback = true,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #138 - Victus 15 ProductId 8DCD reports Performance mode remains EC-limited around 40W. Conservative exact profile disables direct EC writes and enables WMI thermal-policy fallback pending diagnostics/readback validation."
            });

            // Victus 15 (2023) - fb1xxx series
            // GitHub Issue #135: Victus 15-fb1xxx was unresolved by model identity and
            // performance mode changes could fall into the wrong backend path. Keep this
            // profile conservative: no direct EC writes, retain WMI fan/profile control,
            // and allow OEM WMI thermal-policy fallback when EC/MSR power-limit writes are
            // unavailable.
            AddModel(new ModelCapabilities
            {
                ProductId = "fb1xxx_victus15_unverified",
                ModelName = "HP Victus 15 (2023) fb1xxx",
                ModelNamePattern = "15-fb1",
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                SupportsPowerLimits = false,
                PerformanceModes = new[] { "Quiet", "Balanced", "Performance" },
                AllowDecoupledWmiThermalPolicyFallback = true,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "[#208/#220: firmware reports Fan Count 2 and the Guided Fan Verification shows two distinct fans (5400/5200 at 100%) - FanZoneCount corrected from 1.] GitHub #135/#139 — Victus 15-fb1xxx. Conservative Victus profile: WMI fan/profile control retained, direct EC writes and CPU power-limit UI disabled, WMI thermal-policy fallback enabled for Performance/Balanced/Quiet pending before/after wattage readback; single-zone backlight assumed pending field verification."
            });

            // Victus 15 (2025) - fb3xxx series (AMD Ryzen 8xxx)
            // GitHub Issue #148: HP Victus 15-fb3012AX — working via Family fallback but
            // performance profile switching needs an explicit entry with WMI thermal-policy
            // fallback. No diagnostics-confirmed ProductId yet; matched on "15-fb3" pattern.
            AddModel(new ModelCapabilities
            {
                ProductId = "fb3xxx_victus15",
                ModelName = "HP Victus 15 (2025) fb3xxx",
                ModelNamePattern = "15-fb3",
                ModelYear = 2025,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                SupportsPowerLimits = false,
                PerformanceModes = new[] { "Quiet", "Balanced", "Performance" },
                AllowDecoupledWmiThermalPolicyFallback = true,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = false,
                UserVerified = false,
                Notes = "GitHub #148 — HP Victus 15-fb3012AX (2025 AMD). Pattern-matched on '15-fb3'; no diagnostics-confirmed ProductId yet. Conservative Victus profile: WMI fan/profile control, no direct EC writes, WMI thermal-policy fallback for Performance/Balanced/Quiet. User reports no RGB keyboard."
            });

            // Victus 15-fb3xxx (2025 AMD) - board 8DD2, the exact ProductId #148's pattern-matched
            // entry above was waiting on. GitHub Issue #197 confirmed it (SKU 1H85482PX4), including
            // independently reporting no RGB keyboard on this unit - the same detail #148 already
            // noted, good corroboration rather than a new claim. Reported without a diagnostics
            // export, so this inherits #148's flags verbatim rather than widening anything; still
            // UserVerified = false pending real evidence beyond identity confirmation.
            AddModel(new ModelCapabilities
            {
                ProductId = "8DD2",
                ModelName = "HP Victus 15 (2025) fb3xxx",
                ModelNamePattern = "15-fb3",
                ModelYear = 2025,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 1,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                SupportsPowerLimits = false,
                PerformanceModes = new[] { "Quiet", "Balanced", "Performance" },
                AllowDecoupledWmiThermalPolicyFallback = true,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = false,
                UserVerified = false,
                Notes = "GitHub #197 — HP Victus 15-fb3xxx, ProductId 8DD2, SKU 1H85482PX4 (2025 AMD). The exact-ProductId confirmation #148's pattern-matched entry above was waiting on; flags inherited verbatim from that entry, not independently widened. Reporter confirms no RGB keyboard, matching #148's own report."
            });

            // Victus 15-fb3xxx (2025 AMD) - board 8DD0. Contributed via PR #200 (ujjawalkaushik1110),
            // who hit the v4.3.1 SystemDesignData regression on this exact board (fan control forced to
            // monitoring-only although WMI fan writes work) and verified Max fan through WMI with
            // level/RPM readback, manual level writes and keepalive on real hardware. The regression
            // itself is fixed at the source, so this is an identity entry mirroring 8DD2/#148's flags.
            // The PR marked it UserVerified; one contributor's run isn't the full verification card the
            // project's promotion rule asks for, so it stays false until that's complete.
            AddModel(new ModelCapabilities
            {
                ProductId = "8DD0",
                ModelName = "HP Victus 15 (2025) fb3xxx",
                ModelNamePattern = "15-fb3",
                ModelYear = 2025,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                SupportsPowerLimits = false,
                PerformanceModes = new[] { "Quiet", "Balanced", "Performance" },
                AllowDecoupledWmiThermalPolicyFallback = true,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "[PR #210 (ujjawalkaushik1110) diagnostics 2026-09-24: two fan zones reported, RPM telemetry estimated from fan level, physical keyboard backlight detected, no colour-addressable RGB; FanZoneCount corrected from 1.] GitHub PR #200 - HP Victus 15-fb3xxx, ProductId 8DD0, Ryzen 7 7445HS + RTX 2050, BIOS F.15. Contributor verified Max fan via WMI with level/RPM readback, manual level writes and keepalive on this board. Flags mirror 8DD2; UserVerified withheld pending a full verification pass."
            });

            // Victus 15-fb3185AX, Ryzen 7 260 + RTX 5050, board 8E5F. GitHub #249 export (4.5.1, BIOS F.15).
            // Previously resolved by the 15-fb3 name pattern. From the export: FanCount 2, firmware fan
            // table top row 4300/4100 RPM, WMI thermal-policy fallback applied for the modes, keyboard
            // backlight only. Reporter: modes and Auto/Max work. Curves turned on after a 6/6 Guided Fan
            // Verification pass on 5.0.1 (#249).
            AddModel(new ModelCapabilities
            {
                ProductId = "8E5F",
                ModelName = "HP Victus 15 (2025) fb3xxx (8E5F)",
                ModelNamePattern = "15-fb3",
                ModelYear = 2025,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                SupportsPowerLimits = false,
                PerformanceModes = new[] { "Quiet", "Balanced", "Performance" },
                AllowDecoupledWmiThermalPolicyFallback = true,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #249 - HP Victus 15-fb3185AX, ProductId 8E5F, Ryzen 7 260 + RTX 5050, BIOS F.15, 4.5.1 export. FanCount 2; firmware fan table top row CPU 4300 / GPU 4100 RPM, but Max read back 5400 / 5200 RPM (#249, 2026-11-14), so the table is not this board's ceiling; RPM estimated from fan level; backlight-only keyboard. Reporter confirms Quiet/Balanced/Performance (WMI thermal-policy fallback) and Auto/Max switching. Curves on after a 6/6 Guided Fan Verification pass on 5.0.1 (80/100, fan-level evidence, #249 2026-11-15); reporter also sees occasional fan spikes in firmware Auto at idle."
            });

            // Victus 15-fa1xxx, Intel i5-12450H + RTX 4050, board 8C2D. GitHub #205 export (4.3.1, BIOS
            // F.20). Previously resolved by the 15-fa1 name pattern to 8BB1-VICTUS15, which cut the
            // firmware's two fans down to one. From the export: V0 thermal policy (SW-fan-control bit
            // unpopulated, the 4.3.1 monitoring-only regression's trigger), Fan Count 2, 55 levels,
            // keyboard topology Normal (backlight only). Fan writes not exercised yet (4.3.1 had them
            // disabled), so curves stay off until a Guided Fan Verification run.
            AddModel(new ModelCapabilities
            {
                ProductId = "8C2D",
                ModelName = "HP Victus 15-fa1xxx Intel (8C2D)",
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #205 - Victus 15-fa1xxx, ProductId 8C2D, i5-12450H + RTX 4050, BIOS F.20. V0 policy, 2 fans, 55 levels, backlight-only keyboard (topology Normal). Fan writes unexercised (export from 4.3.1 monitoring-only regression); curves off pending Guided Fan Verification."
            });

            // Victus 16-d0xxx (2021), Intel + RTX 3060, board 88F8. GitHub #207: 4.4.0 export, BIOS
            // F.32. Flags come from that export, not a sibling: V0 policy (SW-fan-control bit reads
            // false, but Guided Fan Verification passed 30%/60% on both fans with level evidence),
            // firmware Fan Count 2 (the Victus family default was cutting this to 1), max level 55,
            // keyboard topology Normal (backlit, not colour-addressable). The 100% step failed with
            // Max accepted-but-ignored, addressed by FanVerificationService's level fallback in 4.4.1.
            // No ModelNamePattern: exact ProductId only, so no other 16-d0 board inherits this.
            AddModel(new ModelCapabilities
            {
                ProductId = "88F8",
                ModelName = "HP Victus 16 (2021) d0xxx Intel",
                ModelYear = 2021,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = true,
                Notes = "GitHub #207 - Victus 16-d0xxx (88F8), Intel + RTX 3060, BIOS F.32, 4.4.0 diagnostics export. WMI fan level writes verified 30%/60% by Guided Fan Verification (level evidence, RPM estimated - no tachometer readback). Keyboard topology Normal: backlight only, no RGB. Fan curves, GPU boost, MUX and undervolt not exercised - left off pending evidence. 4.5.0 export (#207, 2026-10-26): Guided Fan Verification 6/6 (75/100), level evidence at 30%/60% on both fans and firmware ceiling at 100% (CPU 4300, GPU 4600 RPM estimated); no audible or tachometer confirmation yet, so UserVerified and fan curves stay off. Thermal policy V0, so Default/Performance/Cool writes use the legacy bytes from 4.5.1 (4.5.0 sent 0x30). Reporter then confirmed the fans are clearly audible at each of the 30%/60%/100% steps (#207, 2026-10-28), so fan control is field-confirmed and UserVerified is true; curves, GPU boost, MUX and undervolt stay off."
            });

            // GitHub #241 (2026-10-28): Victus 15-fa1xxx, exact ProductId 8BC8 (SKU 7Z8C4EA#ABV), i7-13700H + RTX 3050 6GB,
            // BIOS F.20, 4.5.0 export. Measured: thermal policy V0, firmware fan count 2 (the family entry says 1), max level 55,
            // Guided Fan Verification 6/6 (80/100, level evidence, RPM estimated), keyboard topology Normal (single-colour backlight).
            AddModel(new ModelCapabilities
            {
                ProductId = "8BC8",
                ModelName = "HP Victus 15-fa1xxx (8BC8)",
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = true,
                Notes = "GitHub #241 - Victus 15-fa1xxx, ProductId 8BC8, i7-13700H + RTX 3050 6GB, BIOS F.20, 4.5.0 export. Thermal policy V0, two fans read from firmware (the family entry says one), max level 55, Guided Fan Verification 6/6 (80/100) on level evidence with RPM estimated, keyboard topology Normal so backlight only. No audible confirmation yet, so curves, GPU boost and undervolt stay off and UserVerified is false. Update 2026-11-01 (#241): the reporter confirmed both fans clearly audible at the 30%/60%/100% steps and on manual curve and slider changes, so fan control is field-confirmed and UserVerified is true; curves, GPU boost and undervolt stay off."
            });

            // Victus 16 (2023/2024) - d1xxx series
            // GitHub Issue #66: Product ID 8A26 requested for capability DB.
            AddModel(new ModelCapabilities
            {
                ProductId = "8A26",
                ModelName = "HP Victus 16 (2023/2024) d1xxx",
                ModelNamePattern = "16-d1",
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #66 — Victus 16-d1xxx (8A26). Capabilities inferred from nearby Victus 16 entries; awaiting user confirmation."
            });

            // Victus 16-d1176TX (2023/2024), exact ProductId 8A25 — distinct from the 8A26 entry
            // above, which this board previously fell through to via ModelNamePattern "16-d1".
            // GPU Power Boost repeatedly reported working (85W -> 100W dynamic boost, matching OGH)
            // by two independent Discord reporters (ACe_Centrick, corroborated by OsamaBiden) across
            // three versions (v3.8.0, v4.0.0, v4.1.0) with consistent RTX 3060 base/boost TGP figures.
            AddModel(new ModelCapabilities
            {
                ProductId = "8A25",
                ModelName = "HP Victus 16 (2023/2024) d1176TX",
                ModelNamePattern = "16-d1",
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = true,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "Discord reports (ACe_Centrick, corroborated by OsamaBiden), v3.8.0/v4.0.0/v4.1.0 — RTX 3060 Laptop GPU boosts 85W base TGP -> 100W dynamic boost via WMI PPAB, matching OMEN Gaming Hub on the same hardware. Other flags inherited from the sibling 8A26 entry and remain otherwise unconfirmed for this exact board."
            });

            // Victus 16-s0xxx (2023/2024) AMD Ryzen 7 7840HS + RTX 4060.
            // RC1 field log 2026-05-16: ProductId 8BD4, BIOS F.30, V1 WMI fan control,
            // two fan levels exposed, no confirmed MUX/GPU boost; RGB handled through WMI ColorTable.
            AddModel(new ModelCapabilities
            {
                ProductId = "8BD4",
                ModelName = "HP Victus 16-s0xxx AMD",
                ModelNamePattern = "16-s0",
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                SupportsRpmReadback = false, // #212 and #226 exports: V1 fan level x100 (estimated), no tachometer read
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                AllowV1AutoModeFloorClear = false,
                // Left TRUE deliberately, even though GitHub #212 shows it is not the whole truth -
                // see the long note below. Flipping this to false does not make the write path
                // correct; it trips CapabilityDetectionService's "no zone lighting" branch (line
                // ~266) and falls back to LightingCapability.SingleColor, which per IKeyboardBackend
                // means "SetBacklight on/off only, no colour AT ALL" - strictly worse than the wrong-
                // zone-count write this board has now, on a board OMEN Gaming Hub colours correctly.
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "RC1 field log - Victus 16-s0xxx (8BD4), Ryzen 7 7840HS + RTX 4060. Conservative WMI V1 fan profile; GPU boost disabled pending verification. GitHub #212 (2026-09-24, BIOS F.29): this board's own live topology probe reports OneZoneWithNumpad, not four-zone, and every RGB write backend tested (Auto/WmiBios, explicit Wmi, forced EC) failed colour verification the same way (\"readback is all black\" / \"readback mismatch\"), including a follow-up test sending the identical colour into all four zone slots - which rules out \"only slot 0 is read\" and points at WmiBiosBackend.ZoneCount/EcDirectBackend.ZoneCount being hardcoded to 4 regardless of firmware topology, so HpWmiBios.SetColorTable's own payload declared \"4 zones\" (its byte 0) to a keyboard whose firmware reports exactly 1. IMPLEMENTED, PENDING CONFIRMATION (2026-09-25): WmiBiosBackend.ZoneCount now reads the live topology probe and SetColorTable's byte 0 is set from it instead of a hardcoded 4 - the 12-byte, 4-slot colour payload itself is UNCHANGED, since the real single-zone byte layout still isn't known; this only tests the one piece there is hard evidence for, that the firmware may be validating byte 0 against its own topology and discarding the whole write on a mismatch. Not yet confirmed on real hardware - if colour still fails after this, the byte-0 hypothesis is wrong and the real single-zone layout is still unknown. This is an architecture gap, not a fixable flag: HasFourZoneRgb has never gated zone COUNT, only whether zone lighting is offered at all, and the only alternative on this board's LightingCapability enum removes colour entirely - left at true. Discord 2026-06-03 reported fans stuck at max after long gaming session; v3.7.1 Discord 2026-06-07 logs showed non-reactive/0 RPM fan behavior after SetFanLevel(0,0), so V1 manual-zero floor clear is disabled pending a safer handoff sequence. 2026-10-12 probe result (#212, 4.4.5): count 1 with the colour directly after the count byte (offsets 1 to 3) lit the keyboard; the four-zone offset (25) did not. The one-zone layout is implemented in 4.5.0, IMPLEMENTED, PENDING RETEST by the 8BD4 owner. A second owner (#226, BIOS F.32, Ryzen 7 7840HS) confirms the board; both exports show level-only RPM, so SupportsRpmReadback is false."
            });

            // Victus 16 S/R (2023/2024), AMD Ryzen 7 8845HS + Radeon 780M + RTX 4070.
            // GitHub #191 (RaulMARK17): board previously resolved only via Family fallback
            // (Low confidence). Cross-referenced against the open-source "Ohman" project
            // (github.com/P4R1H/Ohman, docs/laptops.md), whose board list is itself sourced from
            // the Linux hp-wmi driver's own table of confirmed board IDs: 8C9C is grouped with
            // 8B2F/8BBE/8BD4/8BD5/8C99 as a "Victus 16 S/R (2023-2024)" board using the standard
            // no-quiet-mode Victus performance-mode byte scheme (0x00 default, 0x01 performance).
            // That confirms the firmware generation/mode-byte family, not a full capability
            // survey, so flags here are inherited conservatively from the same-generation,
            // same-vendor 8BD4 entry above rather than assumed - fan curves and GPU boost remain
            // unconfirmed on this exact board pending a real diagnostics export or Guided Fan
            // Verification run.
            AddModel(new ModelCapabilities
            {
                ProductId = "8C9C",
                ModelName = "HP Victus 16 (2023/2024) AMD",
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #191 - Victus 16 S/R (8C9C), Ryzen 7 8845HS + Radeon 780M + RTX 4070. Firmware generation/mode-byte family confirmed via cross-reference to Ohman (github.com/P4R1H/Ohman) citing Linux hp-wmi's board table; other flags conservatively inherited from the same-generation 8BD4 entry, not independently verified on this board yet."
            });

            // Victus 15/16 (2024+) Ryzen — board 8C2F is shared across BOTH chassis sizes.
            // GitHub Issue #110: Victus by HP Gaming Laptop 16-r0xxx — model not in capability database
            // GitHub Issue #155: the same ProductId 8C2F resolves for a 15" "Victus by HP Gaming
            //   Laptop 15-fb2xxx" (15-fb2082wm), so this entry is NOT 16-inch-specific despite its
            //   original name. Renamed accordingly so diagnostics stop reporting a 15" machine as a
            //   16" model. Capability flags are unchanged and still inherited from the #110 16"
            //   report — they have NOT been confirmed on the 15" chassis yet, so treat fan/RGB/
            //   thermal behavior on 15-fb2xxx as inferred until a reporter verifies it.
            AddModel(new ModelCapabilities
            {
                ProductId = "8C2F",
                ModelName = "HP Victus 15/16 (2024+) Ryzen (shared board)",
                ModelNamePattern = "16-r0",
                RequiredCpuVendor = CpuUndervoltProviderFactory.CpuVendor.AMD,
                ModelYear = 2024,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false, // Ryzen AMD
                HasFourZoneRgb = true,
                UserVerified = false,
                Notes = "GitHub #110 (16-r0xxx) + #155 (15-fb2082wm) — ProductId 8C2F is shared across the 15\" and 16\" Victus Ryzen 2024+ chassis. Capabilities were inferred from the 16\" report and are not yet confirmed on the 15\" chassis. Keyboard entry 8C2F already present in KeyboardModelDatabase. RequiredCpuVendor=AMD added after GitHub #172 (board 8BBE) showed the same \"16-r0\" WMI name pattern also matches an Intel machine, which must not inherit this AMD-only capability profile via the name-pattern fallback. GitHub #268 (2026-11-22): 15-fb2772nd, Ryzen 7 8845HS + RTX 4060, BIOS F.09, Guided Fan Verification 6/6, 85/100 on 5.0.1 (fan-level evidence; the 0x11 tachometers stay gated to F.08 until read on F.09)."
            });

            // Victus 16-r0xxx, Intel — the machine the RequiredCpuVendor guard above exists for.
            // GitHub #172 first showed this board sharing 8C2F's "16-r0" name pattern; #198 traced a
            // real ACPI-thermal-zone flip-flop bug on it (fixed in 4.4.0, not a database gap); #211
            // finally provided a real diagnostics export. Was Family fallback (IsKnownModel: no)
            // until this entry. Flags below are read directly from #211's export, not inherited from
            // a sibling: WMI fan writes confirmed available (FanCommandHistoryCount: 80, thermal
            // protection engaging/releasing correctly), V1 policy, SW fan control true. Curves, GPU
            // boost, RGB and undervolt are NOT in that export - stay conservative pending evidence.
            AddModel(new ModelCapabilities
            {
                ProductId = "8BBE",
                ModelName = "HP Victus 16-r0xxx Intel",
                ModelNamePattern = "16-r0",
                RequiredCpuVendor = CpuUndervoltProviderFactory.CpuVendor.Intel,
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true, // #279: Guided Fan Verification 6/6 on 5.0.4 (fan-level evidence)
                FanZoneCount = 2,
                SupportsRpmReadback = false, // #211 export: RPM is the V1 fan level x100 (estimated), no tachometer read
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #211 (2026-09-24) — Victus 16-r0xxx Intel, ProductId 8BBE (RTX 4060, BIOS F.31). Previously resolved only via Family fallback (see #172, #198). WMI fan control and V1 thermal policy confirmed live in this export; fan curves, GPU boost, RGB and undervolt are unconfirmed and left conservative. RequiredCpuVendor=Intel mirrors the guard 8C2F already carries for this board, from the other direction. GitHub #279 (2026-12-01): i5-13500H, RTX 4060, BIOS F.26, 5.0.4: Guided Fan Verification 6/6, 88/100 (fan-level evidence), so curves are on; GPU boost and MUX stay off (WMI answering is not evidence they work). ACPI zone TZ00_0 reads a static 27.9 C here and is kept from CPU authority by the cooler-zone window."
            });

            // GitHub #227 (ZycoJiun, 2026-10-12): Victus 16-r0xxx Intel with its own board ID. Until now it resolved by model name to
            // 8BBE at Low confidence. Measured in the export: i7-13700HX, RTX 4060, BIOS F.31, thermal policy V1, 2 fans, max fan level 55,
            // level readback works (20/20), RPM readback null, keyboard topology OneZoneWithNumpad (0x04). Curves, GPU boost and undervolt
            // stay off: not measured. Thermal protection fired at 92 and 96 C and released at 70 to 76 C in the same log.
            AddModel(new ModelCapabilities
            {
                ProductId = "8BC2",
                ModelName = "HP Victus 16-r0xxx Intel",
                ModelNamePattern = "16-r0",
                RequiredCpuVendor = CpuUndervoltProviderFactory.CpuVendor.Intel,
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                FanZoneCount = 2,
                SupportsRpmReadback = false,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #227 (2026-10-12) - Victus 16-r0xxx Intel, ProductId 8BC2 (i7-13700HX, RTX 4060, BIOS F.31). Measured: thermal policy V1, 2 fans, max level 55, level readback 20/20, RPM readback null (estimates only), keyboard topology OneZoneWithNumpad. Curves, GPU boost, undervolt and RGB colour are unconfirmed and left conservative. Ohman's notes list the board as working for basic controls (documentation only, not our evidence)."
            });

            // GitHub #223 (2026-10-06): HyperX OMEN 15-gb0xxx, Ryzen 7 260 / RTX 5060, BIOS F.05. Measured in the
            // export: thermal policy V0, firmware fan count 2, keyboard topology FourZoneWithNumpad (0x01) with the
            // WMI colour table readable. Not measured: fan RPM (readback null), any colour write, curves, the AMD
            // SMU power-table layout (the CPU provider detects Phoenix; STAPM limits are not confirmed).
            AddModel(new ModelCapabilities
            {
                ProductId = "8EEC",
                ModelName = "HyperX OMEN 15-gb0xxx",
                ModelNamePattern = "15-gb0",
                ModelYear = 2026,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #223 (2026-10-06) - HyperX OMEN 15-gb0xxx, Ryzen 7 260 / RTX 5060, BIOS F.05. Thermal policy V0, 2 fans and a four-zone-with-numpad keyboard topology read live; no colour write, RPM readback or SMU power-table evidence yet, so curves, undervolt and AMD power limits stay off until a Guided Fan Verification and an RGB check come back. Linux report (#238, 2026-10-26, Fedora 44, kernel 7.2.11, reporter names it OMEN 16 gb-0000, Ryzen 7 260 / RTX 5060): the kernel hp_wmi driver fails its thermal-profile setup with -22 because the firmware's WMBA method reads past its own 0x90-byte buffer (AE_AML_BUFFER_LIMIT); the dGPU stays near 35 W. A firmware/kernel-driver fault outside OmenCore; no flags changed. Follow-up (#238): omencore-cli diagnose reports full-control through the hp-wmi hwmon backend, and a manual 60% duty was audibly applied, but RPM and PWM duty still read 0 afterwards (tachometer readback not provided by the driver on this board)."
            });

            // GitHub #224 (2026-10-08): HyperX OMEN MAX 16-ak1xxx, Ryzen AI 7 450 / RTX 5070 Ti, BIOS F.03.
            // Measured in the export: thermal policy V1, firmware fan count 2, WMI GPU Power Boost readable (Maximum),
            // keyboard topology RgbPerKey (0x03). Not measured: fan RPM (readback null, estimated only), the per-key
            // keyboard path (no Primax HID device found), curves, MUX, undervolt. Kept conservative until a
            // Guided Fan Verification and an RGB check come back from the reporter.
            // Known boards from other open-source HP projects, identity only (no OmenCore export yet).

            AddModel(new ModelCapabilities
            {
                ProductId = "8C4D",
                ModelName = "OMEN Transcend 16-u1xxx",
                ModelYear = 2024,
                Family = OmenModelFamily.Transcend,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = false,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                UserVerified = false,
                Notes = "Board identity only: listed as a supported board by other open-source HP projects (omen-fan-control README, Linux hp-wmi board table); model name from those listings. No OmenCore export for this board yet, so every capability is left conservative until a Guided Fan Verification and an RGB check come back."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8BB3",
                ModelName = "OMEN Transcend 16-u0xxx",
                ModelYear = 2023,
                Family = OmenModelFamily.Transcend,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = false,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                UserVerified = false,
                Notes = "Board identity only: listed as a supported board by other open-source HP projects (omen-fan-control README, Linux hp-wmi board table); model name from those listings. No OmenCore export for this board yet, so every capability is left conservative until a Guided Fan Verification and an RGB check come back."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "88C8",
                ModelName = "OMEN 15-ek1xxx",
                ModelYear = 2021,
                Family = OmenModelFamily.Legacy,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = false,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                UserVerified = false,
                Notes = "Board identity only: listed as a supported board by other open-source HP projects (omen-fan-control README, Linux hp-wmi board table); model name from those listings. No OmenCore export for this board yet, so every capability is left conservative until a Guided Fan Verification and an RGB check come back."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8C99",
                ModelName = "HP Victus 16-r1xxx",
                ModelYear = 2024,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = false,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                UserVerified = false,
                Notes = "Board identity only: listed as a supported board by other open-source HP projects (omen-fan-control README, Linux hp-wmi board table); model name from those listings. No OmenCore export for this board yet, so every capability is left conservative until a Guided Fan Verification and an RGB check come back."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8BD5",
                ModelName = "HP Victus 16-s0xxx (8BD5)",
                ModelYear = 2023,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = false,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                UserVerified = false,
                Notes = "Board identity only: listed as a supported board by other open-source HP projects (omen-fan-control README, Linux hp-wmi board table); model name from those listings. No OmenCore export for this board yet, so every capability is left conservative until a Guided Fan Verification and an RGB check come back."
            });

            // GitHub #235 (toesucker47, 2026-10-21): HyperX OMEN 15-ga0xxx, ProductId 8F5C, Core Ultra 7 255H + RTX 5060 Laptop,
            // BIOS F.03. Measured in the export: thermal policy V0 (firmware reports no software fan control), 2 fans, max level 55,
            // WMI fan modes only, RPM estimated from the fan level, keyboard topology FourZoneWithNumpad (0x01) but the WMI
            // ColorTable write did not verify. The reporter says profile changes do not move the fans and the laptop overheats.
            AddModel(new ModelCapabilities
            {
                ProductId = "8F5C",
                ModelName = "HyperX OMEN 15-ga0xxx",
                ModelNamePattern = "15-ga0",
                RequiredCpuVendor = CpuUndervoltProviderFactory.CpuVendor.Intel,
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = false,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "GitHub #235 (2026-10-21) - HyperX OMEN 15-ga0xxx, ProductId 8F5C (Core Ultra 7 255H, RTX 5060 Laptop, BIOS F.03). Measured: thermal policy V0, 2 fans, max level 55, RPM estimated from level only, keyboard topology FourZoneWithNumpad but the WMI colour write did not read back, so keyboard colour is not offered. Guided Fan Verification 6/6 (83/100) is level-based only; the reporter says profile presets do not change fan behaviour and the laptop overheats, so fan control here is unproven. Previously the family fallback (Unknown Legacy, Low confidence). 2026-10-24: Max fan works but Performance/Gaming presets do not ramp the fans; the log showed 'Performance mode: nothing was applied (Direct EC writes disabled)', the same no-op #195 had, so the WMI thermal-policy fallback is enabled here (pending confirmation)."
            });

            // GitHub #230 (Projectorigins, 2026-10-14): HyperX OMEN 16-ap1xxx, Ryzen 7 8745HX + RTX 5060 Laptop + Radeon 610M,
            // BIOS F.04. Measured in the export: thermal policy V1, 2 fans, max level 55, fan level readback works, RPM readback
            // null (estimates only), keyboard topology FourZoneWithNumpad (0x01) with a WMI ColorTable write read back as verified.
            // Not measured: any visible colour change, curves, GPU power boost, MUX, undervolt (the PawnIO MSR module is Intel only).
            AddModel(new ModelCapabilities
            {
                ProductId = "8F21",
                ModelName = "HyperX OMEN 16-ap1xxx",
                ModelNamePattern = "16-ap1",
                RequiredCpuVendor = CpuUndervoltProviderFactory.CpuVendor.AMD,
                ModelYear = 2025,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = false,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #230 (2026-10-14) - HyperX OMEN 16-ap1xxx, ProductId 8F21 (Ryzen 7 8745HX, RTX 5060 Laptop, BIOS F.04). Measured: thermal policy V1, 2 fans, max level 55, fan level readback works, RPM readback null, keyboard topology FourZoneWithNumpad with a WMI ColorTable write read back as verified. Nobody has yet confirmed a visible colour change. Curves, GPU boost, MUX and undervolt are not measured and left off. Previously the family fallback (Unknown OMEN16, Low confidence)."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8E9F",
                ModelName = "HyperX OMEN MAX 16-ak1xxx",
                ModelNamePattern = "16-ak1",
                ModelYear = 2026,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = true,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #224 (2026-10-08) - HyperX OMEN MAX 16-ak1xxx, Ryzen AI 7 450 / RTX 5070 Ti, BIOS F.03. Thermal policy V1, 2 fans and WMI GPU Power Boost (Maximum) read live; keyboard reports RgbPerKey (0x03) but no Primax HID device was found, so colour control is not claimed. Fan curves, RPM readback, MUX, undervolt and RGB are unconfirmed and left off."
            });

            // GitHub #142 (export 2026-10-11, session 2026-10-05): HyperX OMEN MAX 16t-ah100, Core Ultra 9 290HX Plus /
            // RTX 5090, BIOS F.05. Measured: thermal policy V1 (V2 commands refused), firmware fan count 3, fan level
            // readback Fan1/Fan2 only, WMI GPU power set and verified at Extended3 (CustomTgp=1, PPAB=2), keyboard topology
            // RgbPerKey (0x03). The undervolt write failed (PawnIO MSR write, HRESULT 0x80070002) and the WMI colour table
            // was accepted but never verified (the reporter saw only static red). Not measured: real RPM, the third fan.
            AddModel(new ModelCapabilities
            {
                ProductId = "8E9A",
                ModelName = "HyperX OMEN MAX 16t-ah100",
                ModelNamePattern = "16t-ah1",
                ModelYear = 2026,
                Family = OmenModelFamily.OMEN2024Plus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 3,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = true,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #142 - HyperX OMEN MAX 16t-ah100 (290HX Plus / RTX 5090, BIOS F.05). Thermal policy V1, firmware fan count 3, WMI GPU power verified (Extended3) and a per-key keyboard topology read live; Guided Fan Verification 6/6 passed but RPM is estimated from level only. Only the CPU and GPU fan levels are evidenced - the third fan's control and speed are not. Undervolt writes failed (PawnIO MSR 0x80070002) and the WMI colour table was not verified, so curves, undervolt, MUX and RGB colour stay off until proven. Sensor note from the same export: the BIOS CPU reading (0x23 index 1) sat at a constant ~28 C (frozen 150-336 readings at idle) while the worker's LibreHardwareMonitor sensor read 38-39 C, so on this board index 1 is not the CPU die (it fits the Ambient index in GitHub #189); the existing OMEN MAX model override already makes the worker sensor the CPU authority, and fan decisions used it. 2026-10-13 (#142): the reporter confirms keyboard colour, brightness and the keyboard effects Confetti and Raindrop through the Darfon 0D62:30BF route (effects confirmed by readback). Per-key painting from the editor did not work in their test and the layout is still unverified."
            });

            // GitHub #225 (2026-10-10): OMEN by HP Laptop 16-b1xxx, i7-12700H / RTX 3060, BIOS F.25.
            // Measured in the export: thermal policy V1, firmware fan count 2, max fan level 55, WMI GPU power
            // set and read back (Medium, CustomTgp), keyboard topology FourZoneWithoutNumpad (0x02) with ColorSet
            // accepted. Not measured: real fan RPM (estimated only), a visual RGB confirmation, MUX use (the probe
            // says available but it was never switched), undervolt (MSR driver state inconsistent in the logs).
            AddModel(new ModelCapabilities
            {
                ProductId = "8A13",
                ModelName = "OMEN by HP Laptop 16-b1xxx",
                ModelNamePattern = "16-b1",
                ModelYear = 2022,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                SupportsGpuPowerBoost = true,
                HasMuxSwitch = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #225 (2026-10-10) - OMEN 16-b1xxx, i7-12700H / RTX 3060 Laptop, BIOS F.25. Thermal policy V1, 2 fans, max fan level 55, WMI GPU power set and verified (Medium) and a four-zone keyboard topology (0x02) read live. Guided Fan Verification 6/6 passed on 4.4.1 (second report, same day), and the reporter saw the RGB test pattern visibly change the keyboard colours, so four-zone colour via WMI is confirmed by eye. Fan RPM is estimated only, MUX was reported available but never exercised and undervolt state is unclear, so curves, MUX and undervolt stay off. 2026-10-12 (#225): the reporter confirms Guided Fan Verification 6/6 (82/100) and that the four keyboard zones visibly change colour. MUX stays off and the entry stays UserVerified=false because the rest is not confirmed."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "88F4",
                ModelName = "OMEN by HP Laptop 16-b0xxx (2021) Intel",
                ModelYear = 2021,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "Owner verification on the Ohman project (P4R1H/Ohman #123 and #147, 2026-11), i7-11800H, BIOS F.51. Firmware: thermal policy V1, software fan control yes, 2 fans, fan table top level 57, keyboard type 2 (four zones), graphics modes Hybrid and Discrete. The owner confirmed modes, Max, manual levels, a dragged curve, GPU power, lighting zones and effects, and fans back to normal after exit; power gain did not work. No OmenCore report yet. MUX and GPU Power Boost stay off until one confirms them."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8912",
                ModelName = "OMEN by HP Laptop 16-c0xxx (2021) AMD",
                ModelYear = 2021,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "Owner verification on the Ohman project (P4R1H/Ohman #65, 2026-09), Ryzen 9 5900HX + RTX 3070 Laptop, BIOS F.27. Firmware: thermal policy V1, software fan control yes, 2 fans, fan table top level 57, keyboard type 2 (four zones), no graphics switching offered (0x52 refused). The owner confirmed modes, Max, manual levels, a dragged curve, power gain, lighting effects and fans back to normal after exit; the four zone colours work but did not line up with the physical zones in that app. No OmenCore report yet. GPU Power Boost stays off until one confirms it."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8902",
                ModelName = "OMEN by HP Laptop 16-c0xxx (2021) AMD, Radeon RX 6600M",
                ModelYear = 2021,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #285 (ivano852-sudo, 2026-12), Ryzen 7 5800H + Radeon RX 6600M, BIOS F.27, OmenCore 5.0.4. Firmware: thermal policy V1, 2 fans, fan table top level 55, keyboard topology FourZoneWithoutNumpad (0x02); WMI colour writes read back correctly. The owner saw modes switch and a curve change fan behaviour; Guided Fan Verification readback lagged the targets (level estimates only, no tachometer). Sibling of 8912 (16-c0 AMD, NVIDIA). MUX and GPU Power Boost stay off until an owner confirms them."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8BAC",
                ModelName = "OMEN by HP Gaming Laptop 16-wf0xxx (2023) Intel",
                ModelYear = 2023,
                Family = OmenModelFamily.OMEN16,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "Owner verification on the Ohman project (P4R1H/Ohman #172, 2026-12), BIOS F.28, on Linux. Firmware: thermal policy V1, 2 fans, fan table top level 62 (about 6200 rpm); Max reached 6000/6300 rpm, manual 50% held about 3100 rpm, a dragged curve and four keyboard zones worked. The OMEN 2018-2022 EC map does not fit this board (fan readings of 18000+ rpm), so EC fan control stays off. No OmenCore report yet. MUX and GPU Power Boost stay off until an owner confirms them."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "8C9D",
                ModelName = "Victus by HP Gaming Laptop 16-s1xxx (2024) AMD",
                ModelYear = 2024,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "Owner verification on the Ohman project (P4R1H/Ohman #175, 2026-12), Ryzen 5 8645HS + RTX 3050 6GB, BIOS F.18. Firmware: thermal policy V1 (eco and balanced share mode byte 0x30), 2 fans, one-zone keyboard lighting. The owner confirmed modes, Max, manual levels, a dragged curve, lighting and fans back to normal after exit. Same series as 8C9C (#283). No OmenCore report yet. MUX and GPU Power Boost stay off until an owner confirms them."
            });

            AddModel(new ModelCapabilities
            {
                ProductId = "88DB",
                ModelName = "HP Victus 16 (2022)",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = true, // Victus 16 has 4-zone
                UserVerified = true
            });

            // Victus 16-e0xxx family reported as unresolved (Issue #128).
            // Keep conservative feature flags until confirmed by hardware reports.
            AddModel(new ModelCapabilities
            {
                ProductId = "88EC",
                ModelName = "HP Victus 16-e0xxx",
                ModelNamePattern = "16-e0",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "Issue #128 — explicit Victus 16-e0xxx mapping (88EC) to avoid low-confidence family fallback; feature flags intentionally conservative pending field verification. A follow-up diagnostics export confirmed 'Performance mode Balanced: nothing was applied (Direct EC writes disabled)' live in the field - this board never got the AllowDecoupledWmiThermalPolicyFallback fix already applied to 8DCD/8C30/878C/8600, so switching modes had no effect at all since Direct EC is (correctly) disabled here and no fallback path was enabled to compensate."
            });
            
            // GitHub #273 (2026-11-25): Victus 16-e0xxx AMD on board 88EB (Ryzen 5 5600H, GTX 1650, BIOS F.25). It used to
            // borrow the 88EC entry by name and passed Guided Fan Verification 6/6 on that profile, so this entry copies it.
            // No ModelNamePattern: other 16-e0 boards keep resolving to 88EC by name.
            AddModel(new ModelCapabilities
            {
                ProductId = "88EB",
                ModelName = "HP Victus 16-e0xxx AMD (88EB)",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                MaxFanLevel = 55,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "GitHub #273 (2026-11-25), 5.0.2 export: Victus 16-e0xxx, board 88EB, Ryzen 5 5600H + GTX 1650, BIOS F.25. Measured: thermal policy V0, 2 fans, max level 55, level readback works, RPM readback null (estimates only), keyboard topology Normal (0x00). Guided Fan Verification 6/6 (2200/3300/4500 RPM estimates) while resolving to the 88EC entry, whose flags this copies. Curves on as in 88EC; GPU boost, MUX and undervolt left off: not measured."
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            AddModel(new ModelCapabilities
            {
                ProductId = "88ED",
                ModelName = "HP Victus 16-e0xxx",
                ModelNamePattern = "16-e0",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanCurves = true,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                AllowDecoupledWmiThermalPolicyFallback = true,
                UserVerified = false,
                Notes = "GitHub #209 — HP Victus 16-e0005np / ProductId 88ED, Ryzen 7 5800H + RTX 3050 Ti. Exact conservative sibling of 88EC/88EE added so model identity resolves by ProductId instead of low-confidence 16-e0 model-name pattern; flags mirror 88EC's (including the AllowDecoupledWmiThermalPolicyFallback fix, since 88EC needed it for Performance-mode switching to do anything at all) rather than granting anything new — no live capability probe or field-validation-script run from this board yet."
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            AddModel(new ModelCapabilities
            {
                ProductId = "88EE",
                ModelName = "HP Victus 16-e0194nw",
                ModelNamePattern = "16-e0",
                ModelYear = 2022,
                Family = OmenModelFamily.Victus,
                SupportsFanControlWmi = true,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsIndependentFanCurves = false,
                FanZoneCount = 2,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                SupportsUndervolt = false,
                HasFourZoneRgb = false,
                HasKeyboardBacklight = true,
                UserVerified = false,
                Notes = "GitHub #140 - HP Victus 16-e0194nw / ProductId 88EE. Exact conservative sibling of 88EC added so model identity resolves by ProductId instead of low-confidence 16-e0 model-name pattern; feature flags remain conservative pending field verification."
            });

            // OMEN Desktop Series (WMI fan control + desktop RGB)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new ModelCapabilities
            {
                ProductId = "DESKTOP-25L",
                ModelName = "OMEN 25L Desktop",
                ModelYear = 2021,
                Family = OmenModelFamily.Desktop,
                SupportsFanControlWmi = false, // v3.6.3 safety gate: desktop fan writes disabled pending validation
                SupportsFanControlEc = false, // Desktop EC registers differ from laptops
                SupportsFanCurves = false,
                SupportsRpmReadback = true, // WMI RPM readback available
                SupportsPerformanceModes = true,
                HasMuxSwitch = false,
                SupportsGpuPowerBoost = false,
                HasKeyboardBacklight = false,
                HasFourZoneRgb = false,
                Notes = "OMEN 25L Desktop - fan writes disabled by v3.6.3 safety gate; RPM telemetry/performance modes only pending hardware validation."
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "DESKTOP-30L",
                ModelName = "OMEN 30L Desktop",
                ModelYear = 2022,
                Family = OmenModelFamily.Desktop,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = true,
                SupportsPerformanceModes = true,
                HasKeyboardBacklight = false,
                Notes = "OMEN 30L Desktop - fan writes disabled by v3.6.3 safety gate; RPM telemetry/performance modes only pending hardware validation."
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "DESKTOP-35L",
                ModelName = "OMEN 35L Desktop",
                ModelYear = 2023,
                Family = OmenModelFamily.Desktop,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = true,
                SupportsPerformanceModes = true,
                HasKeyboardBacklight = false,
                Notes = "OMEN 35L Desktop - fan writes disabled by v3.6.3 safety gate; RPM telemetry/performance modes only pending hardware validation."
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "DESKTOP-40L",
                ModelName = "OMEN 40L Desktop",
                ModelYear = 2023,
                Family = OmenModelFamily.Desktop,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = true,
                SupportsPerformanceModes = true,
                HasKeyboardBacklight = false,
                Notes = "OMEN 40L Desktop - fan writes disabled by v3.6.3 safety gate; RPM telemetry/performance modes only pending hardware validation."
            });
            
            AddModel(new ModelCapabilities
            {
                ProductId = "DESKTOP-45L",
                ModelName = "OMEN 45L Desktop",
                ModelYear = 2023,
                Family = OmenModelFamily.Desktop,
                SupportsFanControlWmi = false,
                SupportsFanControlEc = false,
                SupportsFanCurves = false,
                SupportsRpmReadback = true,
                SupportsPerformanceModes = true,
                HasKeyboardBacklight = false,
                Notes = "OMEN 45L Desktop - fan writes disabled by v3.6.3 safety gate; RPM telemetry/performance modes only pending hardware validation."
            });
        }
        
        private static void AddModel(ModelCapabilities model)
        {
            _knownModels[model.ProductId] = model;
        }
        
/// <summary>
        /// Get capabilities for a specific model by Product ID.
        /// Returns default capabilities if model not found.
        /// </summary>
        public static ModelCapabilities GetCapabilities(string productId)
        {
            if (string.IsNullOrEmpty(productId))
                return DefaultCapabilities;
                
            if (_knownModels.TryGetValue(productId.ToUpperInvariant(), out var caps))
                return caps;
                
            return DefaultCapabilities;
        }
        
        /// <summary>
        /// Resolve the best database profile from raw identity inputs.
        /// Exact ProductId wins unless the ProductId is known to be shared across model families.
        /// </summary>
        public static ModelCapabilities? GetPreferredCapabilities(string? productId, string? wmiModelName) =>
            GetPreferredCapabilities(productId, wmiModelName, CpuUndervoltProviderFactory.DetectVendorOnly());

        /// <summary>
        /// Resolve the best database profile from raw identity inputs, given a known CPU vendor.
        /// Exact ProductId wins unless the ProductId is known to be shared across model families.
        /// </summary>
        public static ModelCapabilities? GetPreferredCapabilities(
            string? productId, string? wmiModelName, CpuUndervoltProviderFactory.CpuVendor cpuVendor)
        {
            ModelCapabilities? productIdMatch = null;
            var hasExactProductId = !string.IsNullOrWhiteSpace(productId) &&
                _knownModels.TryGetValue(productId.Trim(), out productIdMatch);

            if (hasExactProductId && !IsAmbiguousProductId(productId!))
                return productIdMatch;

            var modelNameMatch = GetCapabilitiesByModelName(wmiModelName ?? string.Empty, cpuVendor);
            if (modelNameMatch != null)
                return modelNameMatch;

            return hasExactProductId ? productIdMatch : null;
        }

        /// <summary>
        /// True on a Victus whose entry does not opt in to GPU Power Boost. Every path that writes the boost
        /// level has to ask, not only the page that shows the control (#299).
        /// </summary>
        public static bool VictusBlocksGpuPowerBoost(OmenCore.Models.SystemInfo? info) =>
            info?.IsHpVictus == true &&
            GetPreferredCapabilities(info.ProductName, info.Model)?.SupportsGpuPowerBoost != true;

        /// <summary>
        /// Get capabilities by matching the WMI model name pattern.
        /// Use this when ProductId doesn't accurately identify the model.
        /// </summary>
        public static ModelCapabilities? GetCapabilitiesByModelName(string wmiModelName) =>
            GetCapabilitiesByModelName(wmiModelName, CpuUndervoltProviderFactory.DetectVendorOnly());

        /// <summary>
        /// Get capabilities by matching the WMI model name pattern, skipping any entry whose
        /// <see cref="ModelCapabilities.RequiredCpuVendor"/> doesn't match the running system's CPU
        /// vendor. Use this when ProductId doesn't accurately identify the model.
        /// </summary>
        public static ModelCapabilities? GetCapabilitiesByModelName(
            string wmiModelName, CpuUndervoltProviderFactory.CpuVendor cpuVendor)
        {
            if (string.IsNullOrEmpty(wmiModelName))
                return null;

            // Check all models for pattern match
            foreach (var model in _knownModels.Values)
            {
                if (string.IsNullOrEmpty(model.ModelNamePattern) ||
                    !wmiModelName.Contains(model.ModelNamePattern, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (model.RequiredCpuVendor.HasValue && model.RequiredCpuVendor.Value != cpuVendor)
                {
                    continue;
                }

                return model;
            }

            return null;
        }
        
        /// <summary>
        /// Get capabilities by model family (fallback when Product ID and WMI name pattern are
        /// both unknown, but the family itself was resolved).
        ///
        /// GitHub #182: this used to pick "the first model of this family" in dictionary order
        /// as a template and clone essentially all of its feature flags — MUX switch, GPU Power
        /// Boost, 4-zone RGB, per-key RGB, undervolt support, direct EC fan control, custom fan
        /// curves. Whichever board happened to be enumerated first for that family decided what
        /// every *other*, completely different, unverified board in that family claimed to
        /// support. An OMEN17 board from 2019 (i9-9880H + RTX 2080) inherited GPU Power Boost as
        /// "Supported" this way — the reporter's OmenMon probe showed the underlying BIOS call
        /// failing outright on that exact hardware.
        ///
        /// Only WMI BIOS fan-mode switching and OEM performance profiles are safe to assume
        /// family-wide (matching the existing precedent at the OMEN Slim 16 8D40 entry: "core
        /// WMI fan/profile control already works via family fallback, so that much is shared" —
        /// explicitly followed by a warning not to assume MUX switch, GPU TGP range, undervolt,
        /// or keyboard RGB just because two boards share a family or WMI command generation).
        /// Fan zone count is kept too since it reflects a physical layout convention
        /// (CPU+GPU fans) that's stable across nearly every family member, not a write-gated
        /// feature claim. Everything else defaults to false/null here regardless of what the
        /// template board supports, until a real ProductId entry confirms it for this board.
        /// </summary>
        public static ModelCapabilities GetCapabilitiesByFamily(OmenModelFamily family)
        {
            // Find first model of this family as template
            var templateModel = _knownModels.Values.FirstOrDefault(m => m.Family == family);
            if (templateModel != null)
            {
                // Clone only what's genuinely safe to assume family-wide; every write-capable
                // or hardware-specific claim is a conservative default, not inherited from
                // whichever board happened to be the template.
                return new ModelCapabilities
                {
                    ProductId = "FAMILY_" + family.ToString().ToUpperInvariant(),
                    ModelName = $"Unknown {family} Model",
                    ModelYear = templateModel.ModelYear,
                    Family = family,
                    SupportsFanControlWmi = templateModel.SupportsFanControlWmi,
                    SupportsFanControlEc = false,
                    SupportsFanCurves = false,
                    SupportsIndependentFanCurves = false,
                    FanZoneCount = templateModel.FanZoneCount,
                    SupportsPerformanceModes = templateModel.SupportsPerformanceModes,
                    AllowDecoupledWmiThermalPolicyFallback = false,
                    AllowV1AutoModeFloorClear = null,
                    HasMuxSwitch = false,
                    SupportsGpuPowerBoost = false,
                    HasFourZoneRgb = false,
                    HasPerKeyRgb = false,
                    SupportsUndervolt = false,
                    SupportsTccOffset = false,
                    SupportsPowerLimits = false,
                    UserVerified = false,
                    Notes = $"Family match only (no ProductId or WMI name-pattern match) - conservative defaults; only WMI fan-mode switching and performance profiles are assumed to work, everything else needs this exact board added to the database"
                };
            }

            return DefaultCapabilities;
        }
        
        // Boards that other open-source HP control projects (Ohman's supported-laptops table) and the Linux hp-wmi driver
        // (its OMEN/Victus board tables, which come from HP's own OMEN Command Center capability list) name, and that have
        // no entry of their own here. They are deliberately NOT in _knownModels: an exact entry would outrank the
        // model-name patterns, and several boards reach richer profiles that way today (EC fan control on 2019 boards,
        // curves and MUX on 2023+ boards). They only replace the anonymous family fallback, with the same flags.
        private static readonly (string Id, string Name, OmenModelFamily Family, int Year)[] _listedBoards =
        {
            ("84DA", "OMEN 15/17 (2017-2018 generation)", OmenModelFamily.Legacy, 0),
            ("84DB", "OMEN 15/17 (2017-2018 generation)", OmenModelFamily.Legacy, 0),
            ("84DC", "OMEN 15/17 (2017-2018 generation)", OmenModelFamily.Legacy, 0),
            ("8572", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 0),
            ("8573", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 0),
            ("8575", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 0),
            ("8601", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 2019),
            ("8602", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 2019),
            ("8604", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 2019),
            ("8605", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 2019),
            ("8606", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 2019),
            ("8607", "OMEN 15/17 (2018-2019 generation, forced V0 thermal policy by HP)", OmenModelFamily.Legacy, 2019),
            ("860A", "OMEN 15/17 (2018-2019 generation)", OmenModelFamily.Legacy, 2019),
            ("8746", "OMEN 15/17 (2019-2020 generation, forced V0 thermal policy by HP)", OmenModelFamily.Legacy, 0),
            ("8747", "OMEN 15/17 (2019-2020 generation, forced V0 thermal policy by HP)", OmenModelFamily.Legacy, 0),
            ("8748", "OMEN 15/17 (2019-2020 generation, forced V0 thermal policy by HP)", OmenModelFamily.Legacy, 0),
            ("8749", "OMEN 15/17 (2019-2020 generation, forced V0 thermal policy by HP)", OmenModelFamily.Legacy, 0),
            ("874A", "OMEN 15/17 (2019-2020 generation, forced V0 thermal policy by HP)", OmenModelFamily.Legacy, 0),
            ("8788", "OMEN 15/17 (2019-2020 generation)", OmenModelFamily.Legacy, 0),
            ("878B", "OMEN 15/17 (2019-2020 generation)", OmenModelFamily.Legacy, 0),
            ("87B5", "OMEN 15/17 (2019-2020 generation)", OmenModelFamily.Legacy, 0),
            ("886B", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("886C", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("88CB", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("88F5", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("88F6", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("88FD", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("88FE", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("88FF", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("8900", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("8901", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("8917", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("8918", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("8949", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("894A", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("89EB", "OMEN 15/17 (2020-2021 generation)", OmenModelFamily.Legacy, 0),
            ("8A17", "OMEN 15/17 (2021 generation)", OmenModelFamily.Legacy, 2021),
            ("8A42", "OMEN 16 (2021-2022)", OmenModelFamily.OMEN16, 2022),
            ("8A4C", "OMEN 16 (2021-2022)", OmenModelFamily.OMEN16, 2022),
            ("8BAA", "OMEN 16 (2023-2025)", OmenModelFamily.OMEN16, 0),
            ("8C78", "OMEN 16-wf1xxx (2024)", OmenModelFamily.OMEN16, 2024),
            ("8D3F", "OMEN (2025 generation)", OmenModelFamily.OMEN2024Plus, 0),
            ("8F1C", "OMEN (2025 generation)", OmenModelFamily.OMEN2024Plus, 0),
            ("8A3D", "HP Victus 15-fb0xxx", OmenModelFamily.Victus, 2022),
            ("8A3F", "HP Victus 15/16", OmenModelFamily.Victus, 0),
            ("8B2F", "HP Victus 16 (2023-2024)", OmenModelFamily.Victus, 0),
            ("8D07", "HP Victus 15/16", OmenModelFamily.Victus, 0),
            ("8DCF", "HP Victus 15/16", OmenModelFamily.Victus, 0),
            ("8DE1", "HP Victus 15/16", OmenModelFamily.Victus, 0),
            ("8E5C", "HP Victus 15/16", OmenModelFamily.Victus, 0),
        };

        /// <summary>
        /// A board that other HP control projects and the Linux kernel name but this database has no entry for, with the
        /// conservative family-default flags and a proper name. Null for any board this database already knows, so it
        /// can never shadow an exact entry or a model-name pattern (callers use it only where the family fallback would
        /// otherwise apply).
        /// </summary>
        public static ModelCapabilities? GetListedBoard(string? productId)
        {
            if (string.IsNullOrWhiteSpace(productId))
                return null;

            var id = productId.Trim();
            if (_knownModels.ContainsKey(id))
                return null;

            foreach (var (boardId, name, family, year) in _listedBoards)
            {
                if (!string.Equals(boardId, id, StringComparison.OrdinalIgnoreCase))
                    continue;

                var caps = GetCapabilitiesByFamily(family);
                if (ReferenceEquals(caps, DefaultCapabilities)) return null; // never edit the shared default
                caps.ProductId = boardId;
                caps.ModelName = name;
                if (year != 0) caps.ModelYear = year;
                caps.Notes = "Board named by other open-source HP control projects and the Linux hp-wmi driver; no OmenCore field report yet. " +
                             "Behaviour is the conservative family default (WMI fan-mode switching and performance profiles only) until an export confirms more. " +
                             "Send a diagnostics export to have this board promoted to a full entry.";
                return caps;
            }

            return null;
        }

        /// <summary>
        /// Check if a Product ID is in the database.
        /// </summary>
        public static bool IsKnownModel(string productId)
        {
            return !string.IsNullOrEmpty(productId) && 
                   _knownModels.ContainsKey(productId.ToUpperInvariant());
        }

        public static bool IsAmbiguousProductId(string? productId)
        {
            return !string.IsNullOrWhiteSpace(productId) && _ambiguousProductIds.Contains(productId.Trim());
        }
        
        /// <summary>
        /// Get all known models (for diagnostics/reporting).
        /// </summary>
        public static IReadOnlyCollection<ModelCapabilities> GetAllModels()
        {
            return _knownModels.Values.ToList().AsReadOnly();
        }
        
        /// <summary>
        /// Get models by family.
        /// </summary>
        public static IEnumerable<ModelCapabilities> GetModelsByFamily(OmenModelFamily family)
        {
            return _knownModels.Values.Where(m => m.Family == family);
        }
    }
}
