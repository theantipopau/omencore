using System;
using System.Collections.Generic;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Management.Infrastructure;
using Microsoft.Win32;
using Microsoft.Management.Infrastructure.Options;
using OmenCore.Services;
using OmenCore.Services.Diagnostics;

namespace OmenCore.Hardware
{
    /// <summary>
    /// HP OMEN WMI BIOS interface for fan control and system management.
    /// Uses the direct hpqBIntM WMI interface like OmenMon project.
    /// 
    /// Based on HP ACPI\PNP0C14 driver interface documented by OmenMon project.
    /// Uses CIM (Common Information Model) for WMI communication.
    /// 
    /// NOTE: 2023+ OMEN models (13th gen Intel and newer) require periodic "heartbeat"
    /// WMI queries to keep fan control unlocked.
    /// 
    /// This class uses a singleton pattern to avoid multiple heartbeat timers.
    /// </summary>
    public class HpWmiBios : IHpWmiBios, IDisposable
    {
        private readonly LoggingService? _logging;
        private bool _isAvailable;
        private bool _disposed;
        
        // Singleton instance tracking
        private static HpWmiBios? _sharedInstance;
        private static readonly object _instanceLock = new();
        private static int _instanceCount = 0;
        
        // CIM session for WMI access (same as OmenMon)
        private CimSession? _cimSession;
        private CimInstance? _biosData;
        private CimInstance? _biosMethods;
        
        // Legacy WMI fallback for BIOS F.15+
        private bool _useLegacyWmi = false;
        private static int _legacyFallbackTransitionLogged;
        private static int _legacyFallbackSuccessLogged;
        
        // Error throttling to reduce log spam
        private DateTime _lastErrorLog = DateTime.MinValue;
        private int _errorCount = 0;
        private const int ErrorLogIntervalSeconds = 30;
        
        // Track WMI command failures
        private int _consecutiveFailures = 0;
        private const int MaxConsecutiveFailures = 5;
        private bool _wmiCommandsDisabled = false;
        private long _wmiRetryAtMs;
        internal const long WmiRetryIntervalMs = 60_000;
        
        // BIOS Reliability Tracking (v2.7.0)
        private long _totalCommandAttempts = 0;
        private long _totalCommandSuccesses = 0;
        private long _totalCommandFailures = 0;
        private readonly object _statsLock = new();
        private DateTime _statsResetTime = DateTime.Now;

        // Per-command history for diagnostics export (covers every BIOS command routed
        // through SendBiosCommand/SendBiosCommandLegacy, including Battery Care - this is
        // the only place that bug evidence like GitHub #145's Battery Care WMI failure can
        // be captured, since the failure happens inside this chokepoint, not in the caller).
        private readonly List<WmiCommandHistoryEntry> _commandHistory = new();
        private const int MaxCommandHistoryEntries = 50;
        
        // Heartbeat timer for 2023+ models
        private Timer? _heartbeatTimer;
        private const int HeartbeatIntervalMs = 60000; // 60 seconds
        private bool _heartbeatEnabled = false;
        
        // Heartbeat health tracking (v2.7.0)
        private int _consecutiveHeartbeatFailures = 0;
        private DateTime _lastSuccessfulHeartbeat = DateTime.MinValue;
        private volatile WmiHeartbeatHealth _heartbeatHealth = WmiHeartbeatHealth.Unknown;

        // HP WMI constants (from OmenMon)
        private const string BIOS_NAMESPACE = @"root\wmi";
        private const string BIOS_DATA = "hpqBDataIn";
        private const string BIOS_DATA_FIELD = "hpqBData";
        private const string BIOS_METHOD = "hpqBIOSInt";
        private const string BIOS_METHOD_CLASS = "hpqBIntM";
        private const string BIOS_METHOD_INSTANCE = @"ACPI\PNP0C14\0_0";
        private const string BIOS_RETURN_CODE_FIELD = "rwReturnCode";
        
        // Pre-defined shared secret for BIOS authorization (from OmenMon)
        private static readonly byte[] BiosSign = new byte[4] { 0x53, 0x45, 0x43, 0x55 }; // "SECU"
        
        /// <summary>
        /// BIOS command identifiers (from OmenMon BiosData.cs).
        /// </summary>
        public enum BiosCmd : uint
        {
            Default = 0x20008,   // Most commands (131080)
            Keyboard = 0x20009,  // Keyboard-related (131081)
            Legacy = 0x00001,    // Earliest implemented (1)
            GpuMode = 0x00002    // Graphics mode switch (2)
        }
        
        // Command type IDs (second parameter in Send method)
        private const uint CMD_FAN_GET_COUNT = 0x10;
        private const uint CMD_VICTUS_FAN_TACHOMETER = 0x11;
        private const uint CMD_FAN_SET_LEVEL = 0x2E;  // SetFanLevel (OmenMon 0x2E)
        private const uint CMD_FAN_GET_LEVEL = 0x2D;  // GetFanLevel (OmenMon 0x2D)
        private const uint CMD_FAN_GET_TABLE = 0x2F;  // Firmware fan table (documented by the Linux hp-wmi driver)
        private const uint CMD_FAN_GET_LEVEL_V2 = 0x37; // GetFanLevel V2 (OMEN Max 2025+)
        private const uint CMD_FAN_GET_RPM = 0x38;    // GetFanRPM direct (OMEN Max 2025+)
        private const uint CMD_FAN_MODE_SET = 0x1A;   // SetFanMode (OmenMon 0x1A)
        private const uint CMD_FAN_MAX_GET = 0x26;    // GetMaxFan (OmenMon 0x26)
        private const uint CMD_FAN_MAX_SET = 0x27;    // SetMaxFan (OmenMon 0x27)
        private const uint CMD_SYSTEM_GET_DATA = 0x28;
        private const uint CMD_POWER_LIMITS_SET = 0x29; // {PL1, PL2, PL4, concurrent}, 0xFF = unchanged
        private const uint CMD_GPU_GET_POWER = 0x21;  // GetGpuPower (OmenMon 0x21)
        private const uint CMD_GPU_SET_POWER = 0x22;  // SetGpuPower (OmenMon 0x22)
        private const uint CMD_GPU_GET_MODE = 0x52;   // GetGpuMode - uses Legacy cmd
        private const uint CMD_ADAPTER_GET = 0x0F;    // GetAdapter (smart adapter status + wattage) - uses Legacy cmd
        private const uint CMD_GPU_SET_MODE = 0x52;   // SetGpuMode - uses GpuMode cmd
        private const uint CMD_TEMP_GET = 0x23;       // GetTemperature (OmenMon 0x23)
        private const uint CMD_BACKLIGHT_SET = 0x05;  // SetBacklight - uses Keyboard cmd
        private const uint CMD_COLOR_GET = 0x02;      // GetColorTable - uses Keyboard cmd
        private const uint CMD_COLOR_SET = 0x03;      // SetColorTable - uses Keyboard cmd
        private const uint CMD_KBD_TYPE_GET = 0x01;   // GetKbdType - uses Keyboard cmd
        private const uint CMD_KBD_PLATFORM_INFO = 0x2B; // Keyboard lighting topology - uses Default cmd
        private const uint CMD_BRIGHTNESS_GET = 0x04; // GetBrightness - uses Keyboard cmd (v2.9.0)
        private const uint CMD_HAS_BACKLIGHT = 0x06;  // HasBacklight / GetLedAnimation - uses Keyboard cmd
        private const uint CMD_ANIMATION_SET = 0x07;  // SetLedAnimation - uses Keyboard cmd (v2.9.0)
        private const uint CMD_IDLE_SET = 0x31;       // SetIdle (OmenMon 0x31)
        private const uint CMD_BATTERY_CARE = 0x24;   // Battery care mode (charge limit)
        private const uint CMD_OVERDRIVE_GET = 0x35;  // GetOverdrive - display overdrive status
        private const uint CMD_OVERDRIVE_SET = 0x36;  // SetOverdrive - enable/disable display overdrive

        /// <summary>
        /// Fan performance mode enumeration.
        /// On Thermal Policy Version 1 systems, only Default, Performance, and Cool are used.
        /// </summary>
        public enum FanMode : byte
        {
            LegacyDefault = 0x00,
            LegacyPerformance = 0x01,
            LegacyCool = 0x02,
            LegacyQuiet = 0x03,
            Default = 0x30,        // Balanced
            Performance = 0x31,   // High performance
            Cool = 0x50           // Quiet/Cool mode
        }

        /// <summary>
        /// GPU power preset levels.
        /// Standard levels work on most models. Extended levels may be available on RTX 4080/5080.
        /// </summary>
        public enum GpuPowerLevel : byte
        {
            /// <summary>Base TGP only (no boost).</summary>
            Minimum = 0x00,
            
            /// <summary>Custom TGP enabled (+15W on most models).</summary>
            Medium = 0x01,
            
            /// <summary>Custom TGP + PPAB enabled (Dynamic Boost, +15-25W depending on model).</summary>
            Maximum = 0x02,
            
            /// <summary>Extended boost level 3 (RTX 4080/5080 may support +25W or more).</summary>
            Extended3 = 0x03,
            
            /// <summary>Extended boost level 4 (future models).</summary>
            Extended4 = 0x04
        }

        /// <summary>
        /// Build the 4-byte <c>Default 0x22</c> GPU power payload.
        /// </summary>
        /// <remarks>
        /// Three things about this payload that are easy to re-derive incorrectly:
        ///
        /// <para><b>Byte 2 (<c>dState</c>) is hardcoded to 1, matching HP.</b> It is not a knob. On
        /// MAX-series firmware the 0x22 handler sets the ACPI <c>DSTA</c> field and then immediately
        /// calls the EC query that overwrites <c>DSTA</c> from the EC's own adapter verdict, so the
        /// value written here does not survive the call that writes it. Verified on both a compliant
        /// and an under-rated adapter. Do not add a parameter for it expecting to steer anything.</para>
        ///
        /// <para><b>Byte 3 is a GPS temperature threshold in °C, not a spare byte.</b> The
        /// <c>peakTemperature</c> naming here is correct; a firmware note describing it as a spare is
        /// wrong on this board. This method sends 0. See <see cref="HpGpsTemperatureThresholdC"/> for
        /// what HP sends and why matching it is deferred.</para>
        ///
        /// <para><b>0x22 is not always 4 bytes.</b> HP has a second call site (<c>SetTGPAsync</c>)
        /// that issues the same command with a single byte. Nothing here needs that arity today, but
        /// code reading a 0x22 payload out of a trace should not assume it is 4 bytes wide.</para>
        /// </remarks>
        public static (byte customTgp, byte ppab, byte dState, byte peakTemperature) BuildGpuPowerPayload(GpuPowerLevel level)
        {
            byte customTgp = 0;
            byte ppab = 0;

            switch (level)
            {
                case GpuPowerLevel.Minimum:
                    customTgp = 0;
                    ppab = 0;
                    break;
                case GpuPowerLevel.Medium:
                    customTgp = 1;
                    ppab = 0;
                    break;
                case GpuPowerLevel.Maximum:
                    customTgp = 1;
                    ppab = 1;
                    break;
                case GpuPowerLevel.Extended3:
                case GpuPowerLevel.Extended4:
                    customTgp = 1;
                    ppab = (byte)(level - GpuPowerLevel.Maximum + 1);
                    break;
            }

            // Byte 3 stays 0. See HpGpsTemperatureThresholdC for what HP sends and why matching it
            // is deferred rather than declined.
            return (customTgp, ppab, 0x01, 0x00);
        }

        /// <summary>
        /// The GPS temperature threshold (°C) written in byte 3 of the <c>Default 0x22</c> payload -
        /// HP's <c>GpsMaxTemperature</c>, the un-throttled setpoint.
        ///
        /// <para>Byte 3 is not a per-preset constant in HP's code. It is the output of their
        /// <c>IRHandler</c>, a closed loop driven by the chassis infra-red (skin) temperature sensor,
        /// bounded by two <c>PlatformSettings</c> values (<c>GpsMaxTemperature = 87</c>,
        /// <c>GpsMinTemperature = 75</c>, both JSON-overridable per platform):</para>
        /// <code>
        /// IrTemp >= Overheat        -> GpsMinTemperature (75), and dState may be bumped
        /// Gps &lt;= IrTemp &lt; Overheat  -> clamp(GpuTemp - irGap, 75, 87)
        /// IrTemp &lt;= Release         -> GpsMaxTemperature (87)
        /// </code>
        ///
        /// <para><b>Recorded, deliberately not applied.</b> Sending 87 is not simply "matching HP",
        /// and three things argue against it until someone measures:</para>
        /// <list type="bullet">
        /// <item>87 is what HP emits <i>only while the IR sensor reports the chassis is cool</i>. It
        /// is the loop's most permissive output, revised down to 75 the moment skin temperature
        /// crosses overheat. This application has no such loop and would never revise it, so it would
        /// pin the firmware permanently in HP's chassis-is-cool state rather than reproduce HP's
        /// behaviour.</item>
        /// <item>Both bounds are overridable from HP's per-platform JSON. 87 is one build's default,
        /// not a universal constant, and <see cref="BuildGpuPowerPayload"/> is not board-gated.</item>
        /// <item>It cannot be verified by outcome: the <c>0x21</c> readback returns cTGP, PPAB and
        /// dState only - byte 3 is not observable. There is no way to confirm the firmware did
        /// anything with it.</item>
        /// </list>
        ///
        /// <para>What would settle it: a before/after on real hardware in watts <i>and</i> GPU and
        /// skin temperature, on a board where the value can be attributed.</para>
        /// </summary>
        public const byte HpGpsTemperatureThresholdC = 87;

        public static bool IsGpuPowerReadbackMatch(GpuPowerLevel requestedLevel, bool customTgp, int ppabLevel)
        {
            return requestedLevel switch
            {
                GpuPowerLevel.Minimum => !customTgp && ppabLevel == 0,
                GpuPowerLevel.Medium => customTgp && ppabLevel == 0,
                GpuPowerLevel.Maximum => customTgp && ppabLevel >= 1,
                GpuPowerLevel.Extended3 => customTgp && ppabLevel >= 2,
                GpuPowerLevel.Extended4 => customTgp && ppabLevel >= 3,
                _ => false
            };
        }

        /// <summary>
        /// GPU mode (not Advanced Optimus, requires reboot).
        /// </summary>
        public enum GpuMode : byte
        {
            Hybrid = 0x00,
            Discrete = 0x01,
            Optimus = 0x02
        }

        /// <summary>
        /// Thermal policy version - determines which fan modes are available.
        /// </summary>
        public enum ThermalPolicyVersion : byte
        {
            V0 = 0x00,  // Legacy devices
            V1 = 0x01,  // Current devices (Default/Performance/Cool)
            V2 = 0x02   // OMEN Max 2025+ (new fan commands)
        }

        /// <summary>
        /// HP's smart adapter verdict, reported in byte 0 of the <c>Legacy 0x0F</c> reply.
        ///
        /// Six values, not five: most third-party tables (including OmenMon-Reborn's) stop at 4 and
        /// treat everything above <see cref="MeetsRequirement"/> as a fault. <see cref="ConnectedTypeC"/>
        /// is not a fault - it means USB-C PD is supplying the machine, and HP applies a different
        /// comparison to it (see <see cref="AdapterInfo.IsLowWattage"/>).
        ///
        /// <see cref="Error"/> is documented both as -1 and as 0xFF on the wire, so the backing type
        /// is <c>sbyte</c> - a byte of 0xFF must decode to <see cref="Error"/> and not to 255.
        /// </summary>
        public enum SmartAdapterStatus : sbyte
        {
            Error = -1,
            NotSupported = 0,
            MeetsRequirement = 1,
            BelowRequirement = 2,
            BatteryPower = 3,
            NotFunctioning = 4,
            ConnectedTypeC = 5
        }

        /// <summary>
        /// Decoded <c>Legacy 0x0F</c> reply: the machine's own view of the power adapter attached to it.
        ///
        /// This is the only interface in the BIOS that reports the *connected* adapter's wattage as a
        /// real number rather than a binary meets/below verdict. Paired with
        /// <see cref="SystemDesignData.ShippingAdapterPowerRatingWatts"/> (the wattage the SKU shipped
        /// with) it gives both halves of the comparison the firmware itself is making.
        ///
        /// Why it matters: on boards that clamp GPU power when the supply is under-rated, a user on a
        /// low-wattage adapter otherwise sees only the symptom (a GPU pinned well below its rating)
        /// with nothing anywhere in the UI to explain it.
        /// </summary>
        public readonly struct AdapterInfo
        {
            /// <summary>Byte 0 - the firmware's verdict on the attached supply.</summary>
            public SmartAdapterStatus Status { get; init; }

            /// <summary>Byte 1 bit 7 - whether this chassis has a barrel jack at all.</summary>
            public bool SupportsBarrelConnector { get; init; }

            /// <summary>Byte 2 x 5 - the USB-C *design* rating in watts (a chassis property, not the attached supply).</summary>
            public int UsbcDesignRatingWatts { get; init; }

            /// <summary>
            /// Byte 3 x 5 - the connected adapter's rating in watts, or 0 when the firmware reports
            /// the 0xFF "unknown" sentinel. Check <see cref="PowerRatingKnown"/> before reading a 0
            /// here as "nothing plugged in".
            /// </summary>
            public int PowerRatingWatts { get; init; }

            /// <summary>False when byte 3 was the 0xFF unknown sentinel.</summary>
            public bool PowerRatingKnown { get; init; }

            /// <summary>The raw 4-byte reply, for diagnostics.</summary>
            public byte[] RawData { get; init; }

            /// <summary>
            /// Whether the firmware considers the attached supply under-rated, matching the rule HP's
            /// own software applies (<c>HP.Omen.Core.Model.Device.IsLowWattage</c>).
            ///
            /// The rule has two branches. For USB-C PD the connected rating is compared against the
            /// chassis USB-C design rating, and a barrel-capable chassis reporting a 0 design rating
            /// counts as under-rated outright. For everything else, any status other than
            /// MeetsRequirement is under-rated. Type-C is deliberately not folded into that second
            /// branch - doing so misreports a PD supply that is exactly what the chassis was designed
            /// for.
            /// </summary>
            public bool IsLowWattage => !HasVerdict
                ? false
                : Status == SmartAdapterStatus.ConnectedTypeC
                    ? (PowerRatingWatts > 0 && PowerRatingWatts < UsbcDesignRatingWatts)
                      || (SupportsBarrelConnector && UsbcDesignRatingWatts == 0)
                    : Status != SmartAdapterStatus.MeetsRequirement;

            /// <summary>
            /// False when the firmware gave no usable answer - <see cref="SmartAdapterStatus.Error"/>
            /// or <see cref="SmartAdapterStatus.NotSupported"/>.
            ///
            /// HP only evaluates its low-wattage rule after a successful query. Applying the
            /// "anything that isn't MeetsRequirement" branch to a non-answer turns "no verdict" into
            /// "bad adapter" - which, on a board that replies with zeroes, produces a confident
            /// on-screen instruction to go and check a power supply that is probably fine.
            /// </summary>
            public bool HasVerdict => Status != SmartAdapterStatus.Error
                                   && Status != SmartAdapterStatus.NotSupported;

            public override string ToString()
            {
                var watts = PowerRatingKnown ? $"{PowerRatingWatts}W" : "unknown wattage";
                return $"{Status} ({watts})";
            }
        }

        /// <summary>
        /// Decoded <c>Default 0x28</c> reply - HP's <c>SystemDesignData</c> block.
        ///
        /// The firmware answers 128 bytes here and this class historically parsed exactly one of them
        /// (byte 3, the thermal policy version). The rest is a per-board capability declaration, and
        /// HP's own software gates features on it at runtime rather than on a board-ID table.
        /// </summary>
        public readonly struct SystemDesignData
        {
            /// <summary>Bytes 0-1, 16-bit LE - the wattage of the adapter this SKU shipped with.</summary>
            public int ShippingAdapterPowerRatingWatts { get; init; }

            /// <summary>Byte 3 - thermal policy version, the one field this class already read.</summary>
            public ThermalPolicyVersion ThermalPolicyVersion { get; init; }

            /// <summary>Byte 4 bit 0.</summary>
            public bool IsSwFanControlSupport { get; init; }

            /// <summary>Byte 4 bit 1.</summary>
            public bool IsExtremeModeSupport { get; init; }

            /// <summary>Byte 4 bit 2. Observed false on a board that reports <see cref="IsExtremeModeSupport"/> true; unexplained.</summary>
            public bool IsExtremeModeUnlock { get; init; }

            /// <summary>Byte 4 bit 3.</summary>
            public bool IsDTBiosControl { get; init; }

            /// <summary>
            /// Byte 4 bit 4. Changes the wire format of <c>Default 0x29 SetPL4</c> from one byte to two.
            /// <see cref="BuildPowerGainPayload"/> refuses to write 0x29 while this is set, because the
            /// two-byte layout is not known. Guessing wrong here is a silent write-corruption bug on
            /// any board where the bit is set.
            /// </summary>
            public bool IsTwoBytePL4Support { get; init; }

            /// <summary>Byte 5.</summary>
            public int PL4DefaultValue { get; init; }

            /// <summary>Byte 6 bit 0.</summary>
            public bool IsBiosDefinedOcSupport { get; init; }

            /// <summary>Byte 7 - GPU mode switch capability bitfield.</summary>
            public byte GpuModeSwitch { get; init; }

            /// <summary>
            /// Byte 8 - the CPU power budget the platform uses while the dGPU is loaded, in watts. OGH's
            /// "Smart Performance Gain" raises it by up to 15 W through 0x29; 0 means the board does not offer it.
            /// </summary>
            public int DefaultCpuPowerLimitWithGpuWatts { get; init; }

            /// <summary>Byte 9 low nibble.</summary>
            public int LoadLineSupportLevels { get; init; }

            /// <summary>Byte 9 high nibble.</summary>
            public int DefaultLoadLine { get; init; }

            /// <summary>Byte 10 bit 0.</summary>
            public bool ChangeIrSensorToBoard { get; init; }

            /// <summary>Byte 10 bit 2.</summary>
            public bool IsPchOverheatSupport { get; init; }

            /// <summary>Byte 10 bit 3.</summary>
            public bool IsVrSensorSupport { get; init; }

            /// <summary>Byte 11 bit 0.</summary>
            public bool IsHotkeySupportFnP { get; init; }

            /// <summary>Byte 11 bit 1.</summary>
            public bool IsHotkeySupportFnF1 { get; init; }

            /// <summary>The first 12 bytes of the reply, for diagnostics.</summary>
            public byte[] RawData { get; init; }
        }

        /// <summary>
        /// Decode the 4-byte <c>Legacy 0x0F</c> reply. Static and side-effect free so it can be tested
        /// against captured replies without hardware.
        /// </summary>
        /// <remarks>
        /// Byte map, from HP's own accessors (<c>GetSmartAdapterStatus</c>, <c>GetSupportBarrel</c>,
        /// <c>GetUsbcDesignRating</c>, <c>GetPowerRating</c>):
        /// <code>
        /// [0]        SmartAdapterStatus
        /// [1] bit 7  barrel jack supported
        /// [2] x 5    USB-C design rating, W
        /// [3] x 5    connected adapter rating, W  (0xFF = unknown)
        /// </code>
        /// </remarks>
        public static AdapterInfo? DecodeAdapterData(byte[]? data)
        {
            if (data == null || data.Length < 4)
                return null;

            // 0xFF is HP's "I don't know" sentinel, not 1275 W. Decoding it as a wattage would make an
            // unknown adapter look like the healthiest one on record.
            bool ratingKnown = data[3] != 0xFF;

            return new AdapterInfo
            {
                Status = (SmartAdapterStatus)data[0],
                SupportsBarrelConnector = (data[1] & 0x80) != 0,
                UsbcDesignRatingWatts = data[2] * 5,
                PowerRatingWatts = ratingKnown ? data[3] * 5 : 0,
                PowerRatingKnown = ratingKnown,
                RawData = new[] { data[0], data[1], data[2], data[3] }
            };
        }

        /// <summary>
        /// Decode HP's <c>SystemDesignData</c> block from a <c>Default 0x28</c> reply. Static and
        /// side-effect free so it can be tested against captured replies without hardware.
        /// </summary>
        public static SystemDesignData? DecodeSystemDesignData(byte[]? data)
        {
            // 12 bytes is everything HP's accessors read, even though the command returns 128.
            if (data == null || data.Length < 12)
                return null;

            return new SystemDesignData
            {
                ShippingAdapterPowerRatingWatts = data[0] | (data[1] << 8),
                ThermalPolicyVersion = (ThermalPolicyVersion)data[3],
                IsSwFanControlSupport = (data[4] & 0x01) != 0,
                IsExtremeModeSupport = (data[4] & 0x02) != 0,
                IsExtremeModeUnlock = (data[4] & 0x04) != 0,
                IsDTBiosControl = (data[4] & 0x08) != 0,
                IsTwoBytePL4Support = (data[4] & 0x10) != 0,
                PL4DefaultValue = data[5],
                IsBiosDefinedOcSupport = (data[6] & 0x01) != 0,
                GpuModeSwitch = data[7],
                DefaultCpuPowerLimitWithGpuWatts = data[8],
                LoadLineSupportLevels = data[9] & 0x0F,
                DefaultLoadLine = (data[9] & 0xF0) >> 4,
                // Two bits, not one: HP's rule is bit 0 clear AND bit 1 set. Reading bit 0 alone gets
                // the wrong answer on a byte 10 of 0x03, which is what this board actually reports.
                ChangeIrSensorToBoard = (data[10] & 0x03) == 0x02,
                IsPchOverheatSupport = (data[10] & 0x04) != 0,
                IsVrSensorSupport = (data[10] & 0x08) != 0,
                IsHotkeySupportFnP = (data[11] & 0x01) != 0,
                IsHotkeySupportFnF1 = (data[11] & 0x02) != 0,
                RawData = data.Take(12).ToArray()
            };
        }

        /// <summary>One row of the firmware's fan table: fan speeds in units of 100 RPM, plus the noise HP rates the row at.</summary>
        public readonly record struct FanTableEntry(byte CpuRpm100, byte GpuRpm100, byte NoiseDb);

        /// <summary>
        /// Decode the reply to <c>Default 0x2F</c> (the firmware's fan table). Layout, as documented by the Linux
        /// hp-wmi driver: byte 0 fan count, byte 1 unknown, then three-byte rows. The table can be cut short by an
        /// all-zero row, so decoding stops there. Static and side-effect free so captured replies can be tested.
        /// </summary>
        public static IReadOnlyList<FanTableEntry>? DecodeFanTable(byte[]? data)
        {
            if (data == null || data.Length < 5 || data[0] == 0)
                return null;

            var rows = new List<FanTableEntry>();
            for (var i = 2; i + 2 < data.Length; i += 3)
            {
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 0)
                    break;
                rows.Add(new FanTableEntry(data[i], data[i + 1], data[i + 2]));
            }

            return rows.Count == 0 ? null : rows;
        }

        /// <summary>Read-only query of the firmware's fan table (<c>Default 0x2F</c>). Null if the board does not answer it.</summary>
        public IReadOnlyList<FanTableEntry>? ReadFanTable()
        {
            if (!_isAvailable) return null;

            try
            {
                return DecodeFanTable(SendBiosCommand(BiosCmd.Default, CMD_FAN_GET_TABLE, new byte[4], 128));
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to read fan table: {ex.Message}");
                return null;
            }
        }

        public bool IsAvailable => _isAvailable;
        public bool IsConnected => _isAvailable; // Alias for IsAvailable
        public string Status { get; private set; } = "Not initialized";
        public ThermalPolicyVersion ThermalPolicy { get; private set; } = ThermalPolicyVersion.V1;

        /// <summary>
        /// HP's <c>SystemDesignData</c> capability block, decoded from the same <c>Default 0x28</c>
        /// reply this class already issues at startup. Null until that query succeeds, or on firmware
        /// that answers with fewer than 12 bytes.
        /// </summary>
        public SystemDesignData? SystemDesign { get; private set; }
        public int FanCount { get; private set; } = 2;

        /// <summary>
        /// True only when <see cref="FanCount"/> came from an answered firmware query. Without this
        /// the default of 2 is indistinguishable from a real reading, and a capability layer can't
        /// tell "the firmware says two fans" from "the query failed".
        /// </summary>
        public bool FanCountFromFirmware { get; private set; }
        
        /// <summary>
        /// Maximum fan level value for this hardware.
        /// Classic OMEN (V0/V1): 55 (krpm, 0-5500 RPM)
        /// Newer OMEN (V2+): 100 (percentage)
        /// Auto-detected during initialization.
        /// </summary>
        public int MaxFanLevel { get; private set; } = 55;
        public bool HeartbeatEnabled => _heartbeatEnabled;
        
        // Heartbeat health properties (v2.7.0)
        /// <summary>
        /// Current WMI heartbeat health status.
        /// </summary>
        public WmiHeartbeatHealth HeartbeatHealth => _heartbeatHealth;
        
        /// <summary>
        /// Time since last successful WMI heartbeat.
        /// </summary>
        public TimeSpan HeartbeatAge => _lastSuccessfulHeartbeat == DateTime.MinValue 
            ? TimeSpan.MaxValue 
            : DateTime.Now - _lastSuccessfulHeartbeat;
        
        /// <summary>
        /// Number of consecutive heartbeat failures.
        /// </summary>
        public int ConsecutiveHeartbeatFailures => _consecutiveHeartbeatFailures;
        
        /// <summary>
        /// Event fired when heartbeat health status changes.
        /// </summary>
        public event EventHandler<WmiHeartbeatHealth>? HeartbeatHealthChanged;
        
        // Cache static WMI data to avoid repeated queries
        private bool _staticDataCached = false;
        private readonly object _cacheLock = new();


        public HpWmiBios(LoggingService? logging = null)
        {
            _logging = logging;
            Initialize();
        }

        private void Initialize()
        {
            try
            {
                // Create CIM session (like OmenMon)
                _cimSession = CimSession.Create(null);
                
                // Set up the BIOS data structure with shared secret
                _biosData = new CimInstance(_cimSession.GetClass(BIOS_NAMESPACE, BIOS_DATA));
                _biosData.CimInstanceProperties["Sign"].Value = BiosSign;
                
                // Retrieve the BIOS methods instance
                _biosMethods = new CimInstance(BIOS_METHOD_CLASS, BIOS_NAMESPACE);
                _biosMethods.CimInstanceProperties.Add(CimProperty.Create("InstanceName", BIOS_METHOD_INSTANCE, CimFlags.Key));
                _biosMethods = _cimSession.GetInstance(BIOS_NAMESPACE, _biosMethods);
                
                if (_biosMethods != null)
                {
                    _isAvailable = true;
                    Status = "HP WMI BIOS interface available (CIM)";
                    _logging?.Info($"✓ {Status}");

                    // Query system data to validate and get thermal policy
                    if (!QuerySystemData())
                    {
                        _logging?.Info("WMI BIOS: Initial query failed, attempting heartbeat sequence...");
                        
                        if (TryHeartbeatSequence())
                        {
                            _logging?.Info("✓ WMI BIOS initialized via heartbeat sequence");
                            StartHeartbeat();
                        }
                        else
                        {
                            _isAvailable = false;
                            Status = "HP WMI BIOS found but commands not functional";
                            _logging?.Warn($"⚠️ {Status}");
                        }
                    }
                    else
                    {
                        StartHeartbeat();
                    }
                    
                    // Auto-detect max fan level after system data is available
                    if (_isAvailable)
                    {
                        DetectMaxFanLevel();
                    }
                }
                else
                {
                    _isAvailable = false;
                    Status = "HP WMI BIOS interface not found";
                    _logging?.Info($"HP WMI BIOS: {Status}");
                }
            }
            catch (CimException ex)
            {
                _isAvailable = false;
                Status = $"CIM query failed: {ex.Message}";
                _logging?.Info($"HP WMI BIOS: {Status}");
            }
            catch (Exception ex)
            {
                _isAvailable = false;
                Status = $"Initialization failed: {ex.Message}";
                _logging?.Error($"HP WMI BIOS: {Status}", ex);
            }
        }
        
        internal static readonly Lazy<bool> HasVictusFanTachometers = new(() =>
        {
            using var identity = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            return MatchesVictusFanTachometerFirmware(
                identity?.GetValue("BaseBoardProduct") as string, identity?.GetValue("BIOSVersion") as string);
        });

        internal static bool MatchesVictusFanTachometerFirmware(string? board, string? bios) =>
            string.Equals(board, "8C2F", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(bios, "F.08", StringComparison.OrdinalIgnoreCase);

        private byte[]? ReadFanCount()
        {
            // The legacy count query can take manual control on this firmware.
            return HasVictusFanTachometers.Value
                ? SendBiosCommand(BiosCmd.Default, CMD_FAN_GET_TABLE, new byte[4], 128)
                : SendBiosCommand(BiosCmd.Default, CMD_FAN_GET_COUNT, new byte[4], 4);
        }

        /// <summary>
        /// Try a series of heartbeat queries to "wake up" the WMI interface on 2023+ models.
        /// </summary>
        private bool TryHeartbeatSequence()
        {
            // Send multiple heartbeat queries with small delays
            for (int i = 0; i < 3; i++)
            {
                // Try fan count query (minimal command that usually works)
                var result = ReadFanCount();
                if (result != null && result.Length >= 1)
                {
                    FanCount = result[0];
                    FanCountFromFirmware = true;
                    _logging?.Info($"  Heartbeat #{i+1}: Fan count = {FanCount}");
                    
                    // Try full system data query now
                    if (QuerySystemData())
                    {
                        return true;
                    }
                }
                
                // Small delay between attempts
                System.Threading.Thread.Sleep(200);
            }
            
            return false;
        }
        
        /// <summary>
        /// Start the heartbeat timer to keep WMI commands working on 2023+ models.
        /// Only one heartbeat timer runs globally, even if multiple HpWmiBios instances exist.
        /// </summary>
        public void StartHeartbeat()
        {
            if (_heartbeatEnabled || !_isAvailable) return;
            
            lock (_instanceLock)
            {
                // Track this instance
                _instanceCount++;
                
                // Only start heartbeat timer once globally
                if (_sharedInstance == null)
                {
                    _sharedInstance = this;
                    _heartbeatTimer = new Timer(HeartbeatCallback, null, HeartbeatIntervalMs, HeartbeatIntervalMs);
                    _heartbeatEnabled = true;
                    BackgroundTimerRegistry.Register(
                        "HpWmiBiosHeartbeat",
                        "HpWmiBios",
                        $"Keeps HP WMI BIOS commands active on 2023+ models (every {HeartbeatIntervalMs / 1000}s)",
                        HeartbeatIntervalMs,
                        BackgroundTimerTier.Critical);
                    _logging?.Info($"✓ WMI BIOS heartbeat started (every {HeartbeatIntervalMs/1000}s)");
                }
                else
                {
                    // Another instance already has heartbeat running - just mark as enabled
                    _heartbeatEnabled = true;
                    _logging?.Debug($"WMI BIOS heartbeat already running (instance #{_instanceCount})");
                }
            }
        }
        
        /// <summary>
        /// Stop the heartbeat timer.
        /// </summary>
        public void StopHeartbeat()
        {
            lock (_instanceLock)
            {
                _heartbeatEnabled = false;
                _instanceCount = Math.Max(0, _instanceCount - 1);
                
                // Only stop the actual timer if this is the shared instance and no other instances
                if (_sharedInstance == this && _instanceCount == 0)
                {
                    _heartbeatTimer?.Dispose();
                    _heartbeatTimer = null;
                    _sharedInstance = null;
                    BackgroundTimerRegistry.Unregister("HpWmiBiosHeartbeat");
                    _logging?.Info("WMI BIOS heartbeat stopped");
                }
            }
        }
        
        /// <summary>
        /// Heartbeat callback - sends periodic query to keep WMI commands active.
        /// </summary>
        private void HeartbeatCallback(object? state)
        {
            // Not skipped while commands are disabled: this read is what notices that WMI is back.
            if (!_isAvailable) return;
            
            try
            {
                // Send a simple fan count query to keep the interface active
                var result = ReadFanCount();
                if (result == null)
                {
                    _consecutiveHeartbeatFailures++;
                    _logging?.Warn($"WMI BIOS heartbeat failed (consecutive: {_consecutiveHeartbeatFailures})");
                    
                    if (_consecutiveHeartbeatFailures >= 3)
                    {
                        UpdateHeartbeatHealth(WmiHeartbeatHealth.Failing);
                    }
                    else
                    {
                        UpdateHeartbeatHealth(WmiHeartbeatHealth.Degraded);
                    }
                }
                else
                {
                    _consecutiveHeartbeatFailures = 0;
                    _lastSuccessfulHeartbeat = DateTime.Now;
                    UpdateHeartbeatHealth(WmiHeartbeatHealth.Healthy);
                }
            }
            catch (Exception ex)
            {
                _consecutiveHeartbeatFailures++;
                _logging?.Warn($"WMI BIOS heartbeat error: {ex.Message}");
                UpdateHeartbeatHealth(_consecutiveHeartbeatFailures >= 3 
                    ? WmiHeartbeatHealth.Failing 
                    : WmiHeartbeatHealth.Degraded);
            }
        }
        
        /// <summary>
        /// Update heartbeat health status and fire event if changed.
        /// </summary>
        private void UpdateHeartbeatHealth(WmiHeartbeatHealth newHealth)
        {
            if (_heartbeatHealth != newHealth)
            {
                var oldHealth = _heartbeatHealth;
                _heartbeatHealth = newHealth;
                _logging?.Info($"WMI heartbeat health changed: {oldHealth} → {newHealth}");
                
                try
                {
                    HeartbeatHealthChanged?.Invoke(this, newHealth);
                }
                catch (Exception ex)
                {
                    _logging?.Error($"Error invoking HeartbeatHealthChanged: {ex.Message}", ex);
                }
            }
        }

        /// <summary>
        /// Query system data and validate WMI commands work.
        /// Returns true if commands work, false otherwise.
        /// Results are cached after first successful query.
        /// </summary>
        private bool QuerySystemData()
        {
            // Return cached data if available
            lock (_cacheLock)
            {
                if (_staticDataCached)
                {
                    return true;
                }
            }
            
            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_SYSTEM_GET_DATA, null, 128);
                if (result != null && result.Length >= 9)
                {
                    ThermalPolicy = (ThermalPolicyVersion)result[3];
                    _logging?.Info($"  Thermal Policy: V{(int)ThermalPolicy}");

                    // The same reply carries HP's whole SystemDesignData capability block. Decoding it
                    // costs nothing extra - it is the bytes we already asked for - and it is what HP's
                    // own software gates features on at runtime.
                    SystemDesign = DecodeSystemDesignData(result);
                    if (SystemDesign is SystemDesignData design)
                    {
                        _logging?.Info(
                            $"  System design: shipping adapter {design.ShippingAdapterPowerRatingWatts}W, " +
                            $"CPU-with-GPU budget {design.DefaultCpuPowerLimitWithGpuWatts}W, " +
                            $"SW fan control {design.IsSwFanControlSupport}, BIOS OC {design.IsBiosDefinedOcSupport}, " +
                            $"2-byte PL4 {design.IsTwoBytePL4Support}");

                        // Recorded, deliberately not acted on: a board has been seen declaring Extreme
                        // Mode supported while reporting it locked. Nothing is known about what unlocks it.
                        if (design.IsExtremeModeSupport && !design.IsExtremeModeUnlock)
                        {
                            _logging?.Debug("  Extreme Mode declared supported but reports locked (no action taken)");
                        }
                    }

                    // Note the ordering: ThermalPolicy is assigned from the firmware byte above and may
                    // be overridden by the model-name check below. SystemDesign.ThermalPolicyVersion is
                    // NOT overridden - it stays the value the firmware actually reported, so diagnostics
                    // can show when the two disagree.

                    // OMEN Max 2025+ detection - check model name as well
                    // Some OMEN Max models report V1 but need V2 commands for fan reading
                    if (ThermalPolicy >= ThermalPolicyVersion.V2)
                    {
                        _logging?.Info($"  ✓ OMEN Max 2025+ detected (V2 thermal policy) - using enhanced fan commands");
                    }
                    else
                    {
                        // Check model name for OMEN Max which may report V1 but need V2
                        var modelName = GetModelName();
                        if (!string.IsNullOrEmpty(modelName) &&
                            modelName.Contains("MAX", StringComparison.OrdinalIgnoreCase) &&
                            modelName.Contains("OMEN", StringComparison.OrdinalIgnoreCase))
                        {
                            // Ask the firmware instead of asserting from the model name. Some OMEN Max
                            // models do report V1 and answer the V2 fan commands - that is what this
                            // branch exists for - but others report V1 and mean it. Board 8D87 (OMEN
                            // MAX 16, 2025 AMD) is the second kind: it refuses 0x37 with BIOS return
                            // code 6 and 0x38 with 4, at every input and output buffer size tried.
                            //
                            // This matters beyond which command to send, because DetectMaxFanLevel
                            // reads ThermalPolicy to decide what UNIT fan levels are in - V2 means
                            // percent and MaxFanLevel 100, V1 means krpm/100 and MaxFanLevel 55.
                            // Force-switching a board whose levels are krpm/100 into the percentage
                            // range makes WmiFanController.MapFanPercentToWmiLevel an identity, so a
                            // request for 50% writes raw level 50 - roughly 5000 rpm, near maximum
                            // rather than half. That is the same V1/V2 unit mismatch recorded in
                            // ModelCapabilityDatabaseTests.GetCapabilities_8C77_Wf1xxx_UsesExactV1WmiProfileNotV2Mismatch,
                            // which reached the reporter's device as a crash.
                            if (ProbeV2FanCommands())
                            {
                                _logging?.Info("  ✓ OMEN Max reports V1 but answers the V2 fan commands - using V2");
                                ThermalPolicy = ThermalPolicyVersion.V2;
                            }
                            else
                            {
                                _logging?.Info($"  OMEN Max detected by name, but the V2 fan commands were refused - keeping firmware-reported {ThermalPolicy}");
                            }
                        }
                    }

                    // Query fan count
                    var fanResult = ReadFanCount();
                    if (fanResult != null && fanResult.Length >= 1)
                    {
                        FanCount = fanResult[0];
                        FanCountFromFirmware = true;
                        _logging?.Info($"  Fan Count: {FanCount}");
                    }
                    
                    // Cache successful query
                    lock (_cacheLock)
                    {
                        _staticDataCached = true;
                    }
                    
                    return true; // Commands are working
                }
                
                _logging?.Warn("WMI BIOS: System data query returned empty result");
                return false;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to query system data: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Ask the firmware whether it implements the V2 (OMEN Max 2025+) fan commands, instead of
        /// inferring it from the model name.
        ///
        /// The two directions are not equally trustworthy, so they are not treated the same way:
        ///
        /// <b>Refusal is authoritative.</b> A refused command comes back with a non-zero BIOS return
        /// code - 6 for 0x37 and 4 for 0x38 on board 8D87 - and <see cref="SendBiosCommand"/> returns
        /// null for it. The ACPI timeout path cannot produce those codes; it returns zero (see the
        /// remark on <see cref="SendBiosCommand"/>), so a null here really is the firmware saying no.
        ///
        /// <b>Acceptance is weak</b> for exactly that reason: a timeout looks like success. So both
        /// V2 commands must be accepted before overriding the policy version the firmware itself
        /// reported. Getting this wrong in the permissive direction changes the unit fan levels are
        /// interpreted in, which is a user-visible fan-speed error, so the conservative default is to
        /// believe the firmware's own byte.
        ///
        /// Deliberately does not require a non-zero reading: a stopped fan legitimately reads zero,
        /// and the question here is whether the command exists, not what it currently says.
        /// </summary>
        private bool ProbeV2FanCommands()
        {
            try
            {
                if (SendBiosCommand(BiosCmd.Default, CMD_FAN_GET_LEVEL_V2, new byte[4], 128) == null)
                    return false;

                return SendBiosCommand(BiosCmd.Default, CMD_FAN_GET_RPM, new byte[4], 128) != null;
            }
            catch (Exception ex)
            {
                _logging?.Debug($"V2 fan command probe failed, assuming not supported: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Auto-detect the maximum fan level for this hardware.
        /// Some models use 0-55 (krpm, 5500 RPM), others use 0-100 (percentage).
        /// Called automatically during initialization after system data is available.
        /// </summary>
        /// <param name="userOverride">User-configured override (0 = auto-detect)</param>
        /// <param name="modelMaxFanLevel">Model database override (null = auto-detect)</param>
        public void DetectMaxFanLevel(int userOverride = 0, int? modelMaxFanLevel = null)
        {
            try
            {
                // User override takes priority (if set to a valid value > 0)
                if (userOverride > 0 && userOverride <= 100)
                {
                    MaxFanLevel = userOverride;
                    _logging?.Info($"Max fan level set to {MaxFanLevel} (user override)");
                    return;
                }

                // Model database override (only when explicitly defined)
                if (modelMaxFanLevel.HasValue && modelMaxFanLevel.Value > 0 && modelMaxFanLevel.Value <= 100)
                {
                    MaxFanLevel = modelMaxFanLevel.Value;
                    _logging?.Info($"Max fan level set to {MaxFanLevel} (model database)");
                    return;
                }

                // v2.8.6: Removed current-fan-level auto-detection.
                // The previous heuristic (if current level > 55, assume MaxFanLevel=100)
                // caused false positives when OMEN Gaming Hub or other software was
                // running and had set fans to elevated levels at startup.
                // This led to the "RPM glitch" where fans would show inflated RPM values
                // and the slider would allow setting levels above the actual hardware max.

                // V2 thermal policy (OMEN Max 2025+) uses percentage range
                if (ThermalPolicy >= ThermalPolicyVersion.V2)
                {
                    MaxFanLevel = 100;
                    _logging?.Info($"Max fan level set to {MaxFanLevel} (ThermalPolicy V2+)");
                    return;
                }

                // Default to classic 0-55 krpm range for V1 models
                MaxFanLevel = 55;
                _logging?.Info($"Max fan level: {MaxFanLevel} (classic krpm range)");
            }
            catch (Exception ex)
            {
                MaxFanLevel = 55;
                _logging?.Warn($"Failed to detect max fan level, using default {MaxFanLevel}: {ex.Message}");
            }
        }

        /// <summary>
        /// Set fan performance mode via WMI BIOS.
        /// Uses OmenMon's exact command format: Cmd.Default (0x20008), CommandType 0x1A, data {0xFF, mode, 0, 0}
        /// </summary>
        /// <summary>V0 firmware only understands the legacy mode bytes (0x00-0x02); V1+ uses 0x30/0x31/0x50.</summary>
        public static FanMode ForThermalPolicy(FanMode mode, ThermalPolicyVersion policy) =>
            policy >= ThermalPolicyVersion.V1 ? mode : mode switch
            {
                FanMode.Default => FanMode.LegacyDefault,
                FanMode.Performance => FanMode.LegacyPerformance,
                FanMode.Cool => FanMode.LegacyCool,
                _ => mode
            };

        /// <summary>The commands that change fan behaviour. Every caller goes through SendBiosCommand, which refuses these on desktops.</summary>
        internal static bool IsFanWrite(BiosCmd command, uint commandType) =>
            command == BiosCmd.Default && commandType is CMD_FAN_SET_LEVEL or CMD_FAN_MODE_SET or CMD_FAN_MAX_SET;

        public bool SetFanMode(FanMode mode)
        {
            mode = ForThermalPolicy(mode, ThermalPolicy);
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set fan mode: WMI BIOS not available");
                return false;
            }

            try
            {
                // OmenMon format: {0xFF, (byte)mode, 0x00, 0x00}
                var data = new byte[4];
                data[0] = 0xFF;  // Constant required by HP BIOS
                data[1] = (byte)mode;
                data[2] = 0x00;
                data[3] = 0x00;

                var result = SendBiosCommand(BiosCmd.Default, CMD_FAN_MODE_SET, data, 0);
                if (result != null)
                {
                    _logging?.Info($"✓ Fan mode set to: {mode} (0x{(byte)mode:X2})");
                    return true;
                }
                else
                {
                    _logging?.Warn($"Fan mode command returned null for: {mode}");
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set fan mode: {ex.Message}", ex);
            }
            return false;
        }

        private (byte, byte)? _lastLoggedFanLevels;

        /// <summary>
        /// Set fan speed levels directly (0-255, in krpm units).
        /// OmenMon: Cmd.Default, 0x2E, {fan1Level, fan2Level, 0x00, 0x00}
        /// Note: This call will always check for BIOS error and throw an exception if it occurred.
        /// </summary>
        public bool SetFanLevel(byte fan1Level, byte fan2Level)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set fan level: WMI BIOS not available");
                return false;
            }

            try
            {
                var data = new byte[4];
                data[0] = fan1Level;
                data[1] = fan2Level;
                data[2] = 0x00;
                data[3] = 0x00;

                var result = SendBiosCommand(BiosCmd.Default, CMD_FAN_SET_LEVEL, data, 0);
                if (result != null)
                {
                    // The keepalive and a running curve repeat the same levels every few seconds; only a change is news.
                    var message = $"✓ Fan levels set: CPU={fan1Level}, GPU={fan2Level}";
                    if (_lastLoggedFanLevels == (fan1Level, fan2Level))
                        _logging?.Debug(message);
                    else
                        _logging?.Info(message);
                    _lastLoggedFanLevels = (fan1Level, fan2Level);
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set fan level: {ex.Message}", ex);
            }
            return false;
        }

        /// <summary>
        /// Get current fan speed levels.
        /// OmenMon: Cmd.Default, 0x2D (V1), 0x37 (V2 OMEN Max 2025+)
        /// Includes fallback logic when V2 commands fail on certain models.
        /// </summary>
        public (byte fan1, byte fan2)? GetFanLevel()
        {
            if (!_isAvailable) return null;

            try
            {
                // Try V2 command first for OMEN Max 2025+ (ThermalPolicy V2)
                if (ThermalPolicy >= ThermalPolicyVersion.V2)
                {
                    var v2Result = SendBiosCommand(BiosCmd.Default, CMD_FAN_GET_LEVEL_V2, new byte[4], 128);
                    if (v2Result != null && v2Result.Length >= 2 && (v2Result[0] > 0 || v2Result[1] > 0))
                    {
                        _logging?.Debug($"Fan level via V2 (0x37): Fan1={v2Result[0]}, Fan2={v2Result[1]}");
                        return (v2Result[0], v2Result[1]);
                    }
                    
                    // V2 level command failed — try direct RPM command and convert.
                    // Only do this on confirmed V2 systems to avoid circular phantom data.
                    var rpmResult = GetFanRpmDirect();
                    if (rpmResult.HasValue && (rpmResult.Value.fan1Rpm > 0 || rpmResult.Value.fan2Rpm > 0))
                    {
                        // Convert validated RPM to level (divide by 100 for krpm-style value)
                        byte f1 = (byte)Math.Clamp(rpmResult.Value.fan1Rpm / 100, 0, 255);
                        byte f2 = (byte)Math.Clamp(rpmResult.Value.fan2Rpm / 100, 0, 255);
                        return (f1, f2);
                    }
                    
                    // V2 commands not working - fall through to V1 commands
                    _logging?.Debug("V2 fan commands failed, falling back to V1");
                }
                
                // Standard V1 command (fallback for all systems)
                var result = SendBiosCommand(BiosCmd.Default, CMD_FAN_GET_LEVEL, new byte[4], 128);
                if (result != null && result.Length >= 2)
                {
                    return (result[0], result[1]);
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get fan level: {ex.Message}");
            }
            return null;
        }
        
        /// <summary>
        /// Parse a 4-byte RPM buffer returned by the BIOS and return validated RPMs.
        /// Accepts either little-endian or big-endian 16-bit words and performs sanity checks.
        /// </summary>
        public static (int fan1Rpm, int fan2Rpm)? ParseFanRpmBuffer(byte[] rpmResult)
        {
            if (rpmResult == null || rpmResult.Length < 4) return null;

            // Try little-endian first (most common)
            int fan1Rpm = rpmResult[0] | (rpmResult[1] << 8);
            int fan2Rpm = rpmResult[2] | (rpmResult[3] << 8);
            bool le_valid = IsValidRpm(fan1Rpm) && IsValidRpm(fan2Rpm);
            if (le_valid) return (fan1Rpm, fan2Rpm);

            // Try big-endian (some BIOS versions)
            int fan1Rpm_be = (rpmResult[0] << 8) | rpmResult[1];
            int fan2Rpm_be = (rpmResult[2] << 8) | rpmResult[3];
            bool be_valid = IsValidRpm(fan1Rpm_be) && IsValidRpm(fan2Rpm_be);
            if (be_valid) return (fan1Rpm_be, fan2Rpm_be);

            return null;
        }

        /// <summary>Reads the two firmware tachometers on the validated Victus firmware.</summary>
        public (int fan1Rpm, int fan2Rpm)? GetVictusFanTachometers()
        {
            if (!HasVictusFanTachometers.Value || !IsAvailable)
                return null;

            var cpu = SendBiosCommand(BiosCmd.Default, CMD_VICTUS_FAN_TACHOMETER, new byte[] { 0 }, 4);
            var gpu = SendBiosCommand(BiosCmd.Default, CMD_VICTUS_FAN_TACHOMETER, new byte[] { 1 }, 4);
            return ParseVictusFanTachometers(cpu, gpu);
        }

        internal static (int fan1Rpm, int fan2Rpm)? ParseVictusFanTachometers(byte[]? cpu, byte[]? gpu)
        {
            if (cpu is not [_, _, var cpuHigh, var cpuLow] ||
                gpu is not [_, _, var gpuHigh, var gpuLow])
                return null;

            int cpuRpm = (cpuHigh << 8) | cpuLow;
            int gpuRpm = (gpuHigh << 8) | gpuLow;
            return cpuRpm <= 8000 && gpuRpm <= 8000 ? (cpuRpm, gpuRpm) : null;
        }

        /// <summary>
        /// Get raw fan RPM directly from BIOS (V2 command 0x38).
        /// Returns validated RPM values with sanity checks.
        /// v2.6.0: Added endianness detection and sanity validation.
        /// </summary>
        public (int fan1Rpm, int fan2Rpm)? GetFanRpmDirect()
        {
            if (HasVictusFanTachometers.Value)
                return GetVictusFanTachometers();

            if (!_isAvailable) return null;

            try
            {
                var rpmResult = SendBiosCommand(BiosCmd.Default, CMD_FAN_GET_RPM, new byte[4], 128);
                if (rpmResult == null || rpmResult.Length < 4)
                {
                    _logging?.Debug("GetFanRpmDirect: No data from BIOS");
                    return null;
                }

                // Log raw bytes for debugging
                _logging?.Debug($"GetFanRpmDirect raw: [{rpmResult[0]:X2} {rpmResult[1]:X2} {rpmResult[2]:X2} {rpmResult[3]:X2}]");

                var parsed = ParseFanRpmBuffer(rpmResult);
                if (parsed.HasValue)
                {
                    _logging?.Debug($"GetFanRpmDirect: Parsed RPMs - CPU={parsed.Value.fan1Rpm}, GPU={parsed.Value.fan2Rpm}");
                    return parsed.Value;
                }

                _logging?.Warn($"GetFanRpmDirect: Invalid RPM buffer returned by BIOS");
                return null;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"GetFanRpmDirect failed: {ex.Message}");
                return null;
            }
        }
        
        /// <summary>
        /// Check if an RPM value is within valid range.
        /// Valid range: 0-8000 RPM (typical laptop fans)
        /// </summary>
        public static bool IsValidRpm(int rpm)
        {
            return rpm >= 0 && rpm <= 8000;
        }

        /// <summary>
        /// Enable or disable maximum fan speed mode.
        /// OmenMon: Cmd.Default, 0x27, {enabled ? 1 : 0, 0, 0, 0}
        /// </summary>
        /// <summary>
        /// Release the firmware Max flag and hand the fans back, as one sequence: clear Max, restore the
        /// Default thermal mode, and on V0/V1 firmware (krpm level scale) write a low level as a
        /// transition hint. Clearing the flag alone is not always enough - on 8BCD and 8C78 (Ohman #57)
        /// and in OmenCore's own #7 history, Auto after Max stayed pinned until a level was written -
        /// which is why <c>WmiFanController.ResetFromMaxMode</c> does exactly this. Callers outside the
        /// controller that set Max directly (fan cleaning, guided verification) use this instead of a
        /// bare <see cref="SetFanMax"/>, so no direct Max has a weaker exit than the controller's own.
        /// V2 percentage-scale firmware is skipped for the level hint: there a written level means a
        /// manual duty cycle and would override BIOS auto control.
        /// </summary>
        /// <returns>True if the Max flag was cleared or the Default mode was accepted.</returns>
        public bool ReleaseMaxAndHandBackToBios()
        {
            bool cleared = SetFanMax(false);
            System.Threading.Thread.Sleep(25);
            bool defaulted = SetFanMode(FanMode.Default);
            System.Threading.Thread.Sleep(25);

            if (ThermalPolicy < ThermalPolicyVersion.V2)
            {
                SetFanLevel(20, 20);
            }

            return cleared || defaulted;
        }

        public bool SetFanMax(bool enabled)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set fan max: WMI BIOS not available");
                return false;
            }

            try
            {
                var data = new byte[4];
                data[0] = (byte)(enabled ? 1 : 0);
                data[1] = 0x00;
                data[2] = 0x00;
                data[3] = 0x00;

                var result = SendBiosCommand(BiosCmd.Default, CMD_FAN_MAX_SET, data, 0);
                if (result != null)
                {
                    _logging?.Info($"✓ Fan max mode: {(enabled ? "enabled" : "disabled")}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set fan max: {ex.Message}", ex);
            }
            return false;
        }

        /// <summary>
        /// Get current fan max mode status.
        /// OmenMon: Cmd.Default, 0x26
        /// </summary>
        public bool? GetFanMax()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_FAN_MAX_GET, new byte[4], 4);
                if (result != null && result.Length >= 1)
                {
                    return result[0] != 0;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get fan max status: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Get BIOS temperature sensor reading (CPU).
        /// OmenMon: Cmd.Default, 0x23, {0x01, 0, 0, 0}
        /// </summary>
        public double? GetTemperature()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_TEMP_GET, new byte[4] { 0x01, 0x00, 0x00, 0x00 }, 4);
                if (result != null && result.Length >= 1 && result[0] > 0 && result[0] < 110)
                {
                    return (double)result[0];
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get temperature: {ex.Message}");
            }
            return null;
        }
        
        /// <summary>
        /// The IR / chassis temperature Gaming Hub feeds its own fan curve (0x23, index 0 on 8D87, per GitHub #189).
        /// Read-only; not the CPU reading <see cref="GetTemperature"/> returns.
        /// </summary>
        public double? GetIrSensorTemperature()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_TEMP_GET, new byte[4] { 0x00, 0x00, 0x00, 0x00 }, 4);
                if (result != null && result.Length >= 1 && result[0] > 0 && result[0] < 110)
                {
                    return (double)result[0];
                }
            }
            catch (Exception ex)
            {
                _logging?.Debug($"Failed to get IR sensor temperature: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Get GPU temperature from BIOS.
        /// OmenMon: Cmd.Default, 0x23, {0x02, 0, 0, 0}
        /// v2.6.0: Added GPU temperature support.
        /// </summary>
        public double? GetGpuTemperature()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_TEMP_GET, new byte[4] { 0x02, 0x00, 0x00, 0x00 }, 4);
                if (result != null && result.Length >= 1 && result[0] > 0 && result[0] < 110)
                {
                    return (double)result[0];
                }
            }
            catch (Exception ex)
            {
                _logging?.Debug($"Failed to get GPU temperature from BIOS: {ex.Message}");
            }
            return null;
        }
        
        /// <summary>
        /// Get both CPU and GPU temperatures from BIOS.
        /// v2.6.0: Provides reliable temperature source independent of LibreHardwareMonitor.
        /// </summary>
        public (double cpuTemp, double gpuTemp)? GetBothTemperatures()
        {
            var cpu = GetTemperature();
            var gpu = GetGpuTemperature();
            
            if (cpu.HasValue || gpu.HasValue)
            {
                return (cpu ?? 0.0, gpu ?? 0.0);
            }
            return null;
        }

        /// <summary>
        /// Diagnostic-only, read-only probe of every documented sensor index for command 0x23.
        /// GetTemperature()/GetGpuTemperature() only ever ask for indices 1 and 2 (OmenMon's own
        /// CPU/GPU convention); this asks for all four (0-3) and returns the raw byte exactly as
        /// the firmware answers, with no plausibility filtering.
        ///
        /// Why this exists: two independent, unrelated community research efforts (a decompile of
        /// OMEN Gaming Hub's own device library, and a from-scratch reverse-engineering of this
        /// exact command on a different board for GitHub #189) both found index 0 = IR, 1 =
        /// Ambient, 2 = PCH, 3 = VR - a completely different mapping from the CPU=1/GPU=2
        /// convention this class uses. Whether that means OmenCore's own indices are wrong on some
        /// boards, or the two conventions genuinely differ by board generation, is unresolved (see
        /// docs/ROADMAP_v4.4.0.md) - this method exists purely to let a diagnostics export capture
        /// what every index actually reports on a given board, so that question can eventually be
        /// answered from real field data instead of guessed at. Never called from any control or
        /// telemetry path - diagnostics-only, and safe to call regardless of board: it writes
        /// nothing to the firmware.
        /// </summary>
        public IReadOnlyDictionary<int, byte?> ProbeAllTemperatureSensors()
        {
            var results = new Dictionary<int, byte?>();
            if (!_isAvailable)
            {
                return results;
            }

            for (byte index = 0; index <= 3; index++)
            {
                try
                {
                    var result = SendBiosCommand(BiosCmd.Default, CMD_TEMP_GET, new byte[4] { index, 0x00, 0x00, 0x00 }, 4);
                    results[index] = result != null && result.Length >= 1 ? result[0] : (byte?)null;
                }
                catch
                {
                    results[index] = null;
                }
            }

            return results;
        }

        /// <summary>Largest power gain OGH offers above the firmware's base concurrent budget (its <c>TppMaxValue</c> is base + 15).</summary>
        public const int MaxPowerGainWatts = 15;

        /// <summary>
        /// The <c>Default 0x29</c> payload for OGH's "Smart Performance Gain": <c>{PL1, PL2, PL4, concurrent}</c> with
        /// 0xFF meaning unchanged, so only the shared CPU+GPU budget moves, to base + gain. Null where the firmware does
        /// not offer it (base budget, system-design byte 8, is 0) or where the layout is not known: the two-byte-PL4 flag
        /// changes this command's wire format, and a guess there would write the wrong bytes.
        /// Layout from the Ohman project's documented OGH log (<c>SetConcurrentTdp value=45</c> sent as 255,255,255,45).
        /// </summary>
        public static byte[]? BuildPowerGainPayload(SystemDesignData? design, int gainWatts)
        {
            if (design is not SystemDesignData d || d.DefaultCpuPowerLimitWithGpuWatts <= 0 || d.IsTwoBytePL4Support)
                return null;

            var watts = d.DefaultCpuPowerLimitWithGpuWatts + Math.Clamp(gainWatts, 0, MaxPowerGainWatts);
            if (watts > 0xFE)
                return null;
            return new byte[] { 0xFF, 0xFF, 0xFF, (byte)watts };
        }

        /// <summary>True when this firmware offers power gain in a layout OmenCore knows.</summary>
        public bool SupportsPowerGain => _isAvailable && BuildPowerGainPayload(SystemDesign, 0) != null;

        /// <summary>
        /// Set power gain: 0 to <see cref="MaxPowerGainWatts"/> W on top of the firmware's base CPU+GPU budget.
        /// There is no readback for this command, so success means the firmware accepted it.
        /// </summary>
        public bool SetPowerGain(int gainWatts)
        {
            var payload = _isAvailable ? BuildPowerGainPayload(SystemDesign, gainWatts) : null;
            if (payload == null)
            {
                _logging?.Warn("Power gain not set: not offered by this firmware, or its 0x29 layout is unknown");
                return false;
            }

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_POWER_LIMITS_SET, payload, 0);
                var ok = result != null;
                _logging?.Info($"Power gain +{Math.Clamp(gainWatts, 0, MaxPowerGainWatts)} W (budget {payload[3]} W): {(ok ? "accepted" : "refused")}");
                return ok;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Power gain write failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>The firmware level for a name shown in the interface; unknown names mean Medium.</summary>
        public static GpuPowerLevel ParseGpuPowerLevel(string? name) => name switch
        {
            "Minimum" => GpuPowerLevel.Minimum,
            "Maximum" => GpuPowerLevel.Maximum,
            "Extended" => GpuPowerLevel.Extended3,
            _ => GpuPowerLevel.Medium
        };

        /// <summary>
        /// Set GPU power preset.
        /// OmenMon: Cmd.Default, 0x22
        /// </summary>
        public bool SetGpuPower(GpuPowerLevel level)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set GPU power: WMI BIOS not available");
                return false;
            }

            try
            {
                var payload = BuildGpuPowerPayload(level);
                var data = new byte[4] { payload.customTgp, payload.ppab, payload.dState, payload.peakTemperature };

                _logging?.Info($"Sending GPU power command: Level={level}, CustomTgp={data[0]}, PPAB={data[1]}, DState={data[2]}");
                _logging?.Debug($"[GitHub #91 Debug] GPU power bytes: [{string.Join(",", data)}]");
                
                var result = SendBiosCommand(BiosCmd.Default, CMD_GPU_SET_POWER, data, 0);
                if (result != null)
                {
                    _logging?.Info($"GPU power command result: {result} for level {level}");
                    if (VerifyGpuPowerReadback(level))
                    {
                        _logging?.Info($"✓ GPU power set and verified: {level} (CustomTgp={data[0]}, PPAB={data[1]})");
                        return true;
                    }

                    _logging?.Warn($"GPU power command was accepted but readback did not match requested level {level}");
                    return false;
                }
                else
                {
                    _logging?.Warn($"GPU power command returned null - BIOS may not support this command or returned error");

                    if (VerifyGpuPowerReadback(level))
                    {
                        _logging?.Info("✓ GPU power readback matches despite command returning null");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set GPU power: {ex.Message}", ex);
            }
            return false;
        }

        private bool VerifyGpuPowerReadback(GpuPowerLevel requestedLevel)
        {
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                var currentPower = GetGpuPowerDetailed();
                if (currentPower.HasValue)
                {
                    var readback = currentPower.Value;
                    _logging?.Info($"GPU power readback attempt {attempt}: CustomTgp={readback.customTgp}, PPAB={readback.ppabLevel}, DState={readback.dState}");

                    if (IsGpuPowerReadbackMatch(requestedLevel, readback.customTgp, readback.ppabLevel))
                    {
                        return true;
                    }
                }

                Thread.Sleep(150);
            }

            return false;
        }

        /// <summary>
        /// Get current GPU power settings.
        /// OmenMon: Cmd.Default, 0x21
        /// </summary>
        public (bool customTgp, bool ppab, int dState)? GetGpuPower()
        {
            var detailed = GetGpuPowerDetailed();
            return detailed.HasValue
                ? (detailed.Value.customTgp, detailed.Value.ppabLevel > 0, detailed.Value.dState)
                : null;
        }

        public (bool customTgp, int ppabLevel, int dState)? GetGpuPowerDetailed()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_GPU_GET_POWER, new byte[4], 4);
                if (result != null && result.Length >= 3)
                {
                    return (result[0] != 0, result[1], result[2]);
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get GPU power: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Decode the <c>Legacy 0x52</c> reply into a <see cref="GpuMode"/>, or null when the board
        /// did not report one this method understands.
        ///
        /// The validation is the point. <see cref="GpuMode"/> declares 0x00-0x02, and casting an
        /// out-of-range byte straight to the enum produces an undeclared value that compares equal to
        /// none of Hybrid/Discrete/Optimus while printing as a bare number in logs - so a caller sees
        /// neither a valid mode nor a failure. Same defect shape as the SmartAdapterStatus decode,
        /// where a 0xFF wire byte rendered as the literal "255" instead of Error.
        /// </summary>
        public static GpuMode? DecodeGpuMode(byte[]? result)
        {
            if (result == null || result.Length < 1) return null;
            if (!Enum.IsDefined(typeof(GpuMode), result[0])) return null;
            return (GpuMode)result[0];
        }

        /// <summary>
        /// Get GPU mode (Hybrid/Discrete/Optimus).
        /// OmenMon: Cmd.Legacy, 0x52 (returns BIOS error 4 on unsupported)
        ///
        /// A zero reply decodes to <see cref="GpuMode.Hybrid"/>, which on this transport is also what
        /// an ACPI timeout looks like - see the remark on <see cref="SendBiosCommand"/>. Treat a
        /// Hybrid reading as weak evidence unless something else corroborates it.
        /// </summary>
        public GpuMode? GetGpuMode()
        {
            if (!_isAvailable) return null;

            try
            {
                // Use Legacy command for GPU mode get (OmenMon)
                var result = SendBiosCommand(BiosCmd.Legacy, CMD_GPU_GET_MODE, null, 4);
                var mode = DecodeGpuMode(result);
                if (mode == null && result != null && result.Length >= 1)
                {
                    _logging?.Warn($"GPU mode byte 0x{result[0]:X2} is outside the declared GpuMode range - ignoring");
                }
                return mode;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get GPU mode: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Read the power adapter's status and wattage. Read-only; issues <c>Legacy 0x0F</c>.
        ///
        /// Returns null when the board does not answer, or when WMI is unavailable for any other
        /// reason. Deliberately does <b>not</b> cache "unsupported": a null here is indistinguishable
        /// from a transient WMI failure - <c>SendBiosCommand</c> returns null for a disabled command
        /// path, a dead CIM session and a genuine unimplemented command alike - so latching would let
        /// one hiccup permanently, and silently, assert something false about the hardware. Nothing
        /// polls this; it is read when the user opens Diagnostics, so a round trip per call is free.
        /// </summary>
        public AdapterInfo? GetAdapter()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Legacy, CMD_ADAPTER_GET, null, 4);
                return DecodeAdapterData(result);
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get adapter status: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Set GPU mode (requires reboot to take effect).
        /// OmenMon: Cmd.GpuMode, 0x52
        /// </summary>
        public bool SetGpuMode(GpuMode mode)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set GPU mode: WMI BIOS not available");
                return false;
            }

            try
            {
                var data = new byte[4];
                data[0] = (byte)mode;

                // Use GpuMode command for setting (OmenMon)
                var result = SendBiosCommand(BiosCmd.GpuMode, CMD_GPU_SET_MODE, data, 0);
                if (result != null)
                {
                    _logging?.Info($"✓ GPU mode set to: {mode} (reboot required)");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set GPU mode: {ex.Message}", ex);
            }
            return false;
        }

        #region Keyboard
        
        /// <summary>
        /// Keyboard type enumeration (per OmenMon).
        /// </summary>
        public enum KbdType : byte
        {
            Standard = 0x00,    // Standard layout
            WithNumPad = 0x01,  // Standard layout with numerical block
            TenKeyLess = 0x02,  // Extra navigation keys but no numerical block (most OMEN laptops)
            PerKeyRgb = 0x03    // Per-key RGB (not supported for zone control)
        }
        
        /// <summary>
        /// Decode the <c>Keyboard 0x01</c> reply into a <see cref="KbdType"/>, or null when the byte
        /// is not one this method declares.
        ///
        /// Board 8D87 returns 0xFF here. Cast straight to the enum that becomes <c>(KbdType)255</c> -
        /// outside the declared 0x00-0x03 range, logged as a bare "255", and indistinguishable to
        /// callers from a real keyboard type. Null says what is actually true: the board did not
        /// answer this question.
        /// </summary>
        public static KbdType? DecodeKeyboardType(byte[]? result)
        {
            if (result == null || result.Length < 1) return null;
            if (!Enum.IsDefined(typeof(KbdType), result[0])) return null;
            return (KbdType)result[0];
        }

        /// <summary>
        /// Keyboard lighting topology, as HP's own software models it (NbKeyboardLightingType).
        /// This is a different and wider enumeration than <see cref="KbdType"/>: it describes what
        /// the lighting looks like, not what the key layout is.
        /// </summary>
        public enum KeyboardLightingType
        {
            None = -1,
            /// <summary>Backlit but not addressable - no colour control.</summary>
            Normal = 0,
            FourZoneWithNumpad = 1,
            FourZoneWithoutNumpad = 2,
            /// <summary>Per-key addressable RGB. The four-zone command path does not apply.</summary>
            RgbPerKey = 3,
            OneZoneWithNumpad = 4,
            OneZoneWithoutNumpad = 5
        }

        /// <summary>
        /// Read the keyboard lighting topology: Default 0x2B, no input payload, 4-byte reply whose
        /// byte 0 is NbKeyboardLightingType. This is the probe HP's own software gates keyboard
        /// lighting on, and it is on the Default class, not the Keyboard one - the constant is
        /// named WMI_CMD_TYPE_GET_PLATFORM_INFO and sits on the gaming-input surface.
        ///
        /// Measured on board 8D87 (OMEN MAX 16, 2025 AMD): returns 0x03 = RgbPerKey, which agrees
        /// with the keyboard's own HID descriptors (a 120-lamp HID LampArray, kind Keyboard).
        ///
        /// Sends no payload deliberately. The transport rounds input size into buckets and a
        /// zero-length input is a genuinely different framing from a 4-byte zero-filled one, not a
        /// cosmetic difference - see the note on <see cref="GetKeyboardType"/>. Only when the empty
        /// call returns nothing is the query sent again with four zero bytes.
        /// </summary>
        public KeyboardLightingType? GetKeyboardLightingType()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_KBD_PLATFORM_INFO, null, 4);
                if (result == null || result.Length == 0)
                {
                    // Some firmware refuses the empty call and answers the same query sent with four
                    // zero bytes (reported by the Ohman project on 8BD4, which then read as four zones).
                    // Read-only, and only tried when the empty call gave nothing.
                    result = SendBiosCommand(BiosCmd.Default, CMD_KBD_PLATFORM_INFO, new byte[4], 4);
                    if (result == null || result.Length == 0)
                    {
                        return null;
                    }

                    _logging?.Info("Keyboard lighting topology: the empty call failed; read it with a four-byte zero input");
                }

                // Signed: None is -1, which arrives as 0xFF.
                var value = (KeyboardLightingType)(sbyte)result[0];
                if (!Enum.IsDefined(typeof(KeyboardLightingType), value))
                {
                    _logging?.Info($"Keyboard lighting topology byte 0x{result[0]:X2} is not a known type - reporting unknown");
                    return null;
                }

                _logging?.Info($"Keyboard lighting topology: {value} (0x{result[0]:X2})");
                return value;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to read keyboard lighting topology: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Whether the BIOS reports any addressable keyboard lighting: Keyboard 0x01, bit 0 of
        /// byte 0, which is the only bit HP's own code reads.
        ///
        /// TREAT AS WEAK EVIDENCE, and prefer <see cref="GetKeyboardLightingType"/> wherever it
        /// answers. This command is widely described as "GetKbdType" and it is not one. Measured
        /// on board 8D87 across ten identical consecutive calls, byte 0 was:
        ///
        ///     0x0F, 0x1F, 0x3F, 0x7F, 0xFF, then 0xFF for every call after
        ///
        /// It grows on each call and saturates. A value that changes when nothing about the
        /// hardware changed cannot be a keyboard type, and once it has saturated at 0xFF bit 0 is
        /// set no matter what the answer should have been - so on a board behaving like this,
        /// "supported" is what this returns whether or not it is true. The same probe run against
        /// the topology command returned a stable 0x03 ten times out of ten.
        ///
        /// Kept because it is the right reading of this command on boards where the byte IS
        /// stable, and because naming the failure is more useful than deleting the evidence of it.
        /// Nothing in OmenCore gates on it.
        /// </summary>
        public bool? IsKeyboardLightingSupported()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_KBD_TYPE_GET, null, 4);
                if (result == null || result.Length == 0) return null;

                bool supported = (result[0] & 0x01) != 0;
                _logging?.Info($"Keyboard lighting supported: {supported} (byte 0 = 0x{result[0]:X2})");
                return supported;
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to read keyboard lighting support: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Get keyboard type.
        /// OmenMon: Cmd.Keyboard, 0x01
        ///
        /// Not every board answers this, and on some it is not answering the question at all.
        /// Board 8D87 (OMEN MAX 16, 2025 AMD) returns a byte that CHANGES BETWEEN IDENTICAL CALLS
        /// - 0x0F, 0x1F, 0x3F, 0x7F, then 0xFF from the fifth call on - so it is an accumulator
        /// that saturates, not a type. See <see cref="IsKeyboardLightingSupported"/>.
        ///
        /// So when this command yields something outside the declared range, fall through to
        /// <see cref="GetKeyboardLightingType"/>, which is the probe HP's own software uses, and
        /// map it back. A board where Keyboard 0x01 does answer is left on that path unchanged.
        /// </summary>
        public KbdType? GetKeyboardType()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_KBD_TYPE_GET, new byte[4], 4);
                if (result != null && result.Length > 0)
                {
                    var kbdType = DecodeKeyboardType(result);
                    if (kbdType != null)
                    {
                        _logging?.Info($"Keyboard type: {kbdType} (0x{result[0]:X2})");
                        return kbdType;
                    }

                    _logging?.Info($"Keyboard type byte 0x{result[0]:X2} is outside the declared KbdType range - trying the lighting topology probe");
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get keyboard type: {ex.Message}");
            }

            return MapLightingTypeToKbdType(GetKeyboardLightingType());
        }

        /// <summary>
        /// Map the lighting topology onto the narrower <see cref="KbdType"/>, for callers that
        /// still ask that question. Only RgbPerKey has an exact counterpart; the zone topologies
        /// describe lighting rather than layout, so they deliberately do not claim a key layout.
        /// </summary>
        internal static KbdType? MapLightingTypeToKbdType(KeyboardLightingType? lighting) => lighting switch
        {
            KeyboardLightingType.RgbPerKey => KbdType.PerKeyRgb,
            _ => null
        };

        /// <summary>
        /// Map the lighting topology onto how many <see cref="SetColorTable"/> zone slots the
        /// firmware actually declared for itself - the count that should go in the ColorTable's
        /// own byte 0 (see <see cref="SetColorTable"/>'s remarks on GitHub #212). Falls back to 4
        /// (the historical unconditional default, and still correct for the common case) when the
        /// topology is unknown or doesn't say - RgbPerKey and Normal/None never reach this path
        /// (per-key has its own command surface; unlit keyboards send nothing).
        /// </summary>
        internal static byte MapLightingTypeToZoneCount(KeyboardLightingType? lighting) => lighting switch
        {
            KeyboardLightingType.OneZoneWithNumpad => 1,
            KeyboardLightingType.OneZoneWithoutNumpad => 1,
            _ => 4
        };
        
        /// <summary>
        /// Check if keyboard backlight is supported.
        ///
        /// Asks the lighting topology first. That is what HP's own software gates on, and it gives
        /// a direct answer: anything other than None or Normal has addressable backlighting.
        ///
        /// The Keyboard 0x06 fallback below is kept for boards that answer it, but it is a weaker
        /// reading of a command that is not really this question - HP's constant for Keyboard 0x06
        /// is GET_LED_ANIMATION, and it wants a 128-byte reply. Asking for 4 bytes returns RTCD 5,
        /// which means WRONG OUTPUT BUFFER SIZE, not "unsupported". Board 8D87 hit exactly that:
        /// the old call reported no backlight on a machine whose backlight was lit, because a
        /// size complaint was being read as a capability answer.
        /// </summary>
        public bool HasBacklight()
        {
            if (!_isAvailable) return false;

            var topology = GetKeyboardLightingType();
            if (topology != null)
            {
                bool lit = topology is not (KeyboardLightingType.None or KeyboardLightingType.Normal);
                _logging?.Info($"Keyboard backlight supported: {lit} (topology {topology})");
                return lit;
            }

            try
            {
                // 128, not 4. See above - the reply is animation state, and the shorter buffer is
                // rejected rather than answered.
                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_HAS_BACKLIGHT, new byte[4], 128);
                if (result != null && result.Length > 0)
                {
                    var supported = result[0] != 0;
                    _logging?.Info($"Keyboard backlight supported: {supported} (animation byte 0 = 0x{result[0]:X2})");
                    return supported;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to check backlight support: {ex.Message}");
            }
            return false;
        }

        /// <summary>
        /// Set keyboard backlight on/off.
        /// OmenMon: Cmd.Keyboard, 0x05
        /// </summary>
        public bool SetBacklight(bool enabled)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set backlight: WMI BIOS not available");
                return false;
            }

            try
            {
                var data = new byte[4];
                data[0] = (byte)(enabled ? 0xE4 : 0x64);

                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_BACKLIGHT_SET, data, 0);
                if (result != null)
                {
                    _logging?.Info($"✓ Keyboard backlight: {(enabled ? "on" : "off")}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set backlight: {ex.Message}", ex);
            }
            return false;
        }

        /// <summary>
        /// Get current keyboard brightness level via WMI BIOS command type 4.
        /// Returns the raw brightness byte from BIOS, or -1 on failure.
        /// Known values: 0xE4 (228) = bright/on, 0x64 (100) = dim/off.
        /// Reference: OmenHubLighter OmenHsaClient.GetKeyboardBrightness()
        /// </summary>
        public int GetBrightness()
        {
            if (!_isAvailable) return -1;
            
            try
            {
                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_BRIGHTNESS_GET, new byte[4], 4);
                if (result != null && result.Length >= 1)
                {
                    var value = result[0];
                    _logging?.Info($"Keyboard brightness raw value: 0x{value:X2} ({value})");
                    return value;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get keyboard brightness: {ex.Message}");
            }
            return -1;
        }

        /// <summary>
        /// Set keyboard brightness level via WMI BIOS command type 5.
        /// This is a more fine-grained version of SetBacklight that sends the raw brightness byte.
        /// Known values: 0xE4 (228) = bright/on, 0x64 (100) = off, 50 = dim.
        /// Reference: OmenHubLighter OmenHsaClient.SetKeyboardBrightness()
        /// </summary>
        /// <param name="brightness">Raw brightness byte to send to BIOS</param>
        public bool SetBrightnessLevel(byte brightness)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set brightness: WMI BIOS not available");
                return false;
            }

            try
            {
                var data = new byte[4];
                data[0] = brightness;

                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_BACKLIGHT_SET, data, 0);
                if (result != null)
                {
                    _logging?.Info($"✓ Keyboard brightness set to 0x{brightness:X2} ({brightness})");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set brightness: {ex.Message}", ex);
            }
            return false;
        }

        /// <summary>
        /// Get current LED animation settings via WMI BIOS command type 6.
        /// Returns the raw animation data array, or null on failure.
        /// The animation data contains zone, color mode, timing, brightness, and color count info.
        /// Reference: OmenHubLighter OmenHsaConsts.WMILedAnimation enum
        /// </summary>
        public byte[]? GetLedAnimation()
        {
            if (!_isAvailable) return null;
            
            try
            {
                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_HAS_BACKLIGHT, new byte[4], 128);
                if (result != null && result.Length > 0)
                {
                    _logging?.Info($"LED animation data ({result.Length} bytes): " +
                        $"[{string.Join(", ", result.Take(12).Select(b => $"0x{b:X2}"))}...]");
                    return result;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get LED animation: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Set LED animation via WMI BIOS command type 7.
        /// Controls keyboard lighting effects (static, breathing, color cycle, wave).
        /// 
        /// Animation data structure (from OmenHubLighter WMILedAnimation enum):
        ///   Byte 0: Zone (which zone(s) to apply to)
        ///   Byte 1: ColorMode (effect type: 0=static, 1=breathing, 2=color cycle, etc.)
        ///   Byte 2-3: Time/speed (effect speed, lower = faster)
        ///   Byte 4: Brightness (0-100)
        ///   Byte 5: ColorCount (number of colors in the animation)
        ///   Bytes 6+: Color data (RGB values for animation colors)
        /// 
        /// Reference: OmenHubLighter OmenHsaConsts.WMI_CMD_TYPE_SET_LED_ANIMATION = 7
        /// </summary>
        /// <param name="animationData">Raw animation data to send to BIOS</param>
        public bool SetLedAnimation(byte[] animationData)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set LED animation: WMI BIOS not available");
                return false;
            }

            try
            {
                _logging?.Info($"Setting LED animation ({animationData.Length} bytes): " +
                    $"[{string.Join(", ", animationData.Take(12).Select(b => $"0x{b:X2}"))}...]");
                    
                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_ANIMATION_SET, animationData, 0);
                if (result != null)
                {
                    _logging?.Info("✓ LED animation applied successfully");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set LED animation: {ex.Message}", ex);
            }
            return false;
        }

        private const int ColorTablePad = 24;
        private byte? _resolvedZoneCount;

        /// <summary>
        /// Set from the board's keyboard entry. True only where a probe showed the one-zone layout (colour at offsets 1 to 3)
        /// is the one that lights the keyboard (8BD4, #212). Boards that answer one-zone but did not need it (8E10, #130:
        /// backlight died on 4.5.0) keep the four-zone payload they have always been sent.
        /// </summary>
        public bool OneZoneColourAfterCount { get; set; }

        /// <summary>
        /// Set from the board's keyboard entry. True only where an owner's probe showed the four-zone layout with the colours
        /// directly after the count byte (offsets 1 to 12, no 24-byte pad) is the one that lights every zone (8BCD, #244: the
        /// usual layout read back black and only the right-hand zone moved until the no-pad four-zone step). Every other board
        /// keeps the padded layout.
        /// </summary>
        public bool FourZoneColourAfterCount { get; set; }

        /// <summary>
        /// The zone count to declare when the caller does not say: the board's own topology, asked once. Callers that
        /// built a four-slot payload without a count (legacy service, brightness scaling, restore) used to send 4 on every
        /// board, which a single-zone keyboard rejects (GitHub #212).
        /// </summary>
        private byte ResolveZoneCount()
        {
            if (!OneZoneColourAfterCount) return 4; // every board but the one with evidence keeps the 4.4.5 payload (#130)
            if (_resolvedZoneCount.HasValue) return _resolvedZoneCount.Value;
            var topology = GetKeyboardLightingType();
            var zones = MapLightingTypeToZoneCount(topology);
            if (topology.HasValue) _resolvedZoneCount = zones; // an unanswered probe is not remembered as "four"
            return zones;
        }

        /// <summary>
        /// Builds the 128-byte colour table. Four-zone layout (verified on 8A13 and 8787): byte 0 = 4, colours from offset 25.
        /// One-zone layout (GitHub #212, board 8BD4; probe result in the roadmap's K.11): byte 0 = 1 and the single colour
        /// directly after the count, at offsets 1 to 3, because the same write at offset 25 left the keyboard dark. The firmware
        /// reports a single-zone write back at offset 25, so verification keeps reading there. *Implemented, pending retest by
        /// the 8BD4 owner.* Input is the usual 12-byte, four-slot array; a one-zone payload uses its first three bytes.
        /// </summary>
        internal static byte[] BuildColorTable(byte[] zoneColors, byte zoneCount, bool oneZoneColourAfterCount = true, bool fourZoneColourAfterCount = false)
        {
            var data = new byte[128];
            data[0] = zoneCount;
            if (zoneCount == 1 && oneZoneColourAfterCount)
                Array.Copy(zoneColors, 0, data, 1, Math.Min(zoneColors.Length, 3));
            else if (zoneCount > 1 && fourZoneColourAfterCount)
                Array.Copy(zoneColors, 0, data, 1, Math.Min(zoneColors.Length, 12));
            else
                Array.Copy(zoneColors, 0, data, 1 + ColorTablePad, Math.Min(zoneColors.Length, 12));
            return data;
        }

        /// <summary>
        /// Set keyboard color table for 4-zone keyboards.
        /// OmenMon: Cmd.Keyboard, 0x03
        /// 
        /// ColorTable structure (128 bytes total, matching OmenMon):
        /// Byte 0:      ZoneCount (4)
        /// Bytes 1-24:  Padding (24 bytes, must be 0)
        /// Bytes 25-36: RGB colors for each zone (3 bytes per zone x 4 zones = 12 bytes)
        /// Bytes 37+:   Unused (0)
        /// 
        /// Zone order (per OmenMon):
        /// Zone 0 (Right):       Arrows, nav block, right modifiers
        /// Zone 1 (Middle):      Right QWERTY (F6-F12), T/G/B boundary  
        /// Zone 2 (Left):        Left QWERTY (F1-F5), R/F/V boundary
        /// Zone 3 (WASD):        W/A/S/D keys
        /// </summary>
        /// <param name="zoneColors">12-byte array: [R0,G0,B0,R1,G1,B1,R2,G2,B2,R3,G3,B3]</param>
        /// <param name="ensureBacklightOn">If true, ensures backlight is enabled first</param>
        /// <param name="zoneCount">
        /// Byte 0 of the payload - what this command tells the firmware the keyboard is. When null it follows the board's own topology (4 if unknown).
        /// Before this parameter existed every caller sent 4, unconditionally,
        /// regardless of the actual keyboard). GitHub #212 (board 8BD4): a firmware-reported
        /// single-zone keyboard rejected every colour write this way, INCLUDING one where all four
        /// RGB slots carried the identical colour - ruling out "only slot 0 is read" and leaving
        /// "the firmware checks byte 0 against its own real zone count and discards the whole
        /// payload on a mismatch" as the standing hypothesis. Unconfirmed until a board owner tests
        /// it with the real count.
        /// </param>
        public bool SetColorTable(byte[] zoneColors, bool ensureBacklightOn = true, byte? zoneCount = null)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set color table: WMI BIOS not available");
                return false;
            }

            try
            {
                // Ensure backlight is on first (OmenMon behavior)
                if (ensureBacklightOn)
                {
                    _logging?.Info("SetColorTable: Ensuring backlight is ON before setting colors...");
                    SetBacklight(true);
                    System.Threading.Thread.Sleep(50); // Brief delay for hardware
                }
                
                var zones = zoneCount ?? ResolveZoneCount();
                var data = BuildColorTable(zoneColors, zones, OneZoneColourAfterCount, FourZoneColourAfterCount);
                int colorOffset = (zones == 1 && OneZoneColourAfterCount) || (zones > 1 && FourZoneColourAfterCount) ? 1 : 1 + ColorTablePad;

                _logging?.Info($"SetColorTable: ZoneCount={data[0]}, Colors at offset {colorOffset}: " +
                    $"Z0=#{data[colorOffset]:X2}{data[colorOffset+1]:X2}{data[colorOffset+2]:X2}" +
                    (zones == 1 && OneZoneColourAfterCount ? "" :
                    $", Z1=#{data[colorOffset+3]:X2}{data[colorOffset+4]:X2}{data[colorOffset+5]:X2}, " +
                    $"Z2=#{data[colorOffset+6]:X2}{data[colorOffset+7]:X2}{data[colorOffset+8]:X2}, " +
                    $"Z3=#{data[colorOffset+9]:X2}{data[colorOffset+10]:X2}{data[colorOffset+11]:X2}"));

                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_COLOR_SET, data, 0);
                if (result != null)
                {
                    _logging?.Info($"✓ Keyboard color table set (128-byte OmenMon format)");
                    return true;
                }
                else
                {
                    _logging?.Warn("SetColorTable: BIOS command returned null (may indicate failure)");
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set color table: {ex.Message}", ex);
            }
            return false;
        }
        
        /// <summary>
        /// Sends a prebuilt 128-byte colour table as-is. For the #212 payload probe (<see cref="ColorTableProbe"/>)
        /// only: it does not build, validate or retry anything.
        /// </summary>
        public bool SendColorTablePayload(byte[] table128)
        {
            if (!_isAvailable || table128.Length != 128) return false;
            try { return SendBiosCommand(BiosCmd.Keyboard, CMD_COLOR_SET, table128, 0) != null; }
            catch (Exception ex)
            {
                _logging?.Warn($"Raw colour table send failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Set a single keyboard zone color.
        /// Uses the same 128-byte ColorTable format as SetColorTable.
        /// </summary>
        public bool SetZoneColor(int zone, byte r, byte g, byte b)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set zone color: WMI BIOS not available");
                return false;
            }

            if (zone < 0 || zone > 3)
            {
                _logging?.Warn($"Invalid zone {zone}, must be 0-3");
                return false;
            }

            // One-zone boards that need the offset-1 layout (8BD4, #212): the four-slot read-modify-write below declares
            // four zones and left the keyboard dark on Quick Colors. Zone 0 is the keyboard; the other zones are no-ops.
            if (OneZoneColourAfterCount && ResolveZoneCount() == 1)
                return zone != 0 || SetColorTable(new[] { r, g, b }, ensureBacklightOn: false, zoneCount: 1);

            try
            {
                // Build proper 128-byte ColorTable structure
                // First get current colors so we only change the requested zone
                var currentColors = GetColorTable();
                
                var data = new byte[128];
                data[0] = 4; // Zone count
                
                const int COLOR_TABLE_PAD = 24;
                int readOffset = 1 + COLOR_TABLE_PAD; // the firmware always reports colours back at byte 25
                int colorOffset = FourZoneColourAfterCount ? 1 : readOffset; // ...but 8BCD only accepts them at byte 1 (#244)
                
                // Copy existing colors if available
                if (currentColors != null && currentColors.Length >= 37)
                {
                    Array.Copy(currentColors, readOffset, data, colorOffset, 12);
                }
                
                // Set the specific zone color
                int zoneOffset = colorOffset + (zone * 3);
                data[zoneOffset] = r;
                data[zoneOffset + 1] = g;
                data[zoneOffset + 2] = b;
                
                _logging?.Info($"SetZoneColor: Zone {zone} = R:{r} G:{g} B:{b} at offset {zoneOffset}");

                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_COLOR_SET, data, 0);
                if (result != null)
                {
                    _logging?.Info($"✓ Zone {zone} color set to R:{r} G:{g} B:{b}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set zone color: {ex.Message}", ex);
            }
            return false;
        }
        
        /// <summary>
        /// Get keyboard color table (for detecting current settings).
        /// OmenMon: Cmd.Keyboard, 0x02
        /// </summary>
        public byte[]? GetColorTable()
        {
            if (!_isAvailable) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_COLOR_GET, new byte[4], 128);
                if (result != null && result.Length > 0)
                {
                    _logging?.Info($"Got keyboard color table ({result.Length} bytes)");
                    return result;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get color table: {ex.Message}");
            }
            return null;
        }

        #endregion

        #region Light bar

        // The light bar is a SEPARATE DEVICE from the keyboard, and on a per-key chassis it is the
        // only thing the four-zone commands above can still reach. It has four zones, zone 0
        // LEFTMOST, and one write command that carries static colour, animation, brightness and off
        // all at once - which is why the payload below looks like several unrelated features
        // sharing a buffer. It is.
        //
        // Measured on board 8D87 (OMEN MAX 16-ak0xxx, BIOS F.07). Map and evidence:
        // omen-max-16/reference/wmi-commands.md#the-light-bar.

        private const uint CMD_LIGHTBAR_SET = 0x0B;    // Keyboard class. Static, animation, off.
        private const uint CMD_LIGHTBAR_GET_COLOR = 0x04;  // Default class. One zone per call.

        /// <summary>Zones on the bar, left to right.</summary>
        public const int LightBarZoneCount = 4;

        /// <summary>TargetDevice at payload[0]. 1 is the four-zone keyboard animation path.</summary>
        private const byte LightBarTarget = 0x00;

        /// <summary>
        /// The one colour this device must never be asked for.
        ///
        /// Its colour handling substitutes exactly two input values, and only two - #FF0000 becomes
        /// #FE0000, which is cosmetically free, and #FFFFFF becomes #FEA3DA, which is VISIBLY
        /// PURPLE-WHITE next to a real white. #FF0001 and #FFFFFE pass through byte-exact, so this
        /// is a two-entry lookup rather than a gamma curve or a clamp, and one entry off is enough
        /// to miss it. Asking for white and getting pink is the first thing a consumer of this API
        /// would hit and the last thing they could explain, so it is routed around here rather than
        /// documented and left to bite.
        /// </summary>
        private const uint LightBarPinkWhite = 0xFFFFFF;
        private const byte LightBarWhiteRed = 0xFF, LightBarWhiteGreen = 0xFF, LightBarWhiteBlue = 0xFE;

        /// <summary>Device-side animations. NOT the keyboard MCU's numbering - the same names have
        /// different values there, and Ghosting, Ripple and OMEN X do not exist on this path.</summary>
        public enum LightBarEffect : byte
        {
            Static = 0,
            LightingSync = 1,
            ColorCycle = 2,
            Starlight = 3,
            Breathing = 4,
            Wave = 6,
            Raindrop = 7,
            AudioPulse = 8,
            Confetti = 9,
            Sun = 10,
            Swipe = 11
        }

        public enum LightBarTheme : byte
        {
            Galaxy = 16, Volcano = 32, Jungle = 48, Ocean = 64, Custom = 80
        }

        public enum LightBarSpeed : byte { Slow = 0, Medium = 1, Fast = 2 }

        /// <summary>Only two directions exist here, unlike the keyboard's eight.</summary>
        public enum LightBarDirection : byte { Left = 4, Right = 8 }

        /// <summary>
        /// Paint the bar with up to four static colours, zone 0 leftmost.
        ///
        /// Fewer than four colours repeats the last one across the remaining zones, so a single
        /// colour fills the bar.
        /// </summary>
        public bool SetLightBarColors(IReadOnlyList<(byte R, byte G, byte B)> zoneColors, byte brightness = 100)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set light bar: WMI BIOS not available");
                return false;
            }

            if (zoneColors == null || zoneColors.Count == 0)
            {
                _logging?.Warn("SetLightBarColors: no colours given");
                return false;
            }

            var payload = new byte[128];
            payload[0] = LightBarTarget;
            payload[1] = (byte)LightBarEffect.Static;
            payload[3] = Math.Clamp(brightness, (byte)0, (byte)100);
            payload[6] = LightBarZoneCount;

            for (int zone = 0; zone < LightBarZoneCount; zone++)
            {
                var c = SubstituteWhite(zoneColors[Math.Min(zone, zoneColors.Count - 1)]);
                int at = 7 + (zone * 3);
                payload[at] = c.R;
                payload[at + 1] = c.G;
                payload[at + 2] = c.B;
            }

            return SendLightBar(payload, $"static, brightness {payload[3]}");
        }

        /// <summary>
        /// Run one of the bar's built-in animations.
        ///
        /// Two of them look broken when driven naively and neither is a fault. Swipe has no preset
        /// palette, so with a preset theme it renders BLACK - give it custom colours. Audio Pulse IS
        /// its two level bytes: at 0 it is black by definition, and reproducing it means feeding
        /// <paramref name="tribe"/> and <paramref name="bass"/> from an audio thread at around 5 Hz.
        /// Held at a constant level it shows a constant colour rather than pulsing.
        ///
        /// NO READBACK EXISTS for animation state on this board - HP's own getter (Keyboard 0x0C)
        /// answers FAIL. A true return means the firmware took the frame and nothing more.
        /// </summary>
        public bool SetLightBarAnimation(
            LightBarEffect effect,
            LightBarTheme theme = LightBarTheme.Galaxy,
            LightBarSpeed speed = LightBarSpeed.Medium,
            LightBarDirection direction = LightBarDirection.Left,
            byte brightness = 100,
            IReadOnlyList<(byte R, byte G, byte B)>? customColors = null,
            byte tribe = 0,
            byte bass = 0)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set light bar animation: WMI BIOS not available");
                return false;
            }

            var payload = new byte[128];
            payload[0] = LightBarTarget;
            payload[1] = (byte)effect;

            // Lighting sync carries no parameters at all; sending them is meaningless rather than
            // harmful, but leaving the frame bare is what HP does.
            if (effect != LightBarEffect.LightingSync)
            {
                // Speed, direction and theme share one byte. HP builds it by masking then adding -
                // &= 252 then speed, &= 243 then direction, &= 15 then theme - which is how you can
                // tell these are three fields in one byte rather than three adjacent bytes.
                payload[2] = (byte)(((byte)speed & 0x03) | ((byte)direction & 0x0C) | ((byte)theme & 0xF0));
                payload[3] = Math.Clamp(brightness, (byte)0, (byte)100);
                payload[4] = tribe;
                payload[5] = bass;

                if (theme == LightBarTheme.Custom && customColors is { Count: > 0 })
                {
                    payload[6] = (byte)Math.Min(customColors.Count, LightBarZoneCount);
                    for (int i = 0; i < payload[6]; i++)
                    {
                        var c = SubstituteWhite(customColors[i]);
                        int at = 7 + (i * 3);
                        payload[at] = c.R;
                        payload[at + 1] = c.G;
                        payload[at + 2] = c.B;
                    }
                }
            }

            if (effect == LightBarEffect.Swipe && theme != LightBarTheme.Custom)
                _logging?.Warn("Light bar Swipe has no preset palette and will render BLACK; use Custom colours");

            if (effect == LightBarEffect.AudioPulse && tribe == 0 && bass == 0)
                _logging?.Warn("Light bar Audio Pulse IS its two level bytes; at 0 it renders BLACK");

            return SendLightBar(payload, $"{effect}, theme {theme}, speed {speed}");
        }

        /// <summary>Turn the bar off - an all-zero payload, which is exactly what HP sends.</summary>
        public bool SetLightBarOff() => SendLightBar(new byte[128], "off");

        /// <summary>
        /// Read one zone's colour back, or null if the read failed.
        ///
        /// COLOUR is readable on this path; ANIMATION and BRIGHTNESS are not. That is the opposite
        /// of the keyboard MCU, where the whole effect record reads back and colour does not, so a
        /// caller carrying assumptions from one device to the other will be wrong both ways.
        /// </summary>
        public (byte R, byte G, byte B)? GetLightBarZoneColor(int zone)
        {
            if (!_isAvailable || zone < 0 || zone >= LightBarZoneCount) return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_LIGHTBAR_GET_COLOR,
                                             new byte[] { (byte)zone, 0, 0, 0 }, 4);
                if (result is { Length: >= 3 }) return (result[0], result[1], result[2]);
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to read light bar zone {zone}: {ex.Message}");
            }

            return null;
        }

        /// <summary>All four zone colours, left to right. Nulls where a zone would not answer.</summary>
        public (byte R, byte G, byte B)?[] GetLightBarColors()
        {
            var zones = new (byte R, byte G, byte B)?[LightBarZoneCount];
            for (int zone = 0; zone < LightBarZoneCount; zone++)
                zones[zone] = GetLightBarZoneColor(zone);
            return zones;
        }

        private static (byte R, byte G, byte B) SubstituteWhite((byte R, byte G, byte B) c)
        {
            uint packed = ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
            return packed == LightBarPinkWhite
                ? (LightBarWhiteRed, LightBarWhiteGreen, LightBarWhiteBlue)
                : c;
        }

        private bool SendLightBar(byte[] payload, string what)
        {
            try
            {
                // OutSize 128, NOT 0. The firmware answers this command with a 128-byte reply even
                // though the write needs nothing back, and asking for 0 makes SendBiosCommand
                // return null on a write that succeeded - so the colours landed while this method
                // reported failure. Measured: the readback showed the requested colours while the
                // return value said False. This is the OutSize the measured PowerShell lever uses.
                var result = SendBiosCommand(BiosCmd.Keyboard, CMD_LIGHTBAR_SET, payload, 128);
                if (result != null)
                {
                    _logging?.Info($"Light bar: {what} accepted");
                    return true;
                }

                _logging?.Warn($"Light bar: {what} returned null");
            }
            catch (Exception ex)
            {
                _logging?.Error($"Light bar: {what} failed: {ex.Message}", ex);
            }

            return false;
        }

        #endregion

        /// <summary>
        /// Set idle mode (affects power management).
        /// OmenMon: Cmd.Default, 0x31
        /// </summary>
        public bool SetIdleMode(bool enabled)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set idle mode: WMI BIOS not available");
                return false;
            }

            try
            {
                var data = new byte[4];
                data[0] = (byte)(enabled ? 1 : 0);

                var result = SendBiosCommand(BiosCmd.Default, CMD_IDLE_SET, data, 4);
                if (result != null)
                {
                    _logging?.Info($"✓ Idle mode: {(enabled ? "enabled" : "disabled")}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set idle mode: {ex.Message}", ex);
            }
            return false;
        }

        #region Display Overdrive

        /// <summary>
        /// Get display overdrive status.
        /// Returns true if overdrive is currently enabled, false if disabled.
        /// Returns null if the command is not supported on this system.
        /// </summary>
        public bool? GetDisplayOverdrive()
        {
            if (!_isAvailable)
                return null;

            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_OVERDRIVE_GET, null, 4);
                if (result != null && result.Length >= 1)
                {
                    bool enabled = result[0] != 0;
                    _logging?.Info($"Display overdrive status: {(enabled ? "enabled" : "disabled")}");
                    return enabled;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Display overdrive query not supported: {ex.Message}");
            }
            return null;
        }

        /// <summary>
        /// Enable or disable display overdrive (panel response time optimization).
        /// Supported on OMEN laptops with 165Hz+ displays.
        /// </summary>
        public bool SetDisplayOverdrive(bool enabled)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set display overdrive: WMI BIOS not available");
                return false;
            }

            try
            {
                var data = new byte[4];
                data[0] = (byte)(enabled ? 1 : 0);

                var result = SendBiosCommand(BiosCmd.Default, CMD_OVERDRIVE_SET, data, 4);
                if (result != null)
                {
                    _logging?.Info($"✓ Display overdrive: {(enabled ? "enabled" : "disabled")}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set display overdrive: {ex.Message}", ex);
            }
            return false;
        }

        /// <summary>
        /// Check if the current system supports display overdrive control.
        /// </summary>
        public bool SupportsDisplayOverdrive()
        {
            var result = GetDisplayOverdrive();
            return result.HasValue;
        }

        #endregion

        /// <summary>
        /// Send a command to the BIOS via CIM/WMI using OmenMon's exact implementation.
        ///
        /// <b>A zero return code is not proof that the EC answered.</b> These WMI methods are ACPI
        /// handlers that post the request into an EC mailbox and then poll a doorbell for about
        /// 100 ms. On timeout they return the result package with the return code still zero and the
        /// output buffer untouched, because the return code is only assigned on the dispatch switch's
        /// default arm. So a zero return code means "the ACPI method ran", never "the hardware
        /// replied", and a success carrying an all-zero buffer is indistinguishable from a timeout.
        ///
        /// That matters because the mailbox is a single shared buffer with no locking between OS
        /// agents, and OMEN Gaming Hub polls it continuously. Running alongside it is not the
        /// supported configuration, but it is a common one, and the failure is silent: during
        /// reverse-engineering on board 8D87, repeated identical reads returned four different
        /// values that were traceable to OGH's replies to its own questions - one byte tracked
        /// MSAcpi_ThermalZoneTemperature exactly. Stopping OGH made every reading stable.
        ///
        /// Callers should therefore validate the reply's content, not just its return code:
        /// <list type="bullet">
        /// <item>treat an all-zero buffer from a command that must report something non-zero as a
        /// failure, the way <see cref="GetFanLevel"/> already does before falling back;</item>
        /// <item>range-check decoded values where a range is known, the way
        /// <see cref="ParseFanRpmBuffer"/> already does;</item>
        /// <item>for anything that drives a write, prefer reading a second time and requiring
        /// agreement over trusting a single reply.</item>
        /// </list>
        ///
        /// A non-zero return code is the trustworthy direction: the firmware produced it
        /// deliberately, and the timeout path cannot. Note that 5 specifically means the output
        /// buffer was the wrong size, not that the command is unsupported - a genuine refusal
        /// persists across every size.
        /// </summary>
        /// <param name="command">The BIOS command class (Default, Keyboard, Legacy, GpuMode)</param>
        /// <param name="commandType">The specific command type/ID</param>
        /// <param name="inData">Input data bytes (can be null)</param>
        /// <param name="outDataSize">Expected output size: 0, 4, 128, 1024, or 4096</param>
        /// <returns>Output data bytes or empty array on success, null on failure</returns>
        private byte[]? SendBiosCommand(BiosCmd command, uint commandType, byte[]? inData, byte outDataSize)
        {
            if (IsFanWrite(command, commandType) && DesktopFanWriteGuard.IsBlocked)
            {
                _logging?.Warn($"Fan write 0x{commandType:X2} not sent: fan writes are disabled on desktops.");
                return null;
            }

            // Use legacy WMI if it was already determined to work
            if (_useLegacyWmi)
            {
                return SendBiosCommandLegacy(command, commandType, inData, outDataSize);
            }
            
            if (_cimSession == null || _biosMethods == null ||
                !MayTryCommand(_wmiCommandsDisabled, ref _wmiRetryAtMs, Environment.TickCount64))
                return null;
                
            // Initialize the output variable
            var outData = new byte[outDataSize];
            
            try
            {
                using CimInstance input = new(_biosData!);
                // Ensure Sign is set on each command (some BIOS versions require this)
                input.CimInstanceProperties["Sign"].Value = BiosSign;
                // Define the input arguments for the request
                // Must cast to uint for BIOS F.15+ compatibility (enum type causes "Invalid method Parameter(s)")
                input.CimInstanceProperties["Command"].Value = (uint)command;
                input.CimInstanceProperties["CommandType"].Value = commandType;

                if (inData == null)
                {
                    // Allow for a call with no data payload
                    input.CimInstanceProperties["Size"].Value = 0;
                }
                else
                {
                    input.CimInstanceProperties[BIOS_DATA_FIELD].Value = inData;
                    input.CimInstanceProperties["Size"].Value = inData.Length;
                }

                // Prepare the method parameters
                using CimMethodParametersCollection methodParams = new();
                methodParams.Add(CimMethodParameter.Create("InData", input, Microsoft.Management.Infrastructure.CimType.Instance, CimFlags.In));

                // Set 5-second timeout to prevent UI freeze from WMI hangs
                using var options = new CimOperationOptions
                {
                    Timeout = TimeSpan.FromSeconds(5)
                };

                // Call the pertinent method depending on the data size
                // Note: InvokeMethod with CimInstance requires namespace-less overload
                // The options parameter works with the (namespace, class, method, params, options) signature
                using CimMethodResult result = _cimSession.InvokeMethod(
                    BIOS_NAMESPACE, BIOS_METHOD_CLASS, BIOS_METHOD + Convert.ToString(outDataSize), methodParams, options);

                // Retrieve the resulting data
                using CimInstance? resultData = result.OutParameters["OutData"].Value as CimInstance;
                if (resultData != null)
                {
                    // Populate the output data variable
                    if (outDataSize != 0)
                    {
                        var payload = resultData.CimInstanceProperties["Data"].Value as byte[];
                        if (commandType == CMD_VICTUS_FAN_TACHOMETER && payload == null) return null;
                        outData = payload ?? outData;
                    }

                    // Get return code
                    var returnCode = Convert.ToInt32(resultData.CimInstanceProperties[BIOS_RETURN_CODE_FIELD].Value);

                    if (returnCode == 0)
                    {
                        _consecutiveFailures = 0; // Reset on success
                        if (_wmiCommandsDisabled)
                        {
                            _wmiCommandsDisabled = false;
                            _logging?.Info("WMI BIOS commands are answering again.");
                        }
                        TrackCommandResult(true);
                        AddCommandToHistory(commandType, true);
                        return outData;
                    }
                    else
                    {
                        // Log error with more detail for GPU commands
                        string errorMsg = $"BIOS command {command}:{commandType:X2} returned code {returnCode}";

                        // Add GPU power specific hints
                        if (commandType == CMD_GPU_SET_POWER)
                        {
                            errorMsg += " (GPU SetPower). Return codes: 1=NotImplemented, 2=InvalidArgs, 3=HardwareError, 4=NotSupported";
                        }

                        LogThrottledError(errorMsg);
                        AddCommandToHistory(commandType, false, $"Return code {returnCode}");
                    }
                }
            }
            catch (CimException ex)
            {
                // Log CIM failure once prominently, then keep subsequent entries at debug level.
                var cimError = $"CIM command failed: {ex.Message} (NativeErrorCode: {ex.NativeErrorCode}, StatusCode: {ex.StatusCode})";
                if (_useLegacyWmi || Interlocked.CompareExchange(ref _legacyFallbackTransitionLogged, 1, 0) == 1)
                {
                    _logging?.Debug(cimError);
                }
                else
                {
                    LogThrottledError(cimError);
                }
                _consecutiveFailures++;
                AddCommandToHistory(commandType, false, cimError);
            }
            catch (Exception ex)
            {
                LogThrottledError($"BIOS command failed: {ex.Message}");
                _consecutiveFailures++;
                AddCommandToHistory(commandType, false, ex.Message);
            }

            // Check if we should disable WMI commands
            if (_consecutiveFailures >= MaxConsecutiveFailures && !_wmiCommandsDisabled)
            {
                Interlocked.Exchange(ref _wmiRetryAtMs, Environment.TickCount64 + WmiRetryIntervalMs);
                _wmiCommandsDisabled = true;
                _logging?.Warn($"WMI BIOS commands paused after {MaxConsecutiveFailures} consecutive failures; trying again every {WmiRetryIntervalMs / 1000} s.");
            }
            
            // Try legacy WMI as fallback for BIOS F.15+ compatibility
            if (!_useLegacyWmi)
            {
                if (Interlocked.CompareExchange(ref _legacyFallbackTransitionLogged, 1, 0) == 0)
                {
                    _logging?.Info("CIM failed, trying legacy System.Management WMI...");
                }
                var legacyResult = SendBiosCommandLegacy(command, commandType, inData, outDataSize);
                if (legacyResult != null)
                {
                    _useLegacyWmi = true; // Use legacy from now on
                    _wmiCommandsDisabled = false;
                    _consecutiveFailures = 0;
                    if (Interlocked.CompareExchange(ref _legacyFallbackSuccessLogged, 1, 0) == 0)
                    {
                        _logging?.Info("✓ Legacy WMI fallback successful - switching to legacy mode");
                    }
                    return legacyResult;
                }
            }
            
            return null;
        }
        
        /// <summary>
        /// While commands are paused, lets one through per <see cref="WmiRetryIntervalMs"/>. The pause used to last until
        /// OmenCore was restarted, so a restart of the Windows WMI service ended fan control for the session.
        /// </summary>
        internal static bool MayTryCommand(bool paused, ref long retryAtMs, long nowMs)
        {
            if (!paused) return true;
            var due = Interlocked.Read(ref retryAtMs);
            return nowMs >= due && Interlocked.CompareExchange(ref retryAtMs, nowMs + WmiRetryIntervalMs, due) == due;
        }

        /// <summary>
        /// Legacy System.Management WMI fallback for BIOS F.15+ compatibility.
        /// Some newer BIOS versions don't work with Microsoft.Management.Infrastructure CIM.
        /// </summary>
        private byte[]? SendBiosCommandLegacy(BiosCmd command, uint commandType, byte[]? inData, byte outDataSize)
        {
            try
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();
                
                // Get the BIOS methods instance
                using var methodClass = new ManagementClass(scope, new ManagementPath("hpqBIntM"), null);
                using var instances = methodClass.GetInstances();
                
                ManagementObject? biosInstance = null;
                foreach (ManagementObject obj in instances)
                {
                    if (obj["InstanceName"]?.ToString()?.Contains(BIOS_METHOD_INSTANCE) == true)
                    {
                        biosInstance = obj;
                        break;
                    }
                    obj.Dispose();
                }
                
                if (biosInstance == null)
                {
                    _logging?.Debug("Legacy WMI: BIOS instance not found");
                    return null;
                }
                
                using (biosInstance)
                {
                    // Create input data object
                    using var dataClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);
                    using var inputData = dataClass.CreateInstance();
                    
                    inputData["Sign"] = BiosSign;
                    inputData["Command"] = (uint)command;
                    inputData["CommandType"] = commandType;
                    inputData["Size"] = (uint)(inData?.Length ?? 0);
                    if (inData != null)
                    {
                        inputData["hpqBData"] = inData;
                    }
                    
                    // Invoke method
                    string methodName = $"hpqBIOSInt{outDataSize}";
                    using var inParams = biosInstance.GetMethodParameters(methodName);
                    inParams["InData"] = inputData;
                    
                    using var outParams = biosInstance.InvokeMethod(methodName, inParams, null);
                    
                    if (outParams != null)
                    {
                        using var outDataObj = outParams["OutData"] as ManagementBaseObject;
                        if (outDataObj != null)
                        {
                            var returnCode = Convert.ToInt32(outDataObj["rwReturnCode"]);
                            if (returnCode == 0)
                            {
                                TrackCommandResult(true);
                                AddCommandToHistory(commandType, true);
                                if (outDataSize > 0)
                                {
                                    return outDataObj["Data"] as byte[] ??
                                        (commandType == CMD_VICTUS_FAN_TACHOMETER ? null : new byte[outDataSize]);
                                }
                                return new byte[0];
                            }
                            _logging?.Debug($"Legacy WMI: Command returned code {returnCode}");
                            TrackCommandResult(false);
                            AddCommandToHistory(commandType, false, $"Return code {returnCode}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logging?.Debug($"Legacy WMI fallback failed: {ex.Message}");
                TrackCommandResult(false);
                AddCommandToHistory(commandType, false, ex.Message);
            }
            
            return null;
        }
        
        /// <summary>
        /// Log errors with throttling to prevent log spam during repeated failures.
        /// </summary>
        private void LogThrottledError(string message)
        {
            _errorCount++;
            var now = DateTime.Now;
            if ((now - _lastErrorLog).TotalSeconds >= ErrorLogIntervalSeconds)
            {
                if (_errorCount > 1)
                {
                    _logging?.Warn($"{message} (repeated {_errorCount}x in last {ErrorLogIntervalSeconds}s)");
                }
                else
                {
                    _logging?.Warn(message);
                }
                _lastErrorLog = now;
                _errorCount = 0;
            }
        }

        /// <summary>
        /// Extend the fan countdown timer to prevent BIOS from reverting to default mode.
        /// HP OMEN BIOS automatically reverts fan settings after 120 seconds without this.
        /// This method should be called periodically (every 60-90 seconds) when using custom fan modes.
        /// 
        /// Uses WMI BIOS idle command to reset the countdown.
        /// </summary>
        public void ExtendFanCountdown()
        {
            if (!_isAvailable) return;
            
            try
            {
                // OmenMon extends countdown by either:
                // 1. Writing to EC register 0x63 (XFCD) directly
                // 2. Or by re-issuing the SetFanLevel command with current values
                
                // Method 1: Try to get current fan level and re-apply it
                var currentLevel = GetFanLevel();
                if (currentLevel.HasValue)
                {
                    var data = new byte[4];
                    data[0] = currentLevel.Value.fan1;
                    data[1] = currentLevel.Value.fan2;
                    data[2] = 0x00;
                    data[3] = 0x00;
                    
                    var result = SendBiosCommand(BiosCmd.Default, CMD_FAN_SET_LEVEL, data, 0);
                    if (result != null)
                    {
                        _logging?.Debug("Extended fan countdown via SetFanLevel");
                        return;
                    }
                }
                
                // Method 2: If that fails, try SetIdle(false) which can also reset the timer
                var idleResult = SetIdleMode(false);
                if (idleResult)
                {
                    _logging?.Debug("Extended fan countdown via SetIdleMode(false)");
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to extend fan countdown: {ex.Message}");
            }
        }

        #region Battery Care (Charge Limit)
        
        /// <summary>
        /// Battery care mode setting for limiting charge to preserve battery health.
        /// </summary>
        public enum BatteryCareMode : byte
        {
            /// <summary>Charge to 100% (default)</summary>
            Disabled = 0x00,
            /// <summary>Limit charge to ~80% for longevity</summary>
            Enabled = 0x01
        }
        
        /// <summary>
        /// Get current battery care mode (charge limit status).
        /// </summary>
        /// <returns>True if charge limit is enabled (~80%), False if full charge, null if unavailable</returns>
        public bool? GetBatteryCareMode()
        {
            if (!_isAvailable) return null;
            
            try
            {
                var result = SendBiosCommand(BiosCmd.Default, CMD_BATTERY_CARE, new byte[4], 4);
                if (result != null && result.Length >= 1)
                {
                    var enabled = result[0] == (byte)BatteryCareMode.Enabled;
                    _logging?.Info($"Battery care mode: {(enabled ? "Enabled (80%)" : "Disabled (100%)")}");
                    return enabled;
                }
            }
            catch (Exception ex)
            {
                _logging?.Warn($"Failed to get battery care mode: {ex.Message}");
            }
            return null;
        }
        
        /// <summary>
        /// Set battery care mode (charge limit).
        /// When enabled, battery will only charge to ~80% to preserve longevity.
        /// </summary>
        /// <param name="enabled">True to limit to 80%, False for full charge</param>
        /// <returns>True if successful</returns>
        public bool SetBatteryCareMode(bool enabled)
        {
            if (!_isAvailable)
            {
                _logging?.Warn("Cannot set battery care mode: WMI BIOS not available");
                return false;
            }
            
            try
            {
                var data = new byte[4];
                data[0] = enabled ? (byte)BatteryCareMode.Enabled : (byte)BatteryCareMode.Disabled;
                data[1] = 0x00;
                data[2] = 0x00;
                data[3] = 0x00;
                
                var result = SendBiosCommand(BiosCmd.Default, CMD_BATTERY_CARE, data, 0);
                if (result != null)
                {
                    _logging?.Info($"✓ Battery care mode set: {(enabled ? "Enabled (80%)" : "Disabled (100%)")}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logging?.Error($"Failed to set battery care mode: {ex.Message}", ex);
            }
            return false;
        }
        
        #endregion

        #region Helper Methods

        /// <summary>
        /// Get system model name from WMI for model-based detection.
        /// </summary>
        private string? GetModelName()
        {
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT Model FROM Win32_ComputerSystem");
                foreach (var obj in searcher.Get())
                {
                    return obj["Model"]?.ToString();
                }
            }
            catch
            {
                // Ignore errors - fallback to BIOS-reported version
            }
            return null;
        }

        #endregion
        
        #region BIOS Reliability Tracking (v2.7.0)
        
        /// <summary>
        /// Track a command result for reliability statistics.
        /// </summary>
        private void TrackCommandResult(bool success)
        {
            lock (_statsLock)
            {
                _totalCommandAttempts++;
                if (success)
                    _totalCommandSuccesses++;
                else
                    _totalCommandFailures++;
            }
        }

        /// <summary>
        /// Friendly name for a raw BIOS CommandType value, for diagnostics readability.
        /// Falls back to the raw hex value for anything not in this list.
        /// </summary>
        private static string DescribeCommand(uint commandType) => commandType switch
        {
            CMD_FAN_GET_COUNT => "FanGetCount",
            CMD_FAN_SET_LEVEL => "FanSetLevel",
            CMD_FAN_GET_LEVEL => "FanGetLevel",
            CMD_FAN_GET_LEVEL_V2 => "FanGetLevelV2",
            CMD_FAN_GET_RPM => "FanGetRpm",
            CMD_FAN_MODE_SET => "FanModeSet",
            CMD_FAN_MAX_GET => "FanMaxGet",
            CMD_FAN_MAX_SET => "FanMaxSet",
            CMD_SYSTEM_GET_DATA => "SystemGetData",
            CMD_POWER_LIMITS_SET => "PowerLimitsSet",
            CMD_GPU_GET_POWER => "GpuGetPower",
            CMD_GPU_SET_POWER => "GpuSetPower",
            CMD_GPU_GET_MODE => "GpuGetMode/GpuGetModeLegacy",
            CMD_TEMP_GET => "TempGet",
            CMD_BACKLIGHT_SET => "BacklightSet",
            CMD_COLOR_GET => "ColorGet",
            CMD_COLOR_SET => "ColorSet",
            CMD_KBD_TYPE_GET => "KbdTypeGet",
            CMD_KBD_PLATFORM_INFO => "KbdLightingTopology",
            CMD_BRIGHTNESS_GET => "BrightnessGet",
            CMD_HAS_BACKLIGHT => "HasBacklight",
            CMD_ANIMATION_SET => "AnimationSet",
            CMD_IDLE_SET => "IdleSet",
            CMD_BATTERY_CARE => "BatteryCare",
            CMD_OVERDRIVE_GET => "OverdriveGet",
            CMD_OVERDRIVE_SET => "OverdriveSet",
            _ => $"0x{commandType:X2}"
        };

        /// <summary>
        /// Record a BIOS command attempt for the diagnostics export's WMI command history.
        /// Captures every command routed through SendBiosCommand/SendBiosCommandLegacy
        /// (fan, GPU power, battery care, lighting, etc.), not just fan commands.
        /// </summary>
        private void AddCommandToHistory(uint commandType, bool success, string? error = null)
        {
            lock (_commandHistory)
            {
                _commandHistory.Add(new WmiCommandHistoryEntry
                {
                    Timestamp = DateTime.Now,
                    Command = DescribeCommand(commandType),
                    Success = success,
                    Error = error
                });

                if (_commandHistory.Count > MaxCommandHistoryEntries)
                {
                    _commandHistory.RemoveAt(0);
                }
            }
        }

        /// <summary>
        /// Get recent BIOS command history for diagnostics export.
        /// </summary>
        public IReadOnlyList<WmiCommandHistoryEntry> GetCommandHistory()
        {
            lock (_commandHistory)
            {
                return _commandHistory.ToList();
            }
        }


        /// <summary>
        /// Get BIOS query reliability statistics.
        /// </summary>
        public BiosReliabilityStats GetReliabilityStats()
        {
            lock (_statsLock)
            {
                return new BiosReliabilityStats
                {
                    TotalAttempts = _totalCommandAttempts,
                    Successes = _totalCommandSuccesses,
                    Failures = _totalCommandFailures,
                    SuccessRate = _totalCommandAttempts > 0 
                        ? (double)_totalCommandSuccesses / _totalCommandAttempts * 100.0 
                        : 0,
                    ConsecutiveFailures = _consecutiveFailures,
                    HeartbeatHealth = _heartbeatHealth,
                    HeartbeatAge = HeartbeatAge,
                    StatsResetTime = _statsResetTime,
                    StatsDuration = DateTime.Now - _statsResetTime,
                    IsUsingLegacyWmi = _useLegacyWmi,
                    WmiCommandsDisabled = _wmiCommandsDisabled
                };
            }
        }
        
        /// <summary>
        /// Reset reliability statistics (e.g., after a manual reset or mode change).
        /// </summary>
        public void ResetReliabilityStats()
        {
            lock (_statsLock)
            {
                _totalCommandAttempts = 0;
                _totalCommandSuccesses = 0;
                _totalCommandFailures = 0;
                _statsResetTime = DateTime.Now;
                _logging?.Info("BIOS reliability stats reset");
            }
        }
        
        #endregion

        public void Dispose()
        {
            if (!_disposed)
            {
                StopHeartbeat();
                _biosData?.Dispose();
                _biosMethods?.Dispose();
                _cimSession?.Dispose();
                _disposed = true;
            }
        }
    }
    
    /// <summary>
    /// WMI heartbeat health status.
    /// </summary>
    public enum WmiHeartbeatHealth
    {
        /// <summary>Status not yet determined.</summary>
        Unknown,
        
        /// <summary>Heartbeat working normally.</summary>
        Healthy,
        
        /// <summary>Occasional failures but still functional.</summary>
        Degraded,
        
        /// <summary>Multiple consecutive failures - WMI commands may not work.</summary>
        Failing
    }
    
    /// <summary>
    /// BIOS WMI query reliability statistics (v2.7.0).
    /// </summary>
    public class BiosReliabilityStats
    {
        /// <summary>Total number of WMI command attempts.</summary>
        public long TotalAttempts { get; set; }
        
        /// <summary>Number of successful commands.</summary>
        public long Successes { get; set; }
        
        /// <summary>Number of failed commands.</summary>
        public long Failures { get; set; }
        
        /// <summary>Success rate as percentage (0-100).</summary>
        public double SuccessRate { get; set; }
        
        /// <summary>Current consecutive failure count.</summary>
        public int ConsecutiveFailures { get; set; }
        
        /// <summary>Heartbeat health status.</summary>
        public WmiHeartbeatHealth HeartbeatHealth { get; set; }
        
        /// <summary>Time since last successful heartbeat.</summary>
        public TimeSpan HeartbeatAge { get; set; }
        
        /// <summary>When statistics tracking started.</summary>
        public DateTime StatsResetTime { get; set; }
        
        /// <summary>Duration of statistics tracking.</summary>
        public TimeSpan StatsDuration { get; set; }
        
        /// <summary>Whether legacy WMI is being used.</summary>
        public bool IsUsingLegacyWmi { get; set; }
        
        /// <summary>Whether WMI commands have been disabled due to failures.</summary>
        public bool WmiCommandsDisabled { get; set; }
        
        /// <summary>Overall health rating based on success rate.</summary>
        public string HealthRating => SuccessRate switch
        {
            >= 99 => "Excellent",
            >= 95 => "Good",
            >= 80 => "Fair",
            >= 50 => "Poor",
            _ => "Critical"
        };
        
        /// <summary>Summary text for UI display.</summary>
        public string Summary => $"{Successes}/{TotalAttempts} commands ({SuccessRate:F1}% success, {HealthRating})";
    }
}
