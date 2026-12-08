using Seastrap.Enums.FlagPresets;

namespace Seastrap
{
    public class FastFlagManager : JsonManager<Dictionary<string, object>>
    {
        private Dictionary<string, object> OriginalProp = new();

        public override string ClassName => nameof(FastFlagManager);

        public override string LOG_IDENT_CLASS => ClassName;

        public override string FileName => "ClientAppSettings.json";

        public override string FileLocation => Path.Combine(Paths.Modifications, "ClientSettings", FileName);

        public bool Changed => !OriginalProp.SequenceEqual(Prop);

        public static IReadOnlyDictionary<string, string> PresetFlags = new Dictionary<string, string>
        {
            { "Rendering.ManualFullscreen", "FFlagHandleAltEnterFullscreenManually" },
            { "Rendering.DisableScaling", "DFFlagDisableDPIScale" },
            { "Rendering.MSAA", "FIntDebugForceMSAASamples" },

            { "Rendering.TextureQuality.OverrideEnabled", "DFFlagTextureQualityOverrideEnabled" },
            { "Rendering.TextureQuality.Level", "DFIntTextureQualityOverride" },
        };

        public static IReadOnlyDictionary<MSAAMode, string?> MSAAModes => new Dictionary<MSAAMode, string?>
        {
            { MSAAMode.Default, null },
            { MSAAMode.x1, "1" },
            { MSAAMode.x2, "2" },
            { MSAAMode.x4, "4" }
        };

        public static IReadOnlyDictionary<TextureQuality, string?> TextureQualityLevels => new Dictionary<TextureQuality, string?>
        {
            { TextureQuality.Default, null },
            { TextureQuality.Level0, "0" },
            { TextureQuality.Level1, "1" },
            { TextureQuality.Level2, "2" },
            { TextureQuality.Level3, "3" },
        };

        /// <summary>
        /// One-click flag presets offered on the Fast Flags page. Every flag name used
        /// here is one that is already referenced elsewhere in the codebase (the
        /// rendering presets above and the graphics flags cleared in Installer), so
        /// no flag name is speculative. A null value removes the flag, restoring the
        /// Roblox default for it.
        /// </summary>
        public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> FlagPresetDefinitions = new Dictionary<string, IReadOnlyDictionary<string, string?>>
        {
            {
                "Performance", new Dictionary<string, string?>
                {
                    { "DFFlagTextureQualityOverrideEnabled", "True" },
                    { "DFIntTextureQualityOverride", "0" },
                    { "FIntDebugForceMSAASamples", "1" },
                    { "FFlagDebugGraphicsPreferD3D11", "True" },
                    { "FFlagDebugGraphicsPreferD3D11FL10", "False" },
                }
            },
            {
                "Quality", new Dictionary<string, string?>
                {
                    { "DFFlagTextureQualityOverrideEnabled", "True" },
                    { "DFIntTextureQualityOverride", "3" },
                    { "FIntDebugForceMSAASamples", "4" },
                    { "FFlagDebugGraphicsPreferD3D11", null },
                    { "FFlagDebugGraphicsPreferD3D11FL10", null },
                }
            },
        };

        /// <summary>
        /// Every flag that the one-click presets above manage. Resetting the presets
        /// removes all of these.
        /// </summary>
        public static IReadOnlyCollection<string> PresetManagedFlags = new[]
        {
            "DFFlagTextureQualityOverrideEnabled",
            "DFIntTextureQualityOverride",
            "FIntDebugForceMSAASamples",
            "FFlagDebugGraphicsPreferD3D11",
            "FFlagDebugGraphicsPreferD3D11FL10",
        };

        public void ApplyFlagPreset(string presetName)
        {
            const string LOG_IDENT = "FastFlagManager::ApplyFlagPreset";

            if (!FlagPresetDefinitions.TryGetValue(presetName, out var flags))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Could not find flag preset {presetName}");
                Debug.Assert(false, $"Could not find flag preset {presetName}");
                return;
            }

            App.Logger.WriteLine(LOG_IDENT, $"Applying flag preset {presetName}");

            foreach (var pair in flags)
                SetValue(pair.Key, pair.Value);
        }

        public void ResetFlagPresets()
        {
            App.Logger.WriteLine("FastFlagManager::ResetFlagPresets", "Removing all preset-managed flags");

            foreach (string flag in PresetManagedFlags)
                SetValue(flag, null);
        }

        // all fflags are stored as strings
        // to delete a flag, set the value as null
        public void SetValue(string key, object? value)
        {
            const string LOG_IDENT = "FastFlagManager::SetValue";

            if (value is null)
            {
                if (Prop.ContainsKey(key))
                    App.Logger.WriteLine(LOG_IDENT, $"Deletion of '{key}' is pending");

                Prop.Remove(key);
            }
            else
            {
                if (Prop.ContainsKey(key))
                {
                    if (String.Equals(value?.ToString(), Prop[key]?.ToString(), StringComparison.Ordinal))
                        return;

                    App.Logger.WriteLine(LOG_IDENT, $"Changing of '{key}' from '{Prop[key]}' to '{value}' is pending");
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Setting of '{key}' to '{value}' is pending");
                }

                Prop[key] = value.ToString()!;
            }
        }

        // this returns null if the fflag doesn't exist
        public string? GetValue(string key)
        {
            // check if we have an updated change for it pushed first
            if (Prop.TryGetValue(key, out object? value) && value is not null)
                return value.ToString();

            return null;
        }

        public void SetPreset(string prefix, object? value)
        {
            foreach (var pair in PresetFlags.Where(x => x.Key.StartsWith(prefix)))
                SetValue(pair.Value, value);
        }

        public void SetPresetEnum(string prefix, string target, object? value)
        {
            foreach (var pair in PresetFlags.Where(x => x.Key.StartsWith(prefix)))
            {
                if (pair.Key.StartsWith($"{prefix}.{target}"))
                    SetValue(pair.Value, value);
                else
                    SetValue(pair.Value, null);
            }
        }

        public string? GetPreset(string name)
        {
            if (!PresetFlags.ContainsKey(name))
            {
                App.Logger.WriteLine("FastFlagManager::GetPreset", $"Could not find preset {name}");
                Debug.Assert(false, $"Could not find preset {name}");
                return null;
            }

            return GetValue(PresetFlags[name]);
        }

        public T GetPresetEnum<T>(IReadOnlyDictionary<T, string> mapping, string prefix, string value) where T : Enum
        {
            foreach (var pair in mapping)
            {
                if (pair.Value == "None")
                    continue;

                if (GetPreset($"{prefix}.{pair.Value}") == value)
                    return pair.Key;
            }

            return mapping.First().Key;
        }

        public override void Save()
        {
            // convert all flag values to strings before saving; a null
            // value (possible in a hand-edited file) means no flag, so
            // drop it instead of dereferencing it
            foreach (string key in Prop.Where(x => x.Value is null).Select(x => x.Key).ToList())
                Prop.Remove(key);

            foreach (var pair in Prop.ToList())
                Prop[pair.Key] = pair.Value?.ToString() ?? "";

            base.Save();

            // only treat the current values as the saved baseline when
            // they actually reached disk; otherwise Changed must stay
            // true so the unsaved-changes warning still fires
            if (LastSaveSucceeded)
            {
                OriginalProp = new(Prop);

                // item 43: snapshot every state that actually reached
                // disk, so the Fast Flags page can roll back to it
                FastFlagHistory.Record(Prop);
            }
        }

        public override bool Load(bool alertFailure = true)
        {
            bool result = base.Load(alertFailure);

            // a null value in the file means no flag; drop those entries
            // so the editor and Save never dereference them
            foreach (string key in Prop.Where(x => x.Value is null).Select(x => x.Key).ToList())
                Prop.Remove(key);

            // force manual fullscreen off BEFORE taking the baseline
            // snapshot: doing it after made every load look "changed"
            // (spurious unsaved warning) even when nothing was edited
            if (GetPreset("Rendering.ManualFullscreen") != "False")
                SetPreset("Rendering.ManualFullscreen", "False");

            // clone the dictionary
            OriginalProp = new(Prop);

            return result;
        }
    }
}
