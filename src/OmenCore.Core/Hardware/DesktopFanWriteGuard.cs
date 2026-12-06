using System;
using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OmenCore.Hardware
{
    /// <summary>
    /// Answers "is this a desktop?" without capability detection, so paths that never build
    /// <see cref="DeviceCapabilities"/> (the uninstaller's --restore-fans above all) still respect the desktop fan
    /// write block. An OMEN 45L (8A96) had fan level 20/20 written by the uninstaller because only FanService and the
    /// controller factory checked it. Reads the SMBIOS values Windows keeps in the registry; the installer script reads
    /// the same two values.
    /// </summary>
    public static class DesktopFanWriteGuard
    {
        private const string BiosKey = @"HARDWARE\DESCRIPTION\System\BIOS";

        private static readonly Regex DesktopModelName = new(
            @"\b(25L|30L|35L|40L|45L|Obelisk|Desktop)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Lazy<bool> Blocked = new(Detect);

        /// <summary>True when fan writes must not be sent to this machine's firmware.</summary>
        public static bool IsBlocked => Blocked.Value;

        /// <summary>
        /// Same chassis rule as <see cref="DeviceCapabilities.FanWritesBlockedForSafety"/>, plus the desktop names.
        /// Unknown values do not block: a laptop must still get its firmware Max flag released.
        /// </summary>
        internal static bool IsDesktop(string? modelName, int enclosureType) =>
            // Bit 7 of the SMBIOS enclosure type is the chassis-lock flag, not part of the type.
            new DeviceCapabilities { Chassis = (ChassisType)(enclosureType & 0x7F) }.IsDesktop ||
            IsDesktopModelName(modelName);

        internal static bool IsDesktopModelName(string? modelName) =>
            !string.IsNullOrEmpty(modelName) && DesktopModelName.IsMatch(modelName);

        private static bool Detect()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(BiosKey);
                return IsDesktop(key?.GetValue("SystemProductName") as string, key?.GetValue("EnclosureType") as int? ?? 0);
            }
            catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
