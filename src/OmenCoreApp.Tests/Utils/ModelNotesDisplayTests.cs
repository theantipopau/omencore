using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using OmenCore.Hardware;
using OmenCore.Localization;
using OmenCore.Models;
using OmenCore.Services.Diagnostics;
using OmenCore.Utils;
using Xunit;

namespace OmenCoreApp.Tests.Utils
{
    /// <summary>
    /// The yellow Notes box on Diagnostics -> Model capabilities used to show the model database's
    /// English notes verbatim on the zh UI. The notes are now mapped at the display layer only:
    /// the database, logs and diagnostics export keep the canonical English text, the English UI
    /// keeps the same words, and the Chinese UI shows the translated notes for every profile -
    /// including the four legacy fallback notes handled by their existing keys.
    /// </summary>
    public class ModelNotesDisplayTests
    {
        private static IEnumerable<(string Source, string ProductId, string Notes)> AllDatabaseNotes()
        {
            var dbType = typeof(ModelCapabilityDatabase);
            var knownField = dbType.GetField("_knownModels", BindingFlags.NonPublic | BindingFlags.Static)!;
            foreach (DictionaryEntry entry in (IDictionary)knownField.GetValue(null)!)
            {
                var caps = (ModelCapabilities)entry.Value!;
                if (!string.IsNullOrWhiteSpace(caps.Notes))
                {
                    yield return ("known:" + entry.Key, caps.ProductId, caps.Notes!);
                }
            }

            foreach (var family in Enum.GetValues<OmenModelFamily>())
            {
                var caps = ModelCapabilityDatabase.GetCapabilitiesByFamily(family);
                if (!string.IsNullOrWhiteSpace(caps.Notes))
                {
                    yield return ("family:" + family, caps.ProductId, caps.Notes!);
                }
            }

            var listedField = dbType.GetField("_listedBoards", BindingFlags.NonPublic | BindingFlags.Static)!;
            foreach (var item in (IEnumerable)listedField.GetValue(null)!)
            {
                var id = (string)item.GetType().GetField("Item1")!.GetValue(item)!;
                var caps = ModelCapabilityDatabase.GetListedBoard(id);
                if (caps != null && !string.IsNullOrWhiteSpace(caps.Notes))
                {
                    yield return ("listed:" + id, caps.ProductId, caps.Notes!);
                }
            }

            var defaults = ModelCapabilityDatabase.DefaultCapabilities;
            if (!string.IsNullOrWhiteSpace(defaults.Notes))
            {
                yield return ("default", defaults.ProductId, defaults.Notes!);
            }
        }

        [Fact]
        public void EnglishMapping_KeepsEveryDatabaseNoteVerbatim()
        {
            WithCulture("en", () =>
            {
                foreach (var (source, productId, notes) in AllDatabaseNotes())
                {
                    // The 17CK2 note in the database contains a literal U+FFFD from an upstream
                    // encoding slip; the data and export keep it, the display catalog shows an em dash.
                    var expected = notes.Replace('\uFFFD', '—');
                    DisplayNames.ModelNotes(productId, notes).Should().Be(expected,
                        $"{source}: the English UI must keep the author's note verbatim");
                }
            });
        }

        [Fact]
        public void ChineseMapping_TranslatesEveryDatabaseNote()
        {
            WithCulture("zh", () =>
            {
                foreach (var (source, productId, notes) in AllDatabaseNotes())
                {
                    var localized = DisplayNames.ModelNotes(productId, notes);
                    localized.Should().NotBe(notes, $"{source}: the note must be localized on the zh UI");
                    Regex.IsMatch(localized, "[\u4e00-\u9fff]").Should().BeTrue(
                        $"{source}: the localized note must contain Chinese text");
                }
            });
        }

        [Fact]
        public void DatabaseNotes_AreNotChangedByTheDisplayMapping()
        {
            var defaults = ModelCapabilityDatabase.DefaultCapabilities;
            defaults.Notes.Should().Be(
                "Truly unrecognized model (no ProductId, name-pattern, or family match) - conservative defaults, most write-capable features hidden until this board is added to the database");

            var caps17 = ModelCapabilityDatabase.GetCapabilities("17CK2");
            caps17.Should().NotBeNull();
            caps17!.Notes.Should().Contain("\uFFFD",
                "the upstream data keeps its own character; only the display copy maps it to an em dash");
            WithCulture("en", () =>
            {
                DisplayNames.ModelNotes("17CK2", caps17.Notes).Should().Contain("series (2023) — WMI");
            });
        }

        [Fact]
        public void DiagnosticsExport_KeepsTheEnglishNote_UnderZhCulture()
        {
            string canonical8F1CNote = string.Empty;
            WithCulture("en", () => canonical8F1CNote = Strings.ModelNotes_8F1C);

            WithCulture("zh", () =>
            {
                var systemInfo = new SystemInfo
                {
                    Manufacturer = "HP",
                    Model = "HyperX OMEN Gaming Laptop 16-am2xxx",
                    ProductName = "8F1C",
                    SystemSku = "",
                    BiosVersion = "F.06"
                };
                var capabilities = new DeviceCapabilities
                {
                    ProductId = "8F1C",
                    ModelName = systemInfo.Model,
                    ModelFamily = OmenModelFamily.OMEN2024Plus,
                    IsKnownModel = true,
                    ModelConfig = new ModelCapabilities
                    {
                        ProductId = "8F1C",
                        ModelName = "OMEN 16-am2xxx (8F1C)",
                        Notes = canonical8F1CNote,
                        UserVerified = false
                    }
                };

                var summary = ModelIdentityResolutionService.Build(systemInfo, capabilities);

                summary.Notes.Should().Be(capabilities.ModelConfig!.Notes,
                    "the identity summary feeds the diagnostics export and stays canonical English");
                summary.TraceText.Should().Contain("Profile notes: Field logs 2026-11-27");
                DisplayNames.ModelNotes(capabilities.ModelConfig.ProductId, capabilities.ModelConfig.Notes)
                    .Should().Contain("现场日志 2026-11-27",
                        "only the displayed copy is localized");
            });
        }

        [Fact]
        public void UnknownNotes_PassThroughUnchanged()
        {
            WithCulture("zh", () =>
            {
                DisplayNames.ModelNotes("NEW1", "A brand new board note").Should().Be("A brand new board note");
                DisplayNames.ModelNotes(null, null).Should().BeEmpty();
                DisplayNames.ModelNotes("8F1C", " ").Should().Be(" ");
            });
        }

        [Fact]
        public void EveryModelNotesKey_IsFilledInAllFourCultures()
        {
            var properties = typeof(Strings)
                .GetProperties(BindingFlags.Public | BindingFlags.Static)
                .Where(p => p.Name.StartsWith("ModelNotes_", StringComparison.Ordinal))
                .ToList();
            properties.Should().HaveCount(85, "one localized key per distinct model note that is not a legacy key");

            foreach (var culture in new[] { "en", "zh", "ru", "tr" })
            {
                WithCulture(culture, () =>
                {
                    foreach (var property in properties)
                    {
                        var value = (string)property.GetValue(null)!;
                        value.Should().NotBeNullOrWhiteSpace($"{property.Name} in {culture}");
                        value.Should().NotBe(property.Name, $"{property.Name} must have a resx entry in {culture}");

                        if (culture == "en")
                        {
                            continue;
                        }

                        WithCulture("en", () =>
                        {
                            var english = (string)property.GetValue(null)!;
                            value.Should().NotBe(english, $"{property.Name} must be translated in {culture}, not the English fallback");
                        });
                        if (culture == "ru")
                        {
                            Regex.IsMatch(value, "[А-Яа-яЁё]").Should().BeTrue(
                                $"{property.Name} must be translated into Russian");
                        }
                    }
                });
            }

            WithCulture("zh", () =>
            {
                foreach (var property in properties)
                {
                    var value = (string)property.GetValue(null)!;
                    Regex.IsMatch(value, "[\u4e00-\u9fff]").Should().BeTrue(
                        $"{property.Name} must be translated in the zh catalog");
                    value.Should().EndWith("。", $"{property.Name} must end with a Chinese full stop");
                    value.Should().NotContain("冷静", $"{property.Name} must use the unified 静音 term");
                }
            });
        }

        [Fact]
        public void ModelNotes8F1C_KeepsTheTechnicalIdentifiers_AndUsesTheUnifiedModeNames()
        {
            string canonical8F1CNote = string.Empty;
            WithCulture("en", () => canonical8F1CNote = Strings.ModelNotes_8F1C);
            WithCulture("zh", () =>
            {
                var zh = DisplayNames.ModelNotes("8F1C", canonical8F1CNote);

                foreach (var token in new[]
                {
                    "WMI V1", "MaxFanLevel 55", "RPM", "ColorTable", "EC", "GPU Power Boost",
                    "BIOS F.06", "GetFanLevel", "ConfirmFanHandoffByLevelReadback", "EC[0x62]", "0x07",
                    "Direct EC writes", "WMI thermal-policy fallback"
                })
                {
                    zh.Should().Contain(token, $"the 8F1C note must keep the identifier {token}");
                }

                zh.Should().Contain("最大 -> 自动/静音", "mode names follow the UI glossary (最大 / 自动 / 静音)");
                zh.Should().NotContain("冷静", "R37 unified the Chinese Quiet term to 静音");
                zh.Should().EndWith("。");
            });
        }

        [Fact]
        public void UnverifiedBadge_ChineseCopy_DoesNotCallFieldLogProfilesInferred()
        {
            WithCulture("zh", () =>
            {
                Strings.DiagnosticsView_InferredNotYetVerified.Should().Be("⚠️ 尚未经用户验证",
                    "the flag means the profile is not user-verified; profiles built from field logs are not 'inferred'");
            });
            WithCulture("en", () =>
            {
                Strings.DiagnosticsView_InferredNotYetVerified.Should().Be("⚠ Inferred, not yet verified",
                    "upstream English wording is left unchanged");
            });
        }

        private static void WithCulture(string name, Action body)
        {
            var original = CultureInfo.CurrentUICulture;
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
            try
            {
                body();
            }
            finally
            {
                CultureInfo.CurrentUICulture = original;
            }
        }
    }
}
