using System;
using System.Globalization;
using System.Windows.Data;
using OmenCore.Models;

namespace OmenCore.Utils
{
    /// <summary>
    /// Fan speed text that labels an estimate as one. A board without a tachometer answers with
    /// the commanded level times 100 (8F1C: 2000 at level 20), which reads exactly like a
    /// measurement, so the UI says "estimated" instead.
    /// </summary>
    public static class FanRpmEstimateDisplay
    {
        public static string FanRpmText(FanTelemetry? fan)
        {
            if (fan == null) return string.Empty;
            if (fan.RpmState == TelemetryDataState.Unavailable) return "RPM unavailable (fan responding)";
            return fan.RpmSource == RpmSource.Estimated
                ? string.Format("~{0} RPM (estimated)", fan.SpeedRpm)
                : fan.SpeedRpm.ToString(CultureInfo.CurrentCulture) + " RPM";
        }

        public static string FanRpmCaption(bool estimated) => estimated ? "RPM (estimated)" : "RPM";

        public static string TrayFanLine(int fan1Rpm, int fan2Rpm, bool estimated)
        {
            if (fan2Rpm > 0)
            {
                return string.Format(estimated ? "CPU Fan: {0} · GPU Fan: {1} RPM (estimated)" : "CPU Fan: {0} · GPU Fan: {1} RPM", fan1Rpm, fan2Rpm);
            }

            return fan1Rpm > 0
                ? string.Format(estimated ? "Fan: {0} RPM (estimated)" : "Fan: {0} RPM", fan1Rpm)
                : "Fan: —";
        }
    }

    /// <summary>Fan speed text for a <see cref="FanTelemetry"/> row; labels an estimate as one.</summary>
    public class FanRpmTextDisplayConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
            => FanRpmEstimateDisplay.FanRpmText(value as FanTelemetry);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
