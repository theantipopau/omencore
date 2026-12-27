using System;
using OmenCore.Localization;
using OmenCore.Services;

namespace OmenCore.Utils
{
    /// <summary>
    /// Display projection of a Core <c>SystemAlert</c> for the monitoring dashboard.
    /// Core composes the canonical English title/message (threshold crossings are logged with
    /// them, so those strings stay untouched data); localization happens here, at the display
    /// boundary, exactly like <see cref="ModelIdentityDisplay"/>. The numeric value is carried
    /// over verbatim - the templates below only translate the surrounding sentences.
    /// </summary>
    public static class AlertDisplay
    {
        /// <summary>Localized title for a canonical Core alert title; unknown titles pass through.</summary>
        public static string LocalizeTitle(string canonical) => canonical switch
        {
            "High CPU Temperature" => Strings.Alert_HighCpuTemperatureTitle,
            "Elevated CPU Temperature" => Strings.Alert_ElevatedCpuTemperatureTitle,
            "High GPU Temperature" => Strings.Alert_HighGpuTemperatureTitle,
            "Elevated GPU Temperature" => Strings.Alert_ElevatedGpuTemperatureTitle,
            "High Power Consumption" => Strings.Alert_HighPowerConsumptionTitle,
            "Battery Health Warning" => Strings.Alert_BatteryHealthWarningTitle,
            _ => canonical
        };

        /// <summary>
        /// Localized body for a canonical Core alert message. Each template embeds exactly one
        /// value copied byte-for-byte from the canonical text, so 83.0 and 83,0 both survive
        /// regardless of which culture the producing thread used. Unrecognized shapes (an
        /// upstream rewording, for instance) fall back to the canonical English sentence rather
        /// than rendering a half-parsed string.
        /// </summary>
        public static string LocalizeMessage(string canonical)
        {
            if (TryExtract(canonical, "CPU temperature is ", "°C.", out var value))
            {
                return HasCoolingAdvice(canonical)
                    ? string.Format(Strings.Alert_CpuTemperatureCoolingFormat, value)
                    : string.Format(Strings.Alert_CpuTemperatureFormat, value);
            }

            if (TryExtract(canonical, "GPU temperature is ", "°C.", out value))
            {
                return HasCoolingAdvice(canonical)
                    ? string.Format(Strings.Alert_GpuTemperatureCoolingFormat, value)
                    : string.Format(Strings.Alert_GpuTemperatureFormat, value);
            }

            if (TryExtract(canonical, "System is drawing ", "W.", out value))
            {
                return string.Format(Strings.Alert_PowerFormat, value);
            }

            if (TryExtract(canonical, "Battery health is at ", "%.", out value))
            {
                return string.Format(Strings.Alert_BatteryFormat, value);
            }

            return canonical;
        }

        /// <summary>Localized projection used by the dashboard's alert list.</summary>
        public static AlertDisplayItem Localize(SystemAlert alert) => new()
        {
            Icon = alert.Icon ?? string.Empty,
            Title = LocalizeTitle(alert.Title ?? string.Empty),
            Message = LocalizeMessage(alert.Message ?? string.Empty),
            Timestamp = alert.Timestamp ?? string.Empty,
        };

        private static bool HasCoolingAdvice(string canonical) =>
            canonical.Contains("Consider improving cooling.", StringComparison.Ordinal);

        /// <summary>
        /// Splits <paramref name="canonical"/> into the numeric value between the known prefix and
        /// tail. The tail may be followed by an advice sentence, which the prefix/tail match does
        /// not care about. The value must look numeric; anything else refuses to localize.
        /// </summary>
        private static bool TryExtract(string canonical, string prefix, string tail, out string value)
        {
            value = string.Empty;
            if (canonical == null || !canonical.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            int tailIndex = canonical.IndexOf(tail, prefix.Length, StringComparison.Ordinal);
            if (tailIndex < 0)
            {
                return false;
            }

            value = canonical.Substring(prefix.Length, tailIndex - prefix.Length);
            foreach (var ch in value)
            {
                if (!char.IsDigit(ch) && ch != '.' && ch != ',' && ch != '-' && ch != '+')
                {
                    return false;
                }
            }

            return value.Length > 0;
        }
    }

    /// <summary>What the alert list template binds: localized title/message, original icon and time.</summary>
    public sealed class AlertDisplayItem
    {
        public string Icon { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public string Timestamp { get; init; } = string.Empty;
    }
}
