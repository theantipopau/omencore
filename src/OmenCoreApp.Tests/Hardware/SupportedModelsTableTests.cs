using System;
using System.IO;
using System.Linq;
using System.Text;
using OmenCore.Hardware;
using Xunit;

namespace OmenCoreApp.Tests.Hardware
{
    /// <summary>
    /// Roadmap I.12: the supported-model table is generated from ModelCapabilityDatabase, so it can't drift.
    /// When this fails, regenerate it with OMENCORE_UPDATE_MODEL_TABLE=1 set and commit the result.
    /// </summary>
    public class SupportedModelsTableTests
    {
        private const string RelativePath = "docs/model-database/SUPPORTED_MODELS.md";

        internal static string BuildTable()
        {
            var sb = new StringBuilder();
            sb.Append("# Supported models\n\n");
            sb.Append("Generated from `src/OmenCore.Core/Hardware/ModelCapabilityDatabase.cs` by `SupportedModelsTableTests`. ");
            sb.Append("Do not edit by hand. Boards not listed still run on a family default; ");
            sb.Append("send a diagnostics export to get yours added.\n\n");
            sb.Append("\"Verified\" means an owner confirmed the entry on real hardware.\n\n");
            sb.Append("| Board | Model | Year | Fans | Fan curves | Keyboard | MUX | Verified |\n");
            sb.Append("|---|---|---|---|---|---|---|---|\n");

            foreach (var m in ModelCapabilityDatabase.GetAllModels()
                         .OrderBy(m => m.ProductId, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(m => m.ModelName, StringComparer.Ordinal))
            {
                var keyboard = !m.HasKeyboardBacklight ? "none"
                    : m.HasPerKeyRgb ? "per-key RGB"
                    : m.HasFourZoneRgb ? "zone RGB"
                    : "backlight";
                var name = m.ModelName.Replace("|", "\\|");
                if (m.RequiredCpuVendor is { } vendor)
                    name += $" ({vendor})";
                sb.Append($"| `{m.ProductId}` | {name} | {(m.ModelYear > 0 ? m.ModelYear.ToString() : "")} | {m.FanZoneCount} | " +
                          $"{(m.SupportsFanCurves ? "yes" : "no")} | {keyboard} | {(m.HasMuxSwitch ? "yes" : "no")} | " +
                          $"{(m.UserVerified ? "yes" : "")} |\n");
            }
            return sb.ToString();
        }

        [Fact]
        public void SupportedModelsTable_MatchesDatabase()
        {
            var root = FindRepoRoot();
            if (root == null)
                return; // running from a published test folder without the repo

            var path = Path.Combine(root, RelativePath);
            var expected = BuildTable();

            if (Environment.GetEnvironmentVariable("OMENCORE_UPDATE_MODEL_TABLE") == "1")
            {
                File.WriteAllText(path, expected);
                return;
            }

            Assert.True(File.Exists(path), $"{RelativePath} is missing. Run the tests with OMENCORE_UPDATE_MODEL_TABLE=1.");
            var actual = File.ReadAllText(path).Replace("\r\n", "\n");
            Assert.True(actual == expected,
                $"{RelativePath} is out of date with ModelCapabilityDatabase. Run the tests with OMENCORE_UPDATE_MODEL_TABLE=1 and commit it.");
        }

        private static string? FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "OmenCore.sln")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "docs", "model-database")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return null;
        }
    }
}
