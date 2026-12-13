using System;
using System.Collections.Generic;
using System.Linq;

namespace OmenCore.Services.KeyboardLighting
{
    /// <summary>
    /// Model-specific keyboard configuration.
    /// </summary>
    public class KeyboardModelConfig
    {
        /// <summary>HP Product ID (e.g., "8A14", "8BAD", "8CD1").</summary>
        public string ProductId { get; set; } = "";
        
        /// <summary>Human-readable model name.</summary>
        public string ModelName { get; set; } = "";
        
        /// <summary>Keyboard type classification.</summary>
        public KeyboardType KeyboardType { get; set; } = KeyboardType.Unknown;
        
        /// <summary>Preferred backend method for this model.</summary>
        public KeyboardMethod PreferredMethod { get; set; } = KeyboardMethod.Unknown;
        
        /// <summary>Fallback methods to try if preferred fails.</summary>
        public KeyboardMethod[] FallbackMethods { get; set; } = Array.Empty<KeyboardMethod>();
        
        /// <summary>EC registers for zone colors (if using EcDirect).</summary>
        public byte[]? EcColorRegisters { get; set; }
        
        /// <summary>EC register for brightness control.</summary>
        public byte? EcBrightnessRegister { get; set; }
        
        /// <summary>One-zone boards whose probe showed the colour belongs at offsets 1 to 3 (8BD4, #212). Default keeps the four-zone payload.</summary>
        public bool OneZoneColourAfterCount { get; set; }

        /// <summary>Four-zone boards whose probe showed the colours belong directly after the count byte, offsets 1 to 12 (8BCD, #244). Default keeps the padded payload.</summary>
        public bool FourZoneColourAfterCount { get; set; }

        /// <summary>Boards where the EC keyboard registers are known to be wrong: EC writes are refused even with the experimental setting on (8C9C, #283).</summary>
        public bool EcKeyboardWritesBlocked { get; set; }

        /// <summary>Whether backlight toggle is required before color changes.</summary>
        public bool RequiresBacklightToggle { get; set; }
        
        /// <summary>Notes about this model's quirks.</summary>
        public string? Notes { get; set; }
        
        /// <summary>
        /// Model name pattern used to disambiguate when multiple models share the same product ID.
        /// If set, the lookup will prefer this entry when the WMI model name contains this substring.
        /// </summary>
        public string? ModelNamePattern { get; set; }
        
        /// <summary>Verified by users (false = theoretical/untested).</summary>
        public bool UserVerified { get; set; }
        
        /// <summary>Model year (approximate).</summary>
        public int ModelYear { get; set; }
    }

    /// <summary>
    /// Database of known HP OMEN keyboard models and their configurations.
    /// This is built from reverse engineering and user reports.
    /// </summary>
    public static class KeyboardModelDatabase
    {
        private static readonly Dictionary<string, KeyboardModelConfig> _knownModels = new(StringComparer.OrdinalIgnoreCase);
        
            /// <summary>
            /// Product IDs known to be shared across different model families.
            /// When a product ID is in this set, model-name disambiguation is attempted before
            /// returning the product-ID-matched config.
            /// </summary>
            private static readonly HashSet<string> _ambiguousProductIds = new(StringComparer.OrdinalIgnoreCase)
            {
                // 8BB1 is used by both OMEN 17 (2021) Intel and Victus 15-fa1xxx (2022)
                "8BB1",
            };
        
        static KeyboardModelDatabase()
        {
            InitializeDatabase();
        }
        
        private static void InitializeDatabase()
        {
            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN 15 Series (15.6" laptops)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            // OMEN 15 (2020) - Intel/AMD, 4-zone RGB
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A14",
                ModelName = "OMEN 15 (2020) Intel",
                KeyboardType = KeyboardType.FourZoneTkl,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                EcColorRegisters = new byte[] { 0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xBB, 0xBC },
                EcBrightnessRegister = 0xBD,
                ModelYear = 2020,
                Notes = "Standard 128-byte ColorTable format"
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A15",
                ModelName = "OMEN 15 (2020) AMD",
                KeyboardType = KeyboardType.FourZoneTkl,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                EcColorRegisters = new byte[] { 0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xBB, 0xBC },
                EcBrightnessRegister = 0xBD,
                ModelYear = 2020
            });

            // Discord report (2026-05-23): OMEN 15-dc1077tx / ProductId 8574.
            // WMI brightness controls respond, but RGB zone writes do not take effect on the
            // reported BIOS. Keep this as backlight-only until exact zone protocol is verified.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8574",
                ModelName = "OMEN 15-dc1xxx (2019)",
                ModelNamePattern = "15-dc1",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2019,
                UserVerified = false,
                Notes = "Discord field report - OMEN 15-dc1077tx / ProductId 8574. RGB zone writes failed on BIOS F.29; use conservative backlight-only profile pending protocol verification."
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8600",
                ModelName = "OMEN 15-dh0xxx (2019)",
                ModelNamePattern = "15-dh0",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2019,
                UserVerified = false,
                Notes = "Discord wafflist 2026-06-15 - OMEN by HP Laptop 15-dh0xxx / ProductId 8600. Conservative backlight-only keyboard identity added to avoid Unknown keyboard fallback; RGB zone capability not asserted until field validation."
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8787",
                ModelName = "OMEN 15-en0038ur (2020) AMD",
                ModelNamePattern = "15-en",
                KeyboardType = KeyboardType.FourZoneTkl,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                EcColorRegisters = new byte[] { 0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xBB, 0xBC },
                EcBrightnessRegister = 0xBD,
                ModelYear = 2020,
                UserVerified = false,
                Notes = "GitHub #120 - 4-zone WMI BIOS ColorTable works; RPM/fan diagnostics pending verification"
            });

            // GitHub #230: HyperX OMEN 16-ap1xxx, firmware topology FourZoneWithNumpad (0x01); the WMI colour table write read back
            // as verified in the export, a visible change has not been reported yet.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8F21",
                ModelName = "HyperX OMEN 16-ap1xxx",
                ModelNamePattern = "16-ap1",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023 },
                ModelYear = 2025,
                UserVerified = false,
                Notes = "GitHub #230: firmware topology FourZoneWithNumpad (0x01); WMI ColorTable write read back as verified, visible colour change not yet reported."
            });

            // GitHub #228: OMEN 15-en1xxx, firmware topology FourZoneWithoutNumpad. Same colour-table path as 8787; the reporter
            // confirmed on 4.5.0 (2026-10-24) that the keys visibly change colour and the WMI write read back as verified.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "88D1",
                ModelName = "OMEN 15-en1xxx (2021) AMD",
                ModelNamePattern = "15-en1",
                KeyboardType = KeyboardType.FourZoneTkl,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2021,
                UserVerified = true,
                Notes = "GitHub #228: firmware topology FourZoneWithoutNumpad (0x02); WMI ColorTable write read back as verified and the reporter confirmed the keyboard colours visibly changed (4.5.0, 2026-10-24)."
            });

            // GitHub #229 (88ED, Victus 16-e0xxx): firmware topology Normal (0x00) = backlight only. Exact row so it stops
            // matching 88EC by model name at Low confidence.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "88ED",
                ModelName = "HP Victus 16-e0xxx",
                ModelNamePattern = "16-e0",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2022,
                UserVerified = false,
                Notes = "GitHub #229: firmware keyboard topology Normal (0x00), backlight only; colour control is correctly not offered."
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "878C",
                ModelName = "OMEN 15-ek0xxx (2020) Intel",
                ModelNamePattern = "15-ek0",
                KeyboardType = KeyboardType.FourZoneTkl,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                EcColorRegisters = new byte[] { 0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xBB, 0xBC },
                EcBrightnessRegister = 0xBD,
                ModelYear = 2020,
                UserVerified = false,
                Notes = "Discord Sky 2026-06-12 - ProductId 878C / OMEN Laptop 15-ek0xxx. Conservative 2020 OMEN 15 ColorTable keyboard profile pending RGB zone validation."
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BAD",
                ModelName = "OMEN 15/17 (2021-2023) Intel",
                KeyboardType = KeyboardType.FourZoneTkl,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                EcColorRegisters = new byte[] { 0xB1, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xBB, 0xBC },
                EcBrightnessRegister = 0xBD,
                ModelYear = 2021
            });
            
            // Victus 15-fb3xxx (2025 AMD) - board 8DD0. Contributed via PR #210 (ujjawalkaushik1110):
            // diagnostics on this exact machine show a physical keyboard backlight but no
            // colour-addressable or per-key RGB hardware. Backlight-only until a colour surface is observed.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8DD0",
                ModelName = "HP Victus 15-fb3xxx (2025) backlight",
                ModelNamePattern = "15-fb3",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2025,
                UserVerified = false,
                Notes = "PR #210 diagnostics 2026-09-24: physical keyboard backlight detected; no colour-addressable/per-key RGB hardware detected."
            });

            // OMEN 17-ck0xxx (2021 Intel) — GitHub #215: firmware topology FourZoneWithoutNumpad,
            // ColorTable backend initialized, reporter confirms per-zone colour works.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "88F7",
                ModelName = "OMEN 17-ck0xxx (2021) Intel",
                ModelNamePattern = "17-ck0",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2021,
                UserVerified = false,
                Notes = "GitHub #215 - ProductId 88F7 / 17-ck0323nw. ColorTable per-zone RGB confirmed working by reporter on 4.4.0."
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BAE",
                ModelName = "OMEN 15 (2021) AMD",
                KeyboardType = KeyboardType.FourZoneTkl,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2021
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN 16 Series (16.1" laptops)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BAF",
                ModelName = "OMEN 16 (2021) Intel",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2021
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BB0",
                ModelName = "OMEN 16 (2021) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2021
            });
            
            // OMEN 16 (2022)
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8CD0",
                ModelName = "OMEN 16 (2022) Intel",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2022
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8CD1",
                ModelName = "OMEN 16 (2022) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2022,
                Notes = "Confirmed working by user reports"
            });

            // OMEN 16 (2022) - n0xxx series
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A44",
                ModelName = "OMEN 16-n0xxx (2022) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2022,
                UserVerified = false,
                Notes = "GitHub #112 — inferred from adjacent OMEN 16 generations; verify on real hardware"
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A43",
                ModelName = "OMEN 16-n0xxx (2022) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2022,
                UserVerified = false,
                Notes = "GitHub #121 - Hades 8A43 exact ProductId mapping to avoid Unknown keyboard fallback. HP serial lookup reports OMEN Gaming Laptop 16-n0002ni / 6G103EA."
            });

            // OMEN 16 (2022) - k0xxx series (Intel Alder Lake, Board 8A4D)
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A4D",
                ModelName = "OMEN 16-k0xxx (2022) Intel",
                ModelNamePattern = "16-k0",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2022,
                UserVerified = true,
                Notes = "OMEN by HP Gaming Laptop 16-k0xxx (8A4D) Intel Alder Lake. 4-zone keyboard backlight via ColorTable2020 / WMI."
            });
            
            // OMEN 16 (2023) - May use new interface
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8E67",
                ModelName = "OMEN 16 (2023) Intel",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.NewWmi2023,
                FallbackMethods = new[] { KeyboardMethod.ColorTable2020, KeyboardMethod.EcDirect },
                ModelYear = 2023,
                Notes = "May require new WMI interface - needs testing"
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8E68",
                ModelName = "OMEN 16 (2023) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.NewWmi2023,
                FallbackMethods = new[] { KeyboardMethod.ColorTable2020, KeyboardMethod.EcDirect },
                ModelYear = 2023
            });
            
            // OMEN 16 (2024) - xd0xxx series
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BCD",
                ModelName = "OMEN 16-xd0xxx (2024) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2024,
                FourZoneColourAfterCount = true,
                Notes = "Ryzen 7 7840HS - user reported AC detection issues. #244 (board 8BCD, BIOS F.32): the padded four-zone write reads back black; in the RGB payload probe only the no-pad four-zone steps (6 and 7) changed every zone, so those colours go directly after the count byte. Implemented, pending confirmation."
            });

            // OMEN 16-wd0xxx (2023 Intel) — ProductId 8BA9. Discord GHOST 2026-09-02 bundle: the
            // firmware's own topology probe reported FourZoneWithoutNumpad, and the V2 service
            // initialized WMI BIOS ColorTable (GitHub #199 export). Had no entry, so it resolved
            // as "Keyboard: Unknown". Same interface as the wf1 siblings (8C76). Colour change
            // itself not yet confirmed - Discord 2026-09-27 reports lighting still not working.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BA9",
                ModelName = "OMEN 16-wd0xxx (2023) Intel",
                ModelNamePattern = "16-wd0",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2023,
                UserVerified = false,
                Notes = "Discord GHOST / GitHub #199 - ProductId 8BA9, i7-13620H + RTX 4060. Firmware topology FourZoneWithoutNumpad; ColorTable backend initializes. Colour change unconfirmed (Discord 2026-09-27: still not working)."
            });

            // OMEN 16-WF1015ns / 9U8J3EA (2024 Intel) — ProductId 8C76
            // Discord field report + logs (2026-05-04): 4-zone keyboard, ColorTable read/write
            // works on BIOS F.19. Exact entry removes Unknown-keyboard fallback in diagnostics.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8C76",
                ModelName = "OMEN 16-wf1xxx (2024) Intel",
                ModelNamePattern = "16-wf1",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2024,
                UserVerified = false,
                Notes = "Discord HUrON / HP OMEN 16-WF1015ns 9U8J3EA — ProductId 8C76, 4-zone ColorTable keyboard on BIOS F.19."
            });

            // OMEN 16-wf1xxx A0EH4PA (2024 Intel, i7-14700HX + RTX 4060) — ProductId 8C77, GitHub #289.
            // The owner reports a white, single-colour backlight (off / low / high on the lighting key)
            // and the firmware answers topology Normal (0x00). It was matched to the four-zone 8C76 by
            // model name before. Colour is only hidden when the firmware also answers Normal, so an
            // 8C77 unit with an RGB keyboard keeps its colour path. No ModelNamePattern: the name is
            // shared with 8C76, which has a four-zone keyboard.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8C77",
                ModelName = "OMEN 16-wf1xxx (2024) Intel backlight",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2024,
                UserVerified = false,
                Notes = "GitHub #289: owner reports a white single-colour backlight with off/low/high; firmware keyboard topology Normal (0x00) on BIOS F.20."
            });

            // OMEN 16 (2024) - am0xxx series
            // GitHub Issue #111: no keyboard match for 8D2F / OMEN Gaming Laptop 16-am0xxx
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8D2F",
                ModelName = "OMEN 16-am0xxx (8D2F)",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2024,
                UserVerified = true,
                Notes = "GitHub #111 / Discord 2026-05-21 - OMEN Gaming Laptop 16-am0xxx, ProductId 8D2F. Keyboard config mirrors xd0/ap0 sibling generation and is now confirmed by exact ProductId."
            });

            // OMEN 16-am0xxx (2025 Intel Core Ultra + RTX 50-series) - ProductId pending
            AddModel(new KeyboardModelConfig
            {
                ProductId = "am0xxx_intel_2025_unverified",
                ModelName = "OMEN 16-am0xxx (2025) Intel Core Ultra",
                ModelNamePattern = "16-am0",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2025,
                UserVerified = false,
                Notes = "GitHub #124 - OMEN 16-am0168ng / 16-am0xxx Intel Core Ultra 7-255H + RTX 5070. ProductId pending; 4-zone keyboard profile inferred from adjacent OMEN 16 generation."
            });

            // OMEN 16 (2025) - ap0xxx series (AMD Ryzen AI + RTX 50-series)
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8D24",
                ModelName = "OMEN 16-ap0xxx (2025) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2025,
                Notes = "Ryzen AI 9 365 + RTX 5060 - V1 WMI keyboard interface"
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8E35",
                ModelName = "OMEN 16-ap0xxx (2025) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2025,
                Notes = "Community reports - ProductId 8E35, including Ryzen AI 9 365 + RTX 5060 and Ryzen 9 8940HX + RTX 5060 (system SKU BP1Q1UA#ABA; system product identifying number 1H85430PWY) - V1 WMI keyboard interface"
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8D26",
                ModelName = "OMEN 16-ap0xxx (2025) AMD",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.EcDirect },
                ModelYear = 2025,
                Notes = "GitHub #188 - ProductId 8D26 / SKU 5CD5399MYY, Ryzen AI 7 350 + RTX 5070 - same V1 WMI keyboard interface as 8D24"
            });

            // OMEN Transcend 14 (2024) - fb1xxx series
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8E41",
                ModelName = "OMEN Transcend 14-fb1xxx (2024)",
                KeyboardType = KeyboardType.PerKeyRgb,
                PreferredMethod = KeyboardMethod.NewWmi2023,
                FallbackMethods = new[] { KeyboardMethod.ColorTable2020, KeyboardMethod.EcDirect },
                ModelYear = 2024,
                UserVerified = false,
                Notes = "GitHub #99 / Discord Linux reports — Transcend 14-fb1xxx; prefer newer WMI path"
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN 17 Series (17.3" laptops)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN 17 Series (17.3" laptops)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A22",
                ModelName = "OMEN 17 (2020) Intel",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2020
            });
            
            // OMEN 17 (2021) Intel — product ID 8BB1 is also shared with Victus 15-fa1xxx.
            // The Victus entry (8BB1-VICTUS15) is resolved first via ModelNamePattern matching.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BB1",
                ModelName = "OMEN 17 (2021) Intel",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2021
            });
            
            // Victus 15-fa1xxx shares product ID 8BB1 with OMEN 17 (2021) Intel.
            // Stored under a virtual key; resolved by model-name pattern during ambiguous lookup.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BB1-VICTUS15",
                ModelName = "HP Victus 15-fa1xxx (2022)",
                ModelNamePattern = "fa1",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2022,
                UserVerified = false,
                Notes = "Victus 15-fa1xxx — single-color backlight; 8BB1 product ID shared with OMEN 17 (2021)"
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8CD2",
                ModelName = "OMEN 17 (2022) Intel",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2022
            });
            
            // OMEN 17 (ck2xxx) - 2024 models
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8E69",
                ModelName = "OMEN 17-ck2xxx (2024)",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.NewWmi2023,
                FallbackMethods = new[] { KeyboardMethod.ColorTable2020, KeyboardMethod.EcDirect },
                ModelYear = 2024,
                Notes = "Intel Core Ultra 9 275HX - user reported undervolt locked"
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN Max 16 (Premium 2025 model)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "OMENMAX16",
                ModelName = "OMEN Max 16 (2025)",
                ModelNamePattern = "max 16",
                KeyboardType = KeyboardType.PerKeyRgb,
                PreferredMethod = KeyboardMethod.HidPerKey,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023 },
                ModelYear = 2025,
                Notes = "Per-key RGB, RTX 50-series, Intel Core Ultra 9 275HX"
            });

            // OMEN MAX 16 (2025) - ah0xxx Intel / RTX 50-series.
            // Field log 2026-05-24: ProductId 8D41, WMI model "OMEN MAX Gaming Laptop 16t-ah000".
            // Use the per-key-capable MAX profile, with WMI zone fallback until HID per-key control is verified.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8D41",
                ModelName = "OMEN MAX 16-ah0xxx (2025) Intel",
                ModelNamePattern = "16t-ah0",
                KeyboardType = KeyboardType.PerKeyRgb,
                PreferredMethod = KeyboardMethod.HidPerKey,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.ColorTable2020 },
                ModelYear = 2025,
                UserVerified = false,
                Notes = "Discord field log 2026-05-24 - OMEN MAX Gaming Laptop 16t-ah000 / ProductId 8D41. " +
                    "HidPerKeyBackend (VID 0x03F0) is now active for this model; USB PID 0x054E is probable but requires " +
                    "field confirmation from a live device log. If the per-key backend fails probe, WMI ColorTable " +
                    "fallback applies zone colors to the light bar. Check startup log for '[HidPerKey] PID 0x????' " +
                    "entries to identify the actual keyboard USB PID on this hardware."
            });

            // OMEN MAX 16 (2025) - ak0xxx family (GitHub #117)
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8D87",
                ModelName = "OMEN MAX 16-ak0xxx (2025) AMD",
                ModelNamePattern = "16-ak0",
                KeyboardType = KeyboardType.PerKeyRgb,
                PreferredMethod = KeyboardMethod.HidPerKey,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.ColorTable2020 },
                ModelYear = 2025,
                UserVerified = true,
                Notes = "GitHub #117 — OMEN MAX Gaming Laptop 16-ak0xxx (Product ID 8D87), BIOS F.07 / EC 40.38. " +
                    "Owner-verified on hardware. The keyboard is Darfon 0D62:54BF, NOT a 0x03F0 device — the earlier " +
                    "guess of USB PID 0x054F does not exist on this machine, and HidPerKeyBackend's command set is a " +
                    "different keyboard's. DojoPerKeyBackend serves it over two interfaces: mi_04 (HID LampArray) for " +
                    "static per-key colour, 120 addressable lamps; mi_03 (vendor HID) for the device's own effect " +
                    "engine, all twelve animations confirmed by eye. Neither needs administrator. " +
                    "The old 'light bar responds but keyboard body does not' report is explained: the four-zone WMI " +
                    "commands reach this chassis's light bar, which is a separate device, so they always looked like " +
                    "successful keyboard writes. Keyboard brightness is LampArray intensity only — the MCU refuses its " +
                    "own brightness command (0x0C) at every value, and no effect consumes the brightness field, so a " +
                    "running device effect cannot be dimmed."
            });

            // OMEN MAX 16z-ak000 (Discord 2026-11-24, 5.0.2 log). The configure-to-order AMD build of the 8D87 chassis: same
            // "ak0" series and BIOS F.07, and hp-wmi lists 8DD5 beside 8D87. The "z" in the WMI name ("16z-ak000") kept it from
            // matching 8D87's "16-ak0" pattern, so it fell to the default zone keyboard, whose commands reach the light bar. The
            // owner says OGH drives the keyboard per key. Routed to the per-key backends as an unverified guess; each declines
            // cleanly if its keyboard is absent and the WMI fallbacks still apply.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8DD5",
                ModelName = "OMEN MAX 16z-ak000 (2025) AMD",
                ModelNamePattern = "16z-ak0",
                KeyboardType = KeyboardType.PerKeyRgb,
                PreferredMethod = KeyboardMethod.HidPerKey,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.ColorTable2020 },
                ModelYear = 2025,
                UserVerified = false,
                Notes = "Discord 2026-11-24 - OMEN MAX 16z-ak000, BIOS F.07, firmware topology FourZoneWithNumpad (0x01, as on " +
                    "8D87, where those commands reach the light bar). Expected to carry 8D87's Darfon 0D62:54BF; not yet seen in " +
                    "an export. Needs the owner to confirm the per-key editor opens and colours change."
            });

            // HyperX OMEN MAX 16-ak1xxx (GitHub #224). The reporter's keyboard did not light for the standard
            // WMI colour test, and Device Manager shows Darfon 0D62:30BF (HID interfaces MI_00/02/03) plus
            // 03F0:01C5. DojoPerKeyBackend already lists 0x30BF from HP's own device table but has only been
            // driven against 0x54BF on 8D87, so this routes to it as an unverified guess and the UI says so.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8E9F",
                ModelName = "HyperX OMEN MAX 16-ak1xxx",
                ModelNamePattern = "16-ak1",
                KeyboardType = KeyboardType.PerKeyRgb,
                PreferredMethod = KeyboardMethod.HidPerKey,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.ColorTable2020 },
                ModelYear = 2026,
                UserVerified = false,
                Notes = "GitHub #224 - Darfon 0D62:30BF. Same Dojo protocol family as 8D87's 0D62:54BF, but 0x30BF has " +
                    "never been driven on hardware. Needs a reporter to confirm that colours change and which effects work."
            });

            // HyperX OMEN MAX 16t-ah100 (GitHub #142). Firmware reports RgbPerKey (0x03) and the WMI colour table is accepted
            // but never verifies (the reporter could only get static red). No HID device ids in the export, so this routes to
            // the per-key backends like its 8E9F / 8D87 siblings; each declines cleanly if its keyboard is absent and the WMI
            // fallbacks still apply.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8E9A",
                ModelName = "HyperX OMEN MAX 16t-ah100",
                ModelNamePattern = "16t-ah1",
                KeyboardType = KeyboardType.PerKeyRgb,
                PreferredMethod = KeyboardMethod.HidPerKey,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023, KeyboardMethod.ColorTable2020 },
                ModelYear = 2026,
                UserVerified = false,
                Notes = "GitHub #142 - per-key topology; keyboard controller unknown (no HID ids yet). A guess from the sibling boards."
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            // OMEN Desktop PCs (25L, 30L, 40L, 45L series)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A16",
                ModelName = "OMEN 25L Desktop",
                KeyboardType = KeyboardType.Desktop,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2020,
                Notes = "Desktop chassis - external keyboard may vary"
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BB3",
                ModelName = "OMEN 30L Desktop",
                KeyboardType = KeyboardType.Desktop,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2021,
                Notes = "Desktop - may control internal RGB, not keyboard"
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8CD4",
                ModelName = "OMEN 40L Desktop",
                KeyboardType = KeyboardType.Desktop,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2022
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8E6A",
                ModelName = "OMEN 45L Desktop",
                KeyboardType = KeyboardType.Desktop,
                PreferredMethod = KeyboardMethod.NewWmi2023,
                FallbackMethods = new[] { KeyboardMethod.ColorTable2020 },
                ModelYear = 2023
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            // HP Victus Series (Budget gaming line)
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A23",
                ModelName = "HP Victus 15 (2021)",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2021,
                Notes = "Single-color backlight only, no RGB zones"
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A3E",
                ModelName = "HP Victus 15-fb0xxx (2022)",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2022,
                UserVerified = false,
                Notes = "GitHub #105 — Victus 15-fb0xxx; conservative single-zone backlight profile"
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8C30",
                ModelName = "HP Victus 15-fb1xxx (2023)",
                ModelNamePattern = "15-fb1",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2023,
                UserVerified = false,
                Notes = "GitHub #135 diagnostics — Victus 15-fb1xxx exact ProductId 8C30; conservative backlight-only keyboard mapping pending field verification"
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "fb1xxx_victus15_unverified",
                ModelName = "HP Victus 15-fb1xxx (2023)",
                ModelNamePattern = "15-fb1",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2023,
                UserVerified = false,
                Notes = "GitHub #135 — Victus 15-fb1xxx; conservative backlight-only keyboard mapping pending field verification"
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BB4",
                ModelName = "HP Victus 16 (2022)",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2022,
                Notes = "Single-color backlight only"
            });

            // Reported by users: Victus model where keyboard zones were not applied (PN: 8BD5)
            // Previously fell back to generic Victus defaults which caused only the lightbar to update.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BD5",
                ModelName = "HP Victus 16 (2023) - 8BD5",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2023,
                UserVerified = false,
                Notes = "Added from user report — ensures keyboard zones are applied instead of falling back to Victus defaults"
            });

            // GitHub #227 (ZycoJiun, 2026-10-12): Victus 16-r0xxx Intel, BIOS F.31. The firmware topology probe reports
            // OneZoneWithNumpad (0x04), the same as 8BD4. KeyboardType has no one-zone value; the backend takes the real
            // zone count from the live probe, so FourZone here only selects the WMI colour-table path.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BC2",
                ModelName = "HP Victus 16-r0xxx Intel",
                ModelNamePattern = "16-r0",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023 },
                ModelYear = 2023,
                UserVerified = false,
                Notes = "GitHub #227: firmware topology OneZoneWithNumpad. Uses the one-zone colour layout from the 8BD4 probe (#212), implemented in 4.5.0 and pending a retest on real hardware. The reporter's saved config holds an earlier 'Keyboard zones changed' observation (WMI BIOS), so colour may already work here; no Lighting result has been reported yet."
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8BD4",
                ModelName = "HP Victus 16-s0xxx AMD",
                ModelNamePattern = "16-s0",
                OneZoneColourAfterCount = true,
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023 },
                ModelYear = 2023,
                UserVerified = false,
                Notes = "RC1 field log - Victus 16-s0xxx (8BD4); Discord 2026-06-08 / 7Z5Z2EA reports RGB should be controllable. Use WMI ColorTable as the basic keyboard RGB path; EC keyboard writes remain disabled."
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "8C9C",
                ModelName = "HP Victus 16 (2023/2024) AMD",
                OneZoneColourAfterCount = true,
                EcKeyboardWritesBlocked = true,
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023 },
                ModelYear = 2023,
                UserVerified = false,
                Notes = "GitHub #191 - Victus 16 S/R (8C9C), Ryzen 7 8845HS. Same firmware generation as sibling 8BD4/8BD5 Victus 16 S/R boards; keyboard type/method inherited from those. GitHub #283 (BIOS F.18, Ryzen 5 8645HS): firmware topology OneZoneWithNumpad; RGB payload probe steps 2, 3, 4, 6 and 7 lit the keyboard, 1 and 5 (colour at offset 25) did not, so it uses the one-zone layout confirmed on 8BD4 (#212). Pending a retest. Experimental EC keyboard writes turned the backlight off until an EC reset, so they are blocked here."
            });

            AddModel(new KeyboardModelConfig
            {
                ProductId = "7Z5Z2EA",
                ModelName = "HP Victus 16-s0035nt",
                ModelNamePattern = "16-s0035",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.NewWmi2023 },
                ModelYear = 2023,
                UserVerified = false,
                Notes = "Discord 2026-06-08 - Victus 16-S0035NT support product number. Try WMI ColorTable for basic keyboard RGB when this value appears in SKU/support-product fields."
            });

            // Additional Victus model reported by community (PN: 8A26)
            // Ensures per-zone ColorTable method is attempted instead of falling back to single-color defaults.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8A26",
                ModelName = "HP Victus 16 (2024) - 8A26",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2024,
                UserVerified = false,
                Notes = "Added from user report — ensures Victus 16 PN:8A26 applies keyboard zones correctly"
            });

            // Victus 16 Ryzen (2024+) - r0xxx series - 4-zone RGB keyboard
            // GitHub Issue #89: Victus 16-r0xxx keyboard light control not working
            // Common Ryzen variant models with FourZone RGB support
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8C2F",
                ModelName = "HP Victus 16 (2024+) Ryzen r0xxx",
                KeyboardType = KeyboardType.FourZone,
                PreferredMethod = KeyboardMethod.ColorTable2020,
                FallbackMethods = new[] { KeyboardMethod.EcDirect },
                ModelYear = 2024,
                UserVerified = false,
                Notes = "GitHub #89 — Victus 16-r0xxx (Ryzen 2024+) with 4-zone RGB keyboard support"
            });

            // Victus 16-e0xxx (Issue #128): unresolved product ID led to Unknown keyboard fallback.
            // Default to backlight-only until an RGB-capable variant is verified.
            AddModel(new KeyboardModelConfig
            {
                ProductId = "88EC",
                ModelName = "HP Victus 16-e0xxx",
                ModelNamePattern = "16-e0",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2022,
                UserVerified = false,
                Notes = "Issue #128 — explicit Victus 16-e0xxx keyboard mapping to avoid unknown fallback; conservative backlight-only defaults pending field verification"
            });

            // ═══════════════════════════════════════════════════════════════════════════════════
            AddModel(new KeyboardModelConfig
            {
                ProductId = "88EE",
                ModelName = "HP Victus 16-e0194nw",
                ModelNamePattern = "16-e0",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2022,
                UserVerified = false,
                Notes = "GitHub #140 - HP Victus 16-e0194nw / ProductId 88EE. Exact conservative backlight-only keyboard identity added so reports no longer infer the 88EC sibling by model-name series."
            });

            // Older OMEN Models (2018-2019) - Backlight only
            // ═══════════════════════════════════════════════════════════════════════════════════
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "8575",
                ModelName = "OMEN 15 (2018)",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2018,
                Notes = "Pre-RGB era, backlight toggle only"
            });
            
            AddModel(new KeyboardModelConfig
            {
                ProductId = "860C",
                ModelName = "OMEN 17 (2019)",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = 2019
            });
        }
        
        private static void AddModel(KeyboardModelConfig config)
        {
            if (!string.IsNullOrEmpty(config.ProductId))
            {
                _knownModels[config.ProductId] = config;
            }
        }
        
        /// <summary>
        /// Get configuration for a specific product ID.
        /// </summary>
        public static KeyboardModelConfig? GetConfig(string productId)
            {
                return GetConfig(productId, wmiModelName: null);
            }
        
            /// <summary>
            /// Get configuration for a specific product ID, with optional model-name disambiguation.
            /// When the product ID is in the ambiguous set and <paramref name="wmiModelName"/> is
            /// provided, entries whose <see cref="KeyboardModelConfig.ModelNamePattern"/> matches the
            /// model name take priority over the plain product-ID hit.
            /// </summary>
            public static KeyboardModelConfig? GetConfig(string productId, string? wmiModelName)
        {
            if (string.IsNullOrEmpty(productId))
                return null;
                
            // Try exact match first
            if (_knownModels.TryGetValue(productId, out var config))
                {
                    // If the product ID is ambiguous and we have a model name, check for a more
                    // specific override entry via its ModelNamePattern field.
                    if (!string.IsNullOrEmpty(wmiModelName) && _ambiguousProductIds.Contains(productId))
                    {
                        var disamb = TryDisambiguateByModelName(productId, wmiModelName);
                        if (disamb != null)
                            return disamb;
                    }
                    return config;
                }
            
            // Try partial match (some product IDs are truncated)
            var partialMatch = _knownModels.Values
                .FirstOrDefault(c => productId.Contains(c.ProductId, StringComparison.OrdinalIgnoreCase) ||
                                    c.ProductId.Contains(productId, StringComparison.OrdinalIgnoreCase));
            
            return partialMatch;
        }
        
            /// <summary>Returns true if this product ID is shared across different model families.</summary>
            public static bool IsAmbiguousProductId(string productId) =>
                !string.IsNullOrEmpty(productId) && _ambiguousProductIds.Contains(productId);
        
            /// <summary>
            /// Scans all models whose ProductId starts with the given prefix (virtual disambiguation
            /// keys such as "8BB1-VICTUS15") and returns the first one whose ModelNamePattern is a
            /// case-insensitive substring of <paramref name="wmiModelName"/>.
            /// </summary>
            private static KeyboardModelConfig? TryDisambiguateByModelName(string productId, string wmiModelName)
            {
                var lowerModel = wmiModelName.ToLowerInvariant();
                var prefix = productId + "-";
                return _knownModels.Values.FirstOrDefault(c =>
                    c.ProductId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(c.ModelNamePattern) &&
                    lowerModel.Contains(c.ModelNamePattern.ToLowerInvariant()));
            }
        
        /// <summary>
        /// Get configuration based on model name (fuzzy match).
        /// Supports both full containment and keyword-based matching for model series.
        /// For example, matches "OMEN by HP Gaming Laptop 16-xd0xxx" against "OMEN 16-xd0xxx (2024) AMD"
        /// by extracting the model series identifier (e.g., "16-xd0xxx").
        /// </summary>
        public static KeyboardModelConfig? GetConfigByModelName(string modelName)
        {
            if (string.IsNullOrEmpty(modelName))
                return null;
            
            var lowerName = modelName.ToLowerInvariant();

            // Try explicit model-name pattern matches first (used by virtual entries
            // where the HP baseboard product ID may not uniquely identify the keyboard).
            var patternMatch = _knownModels.Values.FirstOrDefault(c =>
                !string.IsNullOrEmpty(c.ModelNamePattern) &&
                lowerName.Contains(c.ModelNamePattern.ToLowerInvariant()));

            if (patternMatch != null)
                return patternMatch;
            
            // Try exact containment match first (original behavior)
            var exactMatch = _knownModels.Values.FirstOrDefault(c => 
                lowerName.Contains(c.ModelName.ToLowerInvariant()) ||
                c.ModelName.ToLowerInvariant().Contains(lowerName));
            
            if (exactMatch != null)
                return exactMatch;
            
            // Try keyword-based matching: extract the model series identifier
            // HP WMI model names look like "OMEN by HP Gaming Laptop 16-xd0xxx"
            // Our DB names look like "OMEN 16-xd0xxx (2024) AMD"
            // The common part is the series identifier like "16-xd0xxx", "17-ck0xxx", etc.
            // Match on the model series pattern (e.g., "16-xd0xxx", "15-ek0xxx", "17-cm0xxx")
            var seriesPattern = System.Text.RegularExpressions.Regex.Match(lowerName, @"\d{2}-[a-z]{2}\d{1,4}[a-z]*");
            if (seriesPattern.Success)
            {
                var series = seriesPattern.Value;
                var seriesMatch = _knownModels.Values.FirstOrDefault(c => 
                    c.ModelName.ToLowerInvariant().Contains(series));
                if (seriesMatch != null)
                    return seriesMatch;
            }
            
            return null;
        }
        
        /// <summary>
        /// Get a default configuration for unknown models based on approximate year.
        /// </summary>
        public static KeyboardModelConfig GetDefaultConfig(int? estimatedYear = null)
        {
            var year = estimatedYear ?? DateTime.Now.Year;
            
            if (year >= 2023)
            {
                return new KeyboardModelConfig
                {
                    ProductId = "UNKNOWN",
                    ModelName = "Unknown OMEN (2023+)",
                    KeyboardType = KeyboardType.FourZone,
                    PreferredMethod = KeyboardMethod.NewWmi2023,
                    FallbackMethods = new[] { KeyboardMethod.ColorTable2020, KeyboardMethod.EcDirect },
                    ModelYear = year,
                    Notes = "Auto-detected unknown model - trying all methods"
                };
            }
            else if (year >= 2020)
            {
                return new KeyboardModelConfig
                {
                    ProductId = "UNKNOWN",
                    ModelName = "Unknown OMEN (2020-2022)",
                    KeyboardType = KeyboardType.FourZone,
                    PreferredMethod = KeyboardMethod.ColorTable2020,
                    FallbackMethods = new[] { KeyboardMethod.EcDirect },
                    ModelYear = year,
                    Notes = "Auto-detected unknown model"
                };
            }
            else
            {
                return new KeyboardModelConfig
                {
                    ProductId = "UNKNOWN",
                    ModelName = "Unknown OMEN (Pre-2020)",
                    KeyboardType = KeyboardType.BacklightOnly,
                    PreferredMethod = KeyboardMethod.BacklightOnly,
                    FallbackMethods = Array.Empty<KeyboardMethod>(),
                    ModelYear = year,
                    Notes = "Older model - may only support backlight toggle"
                };
            }
        }

        /// <summary>
        /// Unknown Victus notebooks are more often single-color/on-off backlight models than RGB.
        /// Use a conservative default so the RGB page does not advertise unsupported color zones.
        /// Known RGB Victus product IDs still resolve through exact database entries first.
        /// </summary>
        public static KeyboardModelConfig GetDefaultVictusConfig(int? estimatedYear = null)
        {
            return new KeyboardModelConfig
            {
                ProductId = "UNKNOWN-VICTUS",
                ModelName = "Unknown Victus (backlight-only default)",
                KeyboardType = KeyboardType.BacklightOnly,
                PreferredMethod = KeyboardMethod.BacklightOnly,
                FallbackMethods = Array.Empty<KeyboardMethod>(),
                ModelYear = estimatedYear ?? DateTime.Now.Year,
                Notes = "Conservative Victus default: keyboard backlight only unless product ID is known RGB"
            };
        }
        
        /// <summary>
        /// Get all known models.
        /// </summary>
        public static IEnumerable<KeyboardModelConfig> GetAllModels() => _knownModels.Values;
        
        /// <summary>
        /// Get models by year range.
        /// </summary>
        public static IEnumerable<KeyboardModelConfig> GetModelsByYear(int startYear, int endYear)
        {
            return _knownModels.Values.Where(c => c.ModelYear >= startYear && c.ModelYear <= endYear);
        }
        
        /// <summary>
        /// Get models by keyboard type.
        /// </summary>
        public static IEnumerable<KeyboardModelConfig> GetModelsByType(KeyboardType type)
        {
            return _knownModels.Values.Where(c => c.KeyboardType == type);
        }
    }
}
