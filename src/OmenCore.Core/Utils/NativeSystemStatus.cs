using System;
using System.Runtime.InteropServices;

namespace OmenCore.Utils
{
    /// <summary>
    /// Memory, CPU load, CPU clock and battery drain read straight from Windows. The monitor used to ask WMI (and a
    /// performance counter) for these on every poll, which also keeps the WMI provider process busy. Every method
    /// returns null when Windows gives no answer, so a caller never shows a made-up number.
    /// </summary>
    internal static class NativeSystemStatus
    {
        private const int SystemBatteryStateLevel = 5;
        private const int ProcessorInformationLevel = 11;
        private const double BytesPerGb = 1024.0 * 1024 * 1024;

        public static (double TotalGb, double UsedGb)? GetMemory()
        {
            var status = new MEMORYSTATUSEX { Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            return GlobalMemoryStatusEx(ref status)
                ? (status.TotalPhys / BytesPerGb, (status.TotalPhys - status.AvailPhys) / BytesPerGb)
                : null;
        }

        /// <summary>Same value as Win32_Processor.CurrentClockSpeed (both report the first processor).</summary>
        public static double? GetCpuClockMhz()
        {
            var info = new PROCESSOR_POWER_INFORMATION[Environment.ProcessorCount];
            var size = (uint)(info.Length * Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>());
            return CallNtPowerInformation(ProcessorInformationLevel, IntPtr.Zero, 0, info, size) == 0 && info[0].CurrentMhz > 0
                ? info[0].CurrentMhz
                : null;
        }

        /// <summary>Battery drain in watts; 0 while the battery is not discharging.</summary>
        public static double? GetBatteryDischargeWatts()
        {
            if (CallNtPowerInformation(SystemBatteryStateLevel, IntPtr.Zero, 0, out SYSTEM_BATTERY_STATE state,
                    (uint)Marshal.SizeOf<SYSTEM_BATTERY_STATE>()) != 0)
            {
                return null;
            }
            return DischargeWatts(state.BatteryPresent != 0, state.Discharging != 0, state.Rate);
        }

        /// <summary>Rate is in milliwatts, negative while discharging; 0x80000000 means unknown.</summary>
        internal static double? DischargeWatts(bool present, bool discharging, int rate)
        {
            if (!present || rate == int.MinValue) return null;
            if (!discharging) return 0;
            var watts = Math.Abs(rate) / 1000.0;
            return watts < 500 ? watts : null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESSOR_POWER_INFORMATION
        {
            public uint Number, MaxMhz, CurrentMhz, MhzLimit, MaxIdleState, CurrentIdleState;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_BATTERY_STATE
        {
            public byte AcOnLine, BatteryPresent, Charging, Discharging, Spare1, Spare2, Spare3, Tag;
            public uint MaxCapacity, RemainingCapacity;
            public int Rate;
            public uint EstimatedTime, DefaultAlert1, DefaultAlert2;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);

        [DllImport("powrprof.dll")]
        private static extern uint CallNtPowerInformation(int level, IntPtr input, uint inputLength, [Out] PROCESSOR_POWER_INFORMATION[] output, uint outputLength);

        [DllImport("powrprof.dll")]
        private static extern uint CallNtPowerInformation(int level, IntPtr input, uint inputLength, out SYSTEM_BATTERY_STATE output, uint outputLength);
    }

    /// <summary>CPU load between two calls, from the system's own idle and busy times.</summary>
    internal sealed class CpuLoadMeter
    {
        private long _idle, _total;
        private double? _last;

        public double? Read() =>
            GetSystemTimes(out var idle, out var kernel, out var user) ? Update(idle, kernel + user) : _last;

        /// <summary>Kernel time already contains the idle time, so the total is kernel + user.</summary>
        internal double? Update(long idle, long total)
        {
            var totalDelta = total - _total;
            if (_total > 0 && totalDelta > 0)
            {
                _last = Math.Clamp(100.0 * (totalDelta - (idle - _idle)) / totalDelta, 0, 100);
            }
            (_idle, _total) = (idle, total);
            return _last;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    }

    /// <summary>
    /// Spaces out attempts on a sensor that failed: 10 s, 20 s, 40 s and so on up to 10 minutes. One failed read used
    /// to switch a sensor off until OmenCore was restarted.
    /// </summary>
    internal sealed class SensorRetry
    {
        internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(10);
        internal static readonly TimeSpan LongestDelay = TimeSpan.FromMinutes(10);

        private int _failures;
        private DateTime _retryAtUtc;

        public bool IsDue(DateTime nowUtc) => nowUtc >= _retryAtUtc;

        public void Succeeded()
        {
            _failures = 0;
            _retryAtUtc = DateTime.MinValue;
        }

        /// <summary>Returns true for the first failure of a series, the one worth a log line.</summary>
        public bool Failed(DateTime nowUtc)
        {
            var delay = TimeSpan.FromTicks(FirstDelay.Ticks << Math.Min(_failures, 6));
            _retryAtUtc = nowUtc + (delay < LongestDelay ? delay : LongestDelay);
            return ++_failures == 1;
        }
    }
}
