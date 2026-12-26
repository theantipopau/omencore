using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OmenCore.Services;

namespace OmenCore.Utils
{
    /// <summary>
    /// GitHub #300: Windows listed a font whose file could not be opened. Every layout pass then threw a
    /// FileNotFoundException from GlyphTypeface, and the general handler treats an exception as fatal. A text
    /// element that uses such a font is switched to one that works, and the log names the font.
    /// </summary>
    internal static class FontRecovery
    {
        private static readonly string[] SafeFamilies = { "Segoe UI", "Arial", "Tahoma", "Verdana" };
        private const int MaxRecoveries = 50;
        private static int _recoveries;

        internal static bool IsFontFailure(Exception ex, string? stackTrace) =>
            ex is IOException or UnauthorizedAccessException &&
            stackTrace?.Contains("System.Windows.Media.GlyphTypeface", StringComparison.Ordinal) == true;

        /// <summary>False when this is not a font failure or nothing can be done; the caller then treats it as fatal.</summary>
        internal static bool TryRecover(Exception ex, LoggingService log)
        {
            if (!IsFontFailure(ex, ex.StackTrace) || Application.Current is not { } app || ++_recoveries > MaxRecoveries) return false;

            var safe = SafeFamilies.Select(name => new FontFamily(name)).FirstOrDefault(family =>
                new[] { FontWeights.Normal, FontWeights.SemiBold, FontWeights.Bold }
                    .All(w => Renders(new Typeface(family, FontStyles.Normal, w, FontStretches.Normal), "Ag0")));
            if (safe == null) return false;

            if (_recoveries == 1)
            {
                log.Error($"A Windows font file could not be opened; switching the affected text to {safe.Source}. {ex.Message}");
            }

            var replaced = app.Windows.Cast<Window>().Sum(w => ReplaceBroken(w, safe, Renders, log));
            log.Warn($"Font recovery {_recoveries}: {replaced} text elements switched to {safe.Source}");
            return true;
        }

        internal static int ReplaceBroken(DependencyObject root, FontFamily safe, Func<Typeface, string, bool> renders, LoggingService? log = null)
        {
            var replaced = 0;
            var (typeface, text) = root switch
            {
                TextBlock t => (new Typeface(t.FontFamily, t.FontStyle, t.FontWeight, t.FontStretch), t.Text),
                Control c => (new Typeface(c.FontFamily, c.FontStyle, c.FontWeight, c.FontStretch), string.Empty),
                _ => (null, string.Empty)
            };

            if (typeface != null && !renders(typeface, "Ag0" + text))
            {
                log?.Warn($"Font cannot be used: {typeface.FontFamily.Source}, weight {typeface.Weight}, style {typeface.Style}");
                if (root is TextBlock block) block.FontFamily = safe;
                else ((Control)root).FontFamily = safe;
                replaced++;
            }

            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                replaced += ReplaceBroken(VisualTreeHelper.GetChild(root, i), safe, renders, log);
            }
            return replaced;
        }

        /// <summary>Measures text, which is the path that failed.</summary>
        internal static bool Renders(Typeface typeface, string text)
        {
            try
            {
                _ = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 12, Brushes.Black, 1.0).Width;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
