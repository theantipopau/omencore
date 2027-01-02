using System;

namespace OmenCore.Hardware
{
    /// <summary>
    /// How often the hardware worker reads its sensors, by how long ago the app last asked for them. On most laptops the
    /// app only asks when another source fails, so the worker used to read everything up to twice a second for nobody.
    /// Linked into the worker project; dependency-free for that reason.
    /// </summary>
    internal static class WorkerPollPacing
    {
        internal const int ActiveDelayMs = 1000;
        internal const int IdleDelayMs = 3000;

        /// <summary>Not stopped altogether: the CPU energy counter that package power comes from wraps within minutes.</summary>
        internal const int AsleepDelayMs = 30_000;

        /// <summary>A sample older than this is refreshed before it is answered with.</summary>
        internal static readonly TimeSpan OldestAnswer = TimeSpan.FromSeconds(5);

        /// <summary>Below the app's own 500 ms wait (LibreHardwareMonitorImpl.WorkerSampleWaitMs).</summary>
        internal static readonly TimeSpan RefreshWait = TimeSpan.FromMilliseconds(400);

        internal static int DelayMs(TimeSpan sinceLastRequest) => sinceLastRequest.TotalSeconds switch
        {
            >= 60 => AsleepDelayMs,
            >= 15 => IdleDelayMs,
            _ => ActiveDelayMs
        };
    }
}
