using System.Globalization;
using System.Linq;
using FluentAssertions;
using OmenCore.Models;
using OmenCore.Utils;
using OmenCore.ViewModels;
using Xunit;

namespace OmenCoreApp.Tests.Utils
{
    /// <summary>
    /// R48 regression tests for the two schedule modules.
    ///
    /// 1) <see cref="ScheduleRuleCompat"/>: upstream bound the schedule dropdowns with
    ///    SelectedValue against inline ComboBoxItem content and a hardcoded option list that
    ///    named presets no config carries ("Silent"/"Gaming"/"Extreme"), so a saved choice could
    ///    not be resolved and the row fell back to the default mode after a restart. The
    ///    dropdowns are now data-driven; this compat layer maps the old labels (zh/ru/tr
    ///    included) onto the names that exist in config, and these tests pin that every
    ///    normalized value is a real preset/mode name.
    /// 2) Default rule names: the stock name shown in the editor is localized, while the value
    ///    persisted into config.json stays canonical English ("New automation rule" / "New Rule").
    /// </summary>
    public class R48ScheduleRuleTests : IDisposable
    {
        private readonly CultureInfo _originalUICulture = CultureInfo.CurrentUICulture;

        public R48ScheduleRuleTests()
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh");
        }

        public void Dispose()
        {
            CultureInfo.CurrentUICulture = _originalUICulture;
        }

        [Theory]
        [InlineData("静音", "Quiet")]
        [InlineData("自动", "Auto")]
        [InlineData("游戏", "Performance")]
        [InlineData("极致", "Max")]
        [InlineData("最大", "Max")]
        [InlineData("平衡", "Balanced")]
        [InlineData("狂暴", "Performance")]
        [InlineData("Тихий", "Quiet")]
        [InlineData("Авто", "Auto")]
        [InlineData("Экстремальный", "Max")]
        [InlineData("Sessiz", "Quiet")]
        [InlineData("Otomatik", "Auto")]
        [InlineData("Uç", "Max")]
        [InlineData("silent", "Quiet")]        // legacy en label; config never holds "Silent"
        [InlineData("SILENT", "Quiet")]
        public void LegacyFanPresetDisplayNames_NormalizeToCanonicalKeys(string stored, string expected)
        {
            var rule = new ScheduleRule { FanPreset = stored };

            ScheduleRuleCompat.NormalizeLegacyDisplayValues(rule);

            rule.FanPreset.Should().Be(expected);
        }

        [Theory]
        [InlineData("平衡", "Balanced")]
        [InlineData("狂暴", "Performance")]
        [InlineData("静音", "Quiet")]
        [InlineData("极速", "Turbo")]
        [InlineData("Сбалансированный", "Balanced")]
        [InlineData("Производительность", "Performance")]
        [InlineData("Тихий", "Quiet")]
        [InlineData("Dengeli", "Balanced")]
        [InlineData("Performans", "Performance")]
        [InlineData("Sessiz", "Quiet")]
        [InlineData("balanced", "Balanced")]     // legacy en casing
        [InlineData("silent", "Quiet")]         // intermediate-build value
        public void LegacyPerformanceModeDisplayNames_NormalizeToCanonicalKeys(string stored, string expected)
        {
            var rule = new ScheduleRule { PerformanceMode = stored };

            ScheduleRuleCompat.NormalizeLegacyDisplayValues(rule);

            rule.PerformanceMode.Should().Be(expected);
        }

        [Fact]
        public void EmptyNoChangeState_IsNeverTouched()
        {
            var rule = new ScheduleRule { FanPreset = "", PerformanceMode = "" };

            ScheduleRuleCompat.NormalizeLegacyDisplayValues(rule);

            rule.FanPreset.Should().BeEmpty();
            rule.PerformanceMode.Should().BeEmpty();
        }

        [Fact]
        public void CanonicalKeysAndUnknownValues_PassThroughUnchanged()
        {
            var canonical = new ScheduleRule { FanPreset = "Quiet", PerformanceMode = "Turbo" };
            ScheduleRuleCompat.NormalizeLegacyDisplayValues(canonical);
            canonical.FanPreset.Should().Be("Quiet");
            canonical.PerformanceMode.Should().Be("Turbo");

            // A future upstream key must not be rewritten by an older alias table.
            var future = new ScheduleRule { FanPreset = "Whisper", PerformanceMode = "Eco" };
            ScheduleRuleCompat.NormalizeLegacyDisplayValues(future);
            future.FanPreset.Should().Be("Whisper");
            future.PerformanceMode.Should().Be("Eco");
        }

        [Fact]
        public void SavedMode_FromRule_ResolvesBackToItself_AfterRestart()
        {
            // The startup path resolves LastPerformanceModeName by exact (case-insensitive) name.
            // Every mode name a rule can now write must resolve back to itself; this is the
            // deterministic half of the "save -> restart" chain.
            var defaults = OmenCore.Services.DefaultConfiguration.Create();
            foreach (var mode in defaults.PerformanceModes)
            {
                var resolved = MainViewModel.ResolveInitialPerformanceModeForDisplay(defaults.PerformanceModes, mode.Name);
                resolved.Should().NotBeNull();
                resolved!.Name.Should().Be(mode.Name);
            }
        }

        [Fact]
        public void LegacySilentMode_WouldHaveFallenBackToBalanced()
        {
            // Documents the defect zhichu found: "Silent" is not a mode name, so the resolver
            // silently fell back to Balanced. The compat table now maps it to Quiet, and this
            // test keeps the reason visible if resolution semantics ever change.
            var defaults = OmenCore.Services.DefaultConfiguration.Create();

            MainViewModel.ResolveInitialPerformanceModeForDisplay(defaults.PerformanceModes, "Silent")!.Name
                .Should().Be("Balanced");

            var legacy = new ScheduleRule { PerformanceMode = "Silent" };
            ScheduleRuleCompat.NormalizeLegacyDisplayValues(legacy);
            MainViewModel.ResolveInitialPerformanceModeForDisplay(defaults.PerformanceModes, legacy.PerformanceMode)!.Name
                .Should().Be("Quiet");
        }

        [Fact]
        public void NormalizedValues_ExistInTheShippedPresetLists()
        {
            // Read the real shipped configuration instead of a hardcoded copy, and assert every
            // legacy label resolves to a name that is actually there. This is what fails if an
            // alias maps to a non-existent preset (the "Silent" regression zhichu found).
            var defaults = OmenCore.Services.DefaultConfiguration.Create();
            var fanNames = defaults.FanPresets.Select(p => p.Name).ToList();
            var modeNames = defaults.PerformanceModes.Select(m => m.Name).ToList();

            string[] fanLegacy =
            {
                "静音", "平衡", "狂暴", "最大", "极致", "游戏",
                "Тихий", "Максимум", "Экстремальный", "Sessiz", "Maksimum", "Aşırı", "silent", "SILENT",
            };
            foreach (var value in fanLegacy)
            {
                var rule = new ScheduleRule { FanPreset = value };
                ScheduleRuleCompat.NormalizeLegacyDisplayValues(rule);

                if (rule.FanPreset.Length == 0 || rule.FanPreset == "Auto")
                {
                    continue; // "no change", or the runtime built-in Auto preset (not in config)
                }

                fanNames.Should().Contain(rule.FanPreset,
                    $"fan preset '{value}' must normalize to a configured preset name");
            }

            string[] modeLegacy =
            {
                "静音", "平衡", "狂暴", "极速",
                "Тихий", "Производительность", "Sessiz", "Performans", "silent",
            };
            foreach (var value in modeLegacy)
            {
                var rule = new ScheduleRule { PerformanceMode = value };
                ScheduleRuleCompat.NormalizeLegacyDisplayValues(rule);

                if (rule.PerformanceMode.Length == 0)
                {
                    continue;
                }

                modeNames.Should().Contain(rule.PerformanceMode,
                    $"performance mode '{value}' must normalize to a configured mode name");
            }
        }

        [Fact]
        public void DefaultScheduleRuleName_ShowsChineseButPersistsCanonicalEnglish()
        {
            DisplayNames.DefaultRuleName("New Rule", "ScheduleRule").Should().Be("新建定时方案");
            DisplayNames.DefaultRuleNameToCanonical("新建定时方案", "ScheduleRule").Should().Be("New Rule");

            // Untouched data stays canonical: the model default is still upstream English.
            new ScheduleRule().RuleName.Should().Be("New Rule");
        }

        [Fact]
        public void DefaultAutomationRuleName_ShowsChineseButPersistsCanonicalEnglish()
        {
            DisplayNames.DefaultRuleName("New automation rule", "AutomationRule").Should().Be("新建自动化规则");
            DisplayNames.DefaultRuleNameToCanonical("新建自动化规则", "AutomationRule").Should().Be("New automation rule");

            new SettingsViewModel.AutomationRuleEditorItem().Name.Should().Be("New automation rule");
        }

        [Fact]
        public void UserTypedRuleNames_PassThroughBothWays()
        {
            DisplayNames.DefaultRuleName("夜间静音", "ScheduleRule").Should().Be("夜间静音");
            DisplayNames.DefaultRuleNameToCanonical("夜间静音", "ScheduleRule").Should().Be("夜间静音");
        }

        [Fact]
        public void DefaultRuleName_WithoutKind_IsIdentity()
        {
            DisplayNames.DefaultRuleName("New Rule", null).Should().Be("New Rule");
            DisplayNames.DefaultRuleNameToCanonical("New Rule", null).Should().Be("New Rule");
        }

        [Fact]
        public void IsRuleValid_IsCanonicalBoolean_NotLocalizedText()
        {
            var item = new SettingsViewModel.AutomationRuleEditorItem();

            // A fresh rule has no action yet, so it must be invalid under zh as well; the old
            // XAML trigger compared the localized message against English "Ready" and never
            // matched, leaving valid rules painted as errors.
            item.IsRuleValid.Should().BeFalse();
            item.ValidationMessage.Should().Be("至少需要设置一个动作。");

            item.FanPreset = "Auto";

            item.IsRuleValid.Should().BeTrue();
            item.ValidationMessage.Should().Be("就绪");
        }

        [Fact]
        public void UnderEnglishCulture_DefaultNamesAreCanonical()
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");

            DisplayNames.DefaultRuleName("New Rule", "ScheduleRule").Should().Be("New Rule");
            DisplayNames.DefaultRuleNameToCanonical("New Rule", "ScheduleRule").Should().Be("New Rule");
        }
    }
}
