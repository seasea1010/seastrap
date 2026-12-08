namespace Seastrap.Utility
{
    public enum FastFlagDanger
    {
        Safe,
        Caution,
        High,
        Unknown
    }

    public sealed class FastFlagCatalogEntry
    {
        public string Name { get; init; } = String.Empty;
        public string Description { get; init; } = String.Empty;
        public FastFlagDanger Danger { get; init; }
        public bool IsKnown { get; init; }

        public string DangerText => Danger switch
        {
            FastFlagDanger.Safe => Strings.Menu_FastFlags_Catalog_DangerSafe,
            FastFlagDanger.Caution => Strings.Menu_FastFlags_Catalog_DangerCaution,
            FastFlagDanger.High => Strings.Menu_FastFlags_Catalog_DangerHigh,
            _ => Strings.Menu_FastFlags_Catalog_DangerUnknown
        };
    }

    /// <summary>
    /// Item 41: human explanations and a danger level for FastFlags.
    /// Known entries cover every flag Tide itself sets (the rendering
    /// presets and the one-click Performance/Quality presets). Anything
    /// else is classified by its prefix and by keywords that historically
    /// break rendering or the client, and is honestly labelled unknown
    /// rather than given an invented explanation.
    /// </summary>
    internal static class FastFlagCatalog
    {
        private static IReadOnlyDictionary<string, (string Description, FastFlagDanger Danger)> Known
            => new Dictionary<string, (string, FastFlagDanger)>(StringComparer.OrdinalIgnoreCase)
            {
                ["FFlagHandleAltEnterFullscreenManually"] = (Strings.Menu_FastFlags_Catalog_ManualFullscreen, FastFlagDanger.Caution),
                ["DFFlagDisableDPIScale"] = (Strings.Menu_FastFlags_Catalog_DisableScaling, FastFlagDanger.Caution),
                ["FIntDebugForceMSAASamples"] = (Strings.Menu_FastFlags_Catalog_Msaa, FastFlagDanger.Caution),
                ["DFFlagTextureQualityOverrideEnabled"] = (Strings.Menu_FastFlags_Catalog_TextureOverride, FastFlagDanger.Safe),
                ["DFIntTextureQualityOverride"] = (Strings.Menu_FastFlags_Catalog_TextureLevel, FastFlagDanger.Safe),
                ["FFlagDebugGraphicsPreferD3D11"] = (Strings.Menu_FastFlags_Catalog_D3D11, FastFlagDanger.High),
                ["FFlagDebugGraphicsPreferD3D11FL10"] = (Strings.Menu_FastFlags_Catalog_D3D11FL10, FastFlagDanger.High),
            };

        // substrings that mark a flag as able to break rendering, physics
        // or networking when set to a value Roblox did not ship
        private static readonly string[] HighRiskKeywords =
        {
            "DebugGraphics", "GraphicsPrefer", "Vulkan", "OpenGL", "Metal",
            "Physics", "Network", "Replication", "AntiCheat", "Byfron",
            "Security", "Crash", "Memory", "Thread", "TaskScheduler"
        };

        private static readonly string[] CautionKeywords =
        {
            "Debug", "Force", "Disable", "Override", "Fullscreen",
            "Scaling", "Texture", "MSAA", "Quality", "Render", "Camera"
        };

        public static FastFlagCatalogEntry Describe(string name)
        {
            name = (name ?? String.Empty).Trim();

            if (Known.TryGetValue(name, out var known))
            {
                return new FastFlagCatalogEntry
                {
                    Name = name,
                    Description = known.Description,
                    Danger = known.Danger,
                    IsKnown = true
                };
            }

            FastFlagDanger danger;
            string description;

            if (HighRiskKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                danger = FastFlagDanger.High;
                description = Strings.Menu_FastFlags_Catalog_GenericHigh;
            }
            else if (CautionKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                danger = FastFlagDanger.Caution;
                description = Strings.Menu_FastFlags_Catalog_GenericCaution;
            }
            else if (name.StartsWith("FFlag", StringComparison.OrdinalIgnoreCase)
                     || name.StartsWith("DFFlag", StringComparison.OrdinalIgnoreCase))
            {
                danger = FastFlagDanger.Unknown;
                description = Strings.Menu_FastFlags_Catalog_GenericBool;
            }
            else if (name.StartsWith("FInt", StringComparison.OrdinalIgnoreCase)
                     || name.StartsWith("DFInt", StringComparison.OrdinalIgnoreCase))
            {
                danger = FastFlagDanger.Unknown;
                description = Strings.Menu_FastFlags_Catalog_GenericInt;
            }
            else if (name.StartsWith("FString", StringComparison.OrdinalIgnoreCase)
                     || name.StartsWith("DFString", StringComparison.OrdinalIgnoreCase))
            {
                danger = FastFlagDanger.Unknown;
                description = Strings.Menu_FastFlags_Catalog_GenericString;
            }
            else
            {
                danger = FastFlagDanger.Unknown;
                description = Strings.Menu_FastFlags_Catalog_GenericUnknown;
            }

            return new FastFlagCatalogEntry
            {
                Name = name,
                Description = description,
                Danger = danger,
                IsKnown = false
            };
        }

        /// <summary>Catalog rows for the flags currently set, optionally filtered.</summary>
        public static List<(FastFlagCatalogEntry Entry, string Value)> DescribeCurrent(
            IReadOnlyDictionary<string, object> flags, string? filter)
        {
            return flags
                .Where(pair => String.IsNullOrWhiteSpace(filter)
                               || pair.Key.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => (Describe(pair.Key), pair.Value?.ToString() ?? String.Empty))
                .ToList();
        }
    }
}
