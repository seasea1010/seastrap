using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Seastrap.Utility
{
    /// <summary>
    /// Export/import of the Tide settings (Settings.json contents) as a
    /// standalone JSON file, plus direct import from a Bloxstrap or
    /// Voidstrap install. All three launchers share the Bloxstrap lineage,
    /// so most keys have identical names and shapes; anything Tide does
    /// not recognise is skipped rather than guessed at. Wrapper exports
    /// ({ "FormatVersion": 1, "Settings": { ... }, "FastFlags": { ... } })
    /// are unwrapped and their FastFlags validated like manual edits.
    ///
    /// Safety rules, enforced here so no caller can bypass them:
    /// - Stored secrets never travel. AutoUpdatePassword,
    ///   GithubApiToken, IpGeolocationApiKey and VirusTotalApiKey are excluded from exports and are never
    ///   overwritten by an import (the current values are restored onto
    ///   the merged settings). Account cookies are not part of Settings
    ///   and are never touched.
    /// - AutoUpdateEnabled is preserved as-is too: enabling automatic
    ///   updates is tied to the stored password, which never travels, so
    ///   an imported "enabled" flag without its password would only
    ///   leave a misleading toggle.
    /// - Every imported value is type-checked (and range-checked where
    ///   that applies) before it is accepted; invalid or unknown keys
    ///   are counted as skipped, never applied.
    /// - Instances, version pins and version history are not part of
    ///   a settings export. SelectedInstanceId therefore only imports
    ///   when that instance actually exists on this machine; a
    ///   dangling id from another machine is skipped instead of
    ///   silently selecting nothing (or, worse, a future instance
    ///   that happens to reuse the id).
    /// - CustomIntegrations are programs Tide launches on every
    ///   Roblox launch, so an imported integration is only accepted
    ///   when its Location is an absolute local .exe path (see
    ///   IsValidCustomIntegrationLocation); relative, UNC, device
    ///   and non-.exe locations are dropped and counted as skipped
    ///   instead of becoming a launch-time code execution vector
    ///   planted by a settings file. The launch site re-validates
    ///   with the same check, so a hand-edited Settings.json cannot
    ///   bypass this either.
    /// </summary>
    internal static class SettingsTransfer
    {
        private const string LOG_IDENT = "SettingsTransfer";

        /// <summary>Marker key written into Tide settings exports.</summary>
        public const string ExportMarkerKey = "_tideSettingsExport";

        /// <summary>Export timestamp key written into Tide settings exports.</summary>
        public const string ExportedAtKey = "_exportedAt";

        private const int ExportFormatVersion = 1;

        // refuse absurdly large "settings" files before parsing them
        private const long MaxImportFileBytes = 5 * 1024 * 1024;

        private const int MaxStringLength = 4096;
        private const int MaxTitleLength = 256;
        private const int MaxCustomIntegrations = 64;
        private const int MaxImportedFastFlags = 1024;

        // wrapper export shape used by other launchers (e.g. a Voidstrap
        // settings export): { "FormatVersion": 1, "Settings": { ... },
        // "FastFlags": { ... } } instead of a flat settings object
        private const string WrapperSettingsKey = "Settings";
        private const string WrapperFastFlagsKey = "FastFlags";
        private const string WrapperFormatVersionKey = "FormatVersion";

        /// <summary>
        /// Keys that must never be exported or imported. All but the
        /// last are vault-protected secrets; AutoUpdateEnabled is bound to the
        /// stored update password (see class summary).
        /// </summary>
        private static readonly HashSet<string> PreservedKeys = new(StringComparer.Ordinal)
        {
            nameof(Settings.AutoUpdatePassword),
            nameof(Settings.GithubApiToken),
            nameof(Settings.IpGeolocationApiKey),
            nameof(Settings.VirusTotalApiKey),
            nameof(Settings.AutoUpdateEnabled)
        };

        /// <summary>
        /// Best-effort aliases for keys other launchers may use for a
        /// setting Tide has under a different name. Only consulted when
        /// the canonical Tide key is absent from the source, and the
        /// value still has to pass the same validation as the canonical
        /// key. These names are unverified against a real Voidstrap
        /// install; an alias that never occurs simply never matches.
        /// </summary>
        private static readonly Dictionary<string, string> KeyAliases = new(StringComparer.Ordinal)
        {
            { "MultiInstanceEnabled", nameof(Settings.EnableMultiInstance) },
            { "AllowMultiInstance", nameof(Settings.EnableMultiInstance) },
            { "UseMultiInstance", nameof(Settings.EnableMultiInstance) },
            { "MultiInstance", nameof(Settings.EnableMultiInstance) }
        };

        /// <summary>
        /// The outcome of preparing (but not yet applying) an import:
        /// the merged settings plus how many source keys were accepted
        /// and how many were skipped.
        /// </summary>
        internal sealed class ImportPlan
        {
            public Settings Merged { get; }
            public IReadOnlyList<string> ImportedKeys { get; }
            public IReadOnlyList<string> SkippedKeys { get; }

            /// <summary>
            /// Validated FastFlags from a wrapper export's "FastFlags"
            /// section, ready to apply through FastFlagManager.SetValue.
            /// Empty for flat settings files.
            /// </summary>
            public IReadOnlyDictionary<string, string> FastFlags { get; }

            /// <summary>FastFlag names rejected by validation.</summary>
            public IReadOnlyList<string> SkippedFastFlagKeys { get; }

            /// <summary>True when the source had a "FastFlags" section at all.</summary>
            public bool HasFastFlagsSection { get; }

            public ImportPlan(Settings merged, List<string> importedKeys, List<string> skippedKeys,
                Dictionary<string, string>? fastFlags = null, List<string>? skippedFastFlagKeys = null,
                bool hasFastFlagsSection = false)
            {
                Merged = merged;
                ImportedKeys = importedKeys;
                SkippedKeys = skippedKeys;
                FastFlags = fastFlags ?? new Dictionary<string, string>();
                SkippedFastFlagKeys = skippedFastFlagKeys ?? new List<string>();
                HasFastFlagsSection = hasFastFlagsSection;
            }
        }

        /// <summary>
        /// Candidate settings file locations for a foreign launcher, in
        /// the order they should be probed. Bloxstrap keeps
        /// %LOCALAPPDATA%\Bloxstrap\Settings.json. Voidstrap installs to
        /// %LOCALAPPDATA%\Voidstrap; its settings class is AppSettings
        /// while the file has been reported as both Settings.json and
        /// AppSettings.json, so both are probed.
        /// </summary>
        public static IReadOnlyList<string> GetForeignSettingsPaths(bool voidstrap)
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            if (voidstrap)
            {
                // Voidstrap keeps its live settings in a Config subfolder
                // (confirmed on a real install); the flat locations are
                // kept as fallbacks for other versions.
                return new[]
                {
                    Path.Combine(localAppData, "Voidstrap", "Config", "AppSettings.json"),
                    Path.Combine(localAppData, "Voidstrap", "Config", "Settings.json"),
                    Path.Combine(localAppData, "Voidstrap", "Settings.json"),
                    Path.Combine(localAppData, "Voidstrap", "AppSettings.json")
                };
            }

            return new[]
            {
                Path.Combine(localAppData, "Bloxstrap", "Settings.json")
            };
        }

        /// <summary>
        /// Build the JSON object written by a settings export: the
        /// current settings with every preserved/secret key removed,
        /// plus a format marker so imports can recognise the file.
        /// </summary>
        public static JsonObject BuildExportObject(Settings current)
        {
            string json = JsonSerializer.Serialize(current);
            var node = JsonNode.Parse(json) as JsonObject ?? new JsonObject();

            foreach (string key in PreservedKeys)
                node.Remove(key);

            // Allowlist, not just the preserved-key denylist: fields
            // a newer Tide wrote are preserved in Settings.json via
            // UnknownFields, and an unknown field could be a future
            // secret this build cannot recognise as one. Exports
            // (and Gist sync, which shares this builder) only ever
            // carry keys this build knows.
            var knownKeys = new HashSet<string>(
                typeof(Settings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Select(x => x.Name)
                    .Where(name => name != nameof(Settings.UnknownFields)),
                StringComparer.Ordinal);

            node.Remove(nameof(Settings.UnknownFields));

            foreach (string key in node.Select(x => x.Key).ToList())
            {
                if (!knownKeys.Contains(key))
                    node.Remove(key);
            }

            // DeveloperMode is omitted from Settings.json when false
            // (JsonIgnore WhenWritingDefault); write it explicitly so an
            // export faithfully round-trips instead of leaving the
            // importing machine's value in place
            if (node[nameof(Settings.DeveloperMode)] is null)
                node[nameof(Settings.DeveloperMode)] = current.DeveloperMode;

            node[ExportMarkerKey] = ExportFormatVersion;
            node[ExportedAtKey] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

            return node;
        }

        /// <summary>
        /// Read and parse a settings file. Throws on unreadable,
        /// oversized, malformed or non-object JSON; the caller turns
        /// that into a user-facing error.
        /// </summary>
        public static JsonObject ReadSettingsFile(string path)
        {
            var info = new FileInfo(path);

            if (info.Length > MaxImportFileBytes)
                throw new InvalidDataException($"Settings file is too large ({info.Length} bytes)");

            string contents = File.ReadAllText(path).TrimStart('\uFEFF');

            if (JsonNode.Parse(contents) is not JsonObject node)
                throw new InvalidDataException("Settings file does not contain a JSON object");

            return node;
        }

        /// <summary>
        /// Validate a source settings object against the current
        /// settings and produce the merged result without applying it.
        /// The merged settings start as a clone of the current ones, so
        /// anything the source does not (validly) specify keeps its
        /// current value, and preserved keys always keep theirs.
        /// </summary>
        public static ImportPlan PrepareImport(JsonObject source, Settings current)
        {
            Settings merged = Clone(current);
            var importedKeys = new List<string>();
            var skippedKeys = new List<string>();

            var properties = typeof(Settings)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(x => x.CanWrite && x.Name != nameof(Settings.UnknownFields))
                .ToDictionary(x => x.Name, StringComparer.Ordinal);

            // wrapper exports nest the settings under a "Settings"
            // object next to "FormatVersion"/"FastFlags"; unwrap those
            // so the inner object goes through the exact same
            // validation as a flat file. A flat file that merely has a
            // stray "Settings" key alongside recognisable settings keys
            // (and no wrapper markers) keeps the old flat behaviour.
            JsonObject effectiveSource = source;
            var fastFlags = new Dictionary<string, string>(StringComparer.Ordinal);
            var skippedFastFlagKeys = new List<string>();
            bool hasFastFlagsSection = false;

            if (source[WrapperSettingsKey] is JsonObject innerSettings
                && (source.ContainsKey(WrapperFormatVersionKey)
                    || source.ContainsKey(WrapperFastFlagsKey)
                    || !source.Any(x => properties.ContainsKey(x.Key) || KeyAliases.ContainsKey(x.Key))))
            {
                effectiveSource = innerSettings;

                foreach (var entry in source)
                {
                    if (entry.Key == WrapperSettingsKey || entry.Key == WrapperFormatVersionKey
                        || entry.Key == ExportMarkerKey || entry.Key == ExportedAtKey)
                        continue;

                    if (entry.Key == WrapperFastFlagsKey)
                    {
                        hasFastFlagsSection = true;

                        if (entry.Value is JsonObject fastFlagObject)
                            ParseWrapperFastFlags(fastFlagObject, fastFlags, skippedFastFlagKeys);
                        else
                            skippedKeys.Add(entry.Key);

                        continue;
                    }

                    // unknown wrapper section: nothing Tide can apply
                    skippedKeys.Add(entry.Key);
                }

                App.Logger.WriteLine(LOG_IDENT,
                    $"Unwrapped wrapper settings export: {innerSettings.Count} inner keys, {fastFlags.Count} FastFlags accepted, {skippedFastFlagKeys.Count} FastFlags skipped");
            }

            // canonical keys win over aliases for the same target, so
            // resolve every source key to its target first
            var resolved = new Dictionary<string, (string SourceKey, JsonNode? Value)>(StringComparer.Ordinal);

            foreach (var entry in effectiveSource)
            {
                string key = entry.Key;

                if (key == ExportMarkerKey || key == ExportedAtKey)
                    continue;

                string targetKey = key;
                bool isAlias = false;

                if (!properties.ContainsKey(key) && KeyAliases.TryGetValue(key, out string? aliasTarget))
                {
                    targetKey = aliasTarget;
                    isAlias = true;
                }

                if (PreservedKeys.Contains(targetKey) || !properties.ContainsKey(targetKey))
                {
                    skippedKeys.Add(key);
                    continue;
                }

                if (resolved.TryGetValue(targetKey, out var existing))
                {
                    // a canonical key already claimed this target; an
                    // alias (or a duplicate) loses and counts as skipped
                    if (isAlias || existing.SourceKey == targetKey)
                    {
                        skippedKeys.Add(key);
                        continue;
                    }

                    skippedKeys.Add(existing.SourceKey);
                }

                resolved[targetKey] = (key, entry.Value);
            }

            foreach (var pair in resolved)
            {
                string targetKey = pair.Key;
                string sourceKey = pair.Value.SourceKey;
                PropertyInfo property = properties[targetKey];

                if (TryConvertValue(targetKey, property.PropertyType, pair.Value.Value, skippedKeys, out object? converted))
                {
                    property.SetValue(merged, converted);
                    importedKeys.Add(sourceKey);
                }
                else
                {
                    skippedKeys.Add(sourceKey);
                }
            }

            // repair anything the per-value checks could not see (null
            // strings, undefined enums, null collections), then restore
            // the preserved keys from the current settings no matter
            // what the source contained
            merged.Normalize();
            merged.AutoUpdatePassword = current.AutoUpdatePassword;
            merged.GithubApiToken = current.GithubApiToken;
            merged.IpGeolocationApiKey = current.IpGeolocationApiKey;
            merged.VirusTotalApiKey = current.VirusTotalApiKey;
            merged.AutoUpdateEnabled = current.AutoUpdateEnabled;

            ApplyImportFallbacks(merged, importedKeys);

            App.Logger.WriteLine(LOG_IDENT, $"Prepared settings import: {importedKeys.Count} imported, {skippedKeys.Count} skipped, {fastFlags.Count} FastFlags, {skippedFastFlagKeys.Count} FastFlags skipped");
            if (skippedKeys.Count > 0)
                App.Logger.WriteLine(LOG_IDENT, $"Skipped keys: {String.Join(", ", skippedKeys)}");
            if (skippedFastFlagKeys.Count > 0)
                App.Logger.WriteLine(LOG_IDENT, $"Skipped FastFlags: {String.Join(", ", skippedFastFlagKeys)}");

            return new ImportPlan(merged, importedKeys, skippedKeys, fastFlags, skippedFastFlagKeys, hasFastFlagsSection);
        }

        // same name prefixes the FastFlag editor accepts
        private static readonly string[] ValidFastFlagPrefixes =
        {
            "FFlag", "DFFlag", "SFFlag", "FInt", "DFInt", "SFInt",
            "FString", "DFString", "SFString", "FLog", "DFLog"
        };

        private static readonly Regex BoolFilterPattern = new(@"^(?:true|false)(;[\d]{1,})+$", RegexOptions.IgnoreCase);
        private static readonly Regex IntFilterPattern = new(@"^([\d]{1,})?(;[\d]{1,})+$", RegexOptions.IgnoreCase);
        private static readonly Regex StringFilterPattern = new(@"^[^;]*(;[\d]{1,})+$", RegexOptions.IgnoreCase);

        /// <summary>
        /// Validate a wrapper export's "FastFlags" section with the
        /// same rules as manual FastFlag editing (editor page): known
        /// name prefix, word characters only, and a value shape that
        /// matches the flag type. Accepted flags are returned ready
        /// for FastFlagManager.SetValue; anything else is counted as
        /// skipped, never applied. Also used by
        /// FastFlagPresetFetcher so a preset fetched from GitHub goes
        /// through exactly the same validation.
        /// </summary>
        internal static void ParseWrapperFastFlags(JsonObject source,
            Dictionary<string, string> accepted, List<string> skippedKeys)
        {
            foreach (var entry in source)
            {
                string name = entry.Key;

                // values are stored as strings; accept the same JSON
                // shapes the FastFlags page import accepts
                string? value = entry.Value switch
                {
                    JsonValue jsonValue when jsonValue.TryGetValue<string>(out string text) => text,
                    JsonValue jsonValue when jsonValue.TryGetValue<bool>(out bool flag) => flag ? "True" : "False",
                    JsonValue jsonValue when jsonValue.TryGetValue<long>(out long integer) => integer.ToString(CultureInfo.InvariantCulture),
                    JsonValue jsonValue when jsonValue.TryGetValue<double>(out double number) => number.ToString(CultureInfo.InvariantCulture),
                    _ => null
                };

                if (value is null || value.Length > MaxStringLength
                    || accepted.Count >= MaxImportedFastFlags
                    || !IsValidFastFlag(name, value))
                {
                    skippedKeys.Add(name);
                    continue;
                }

                accepted[name] = value;
            }
        }

        private static bool IsValidFastFlag(string name, string value)
        {
            if (!ValidFastFlagPrefixes.Any(name.StartsWith))
                return false;

            if (!name.All(x => char.IsLetterOrDigit(x) || x == '_'))
                return false;

            if (name.EndsWith("_PlaceFilter") || name.EndsWith("_DataCenterFilter"))
            {
                if (name.StartsWith("FFlag") || name.StartsWith("DFFlag") || name.StartsWith("SFFlag"))
                    return BoolFilterPattern.IsMatch(value);
                if (name.StartsWith("FInt") || name.StartsWith("DFInt") || name.StartsWith("SFInt"))
                    return IntFilterPattern.IsMatch(value);
                if (name.StartsWith("FString") || name.StartsWith("DFString") || name.StartsWith("SFString")
                    || name.StartsWith("FLog") || name.StartsWith("DFLog"))
                    return StringFilterPattern.IsMatch(value);

                return false;
            }

            if ((name.StartsWith("FInt") || name.StartsWith("DFInt") || name.StartsWith("SFInt"))
                && !Int32.TryParse(value, out _))
                return false;

            if ((name.StartsWith("FFlag") || name.StartsWith("DFFlag") || name.StartsWith("SFFlag"))
                && !String.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                && !String.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        /// <summary>
        /// Copy a prepared import onto the live settings object in
        /// place, so existing references (App.Settings.Prop and any
        /// bound collections) stay valid. Preserved keys are not copied
        /// even here, as a second line of defence.
        /// </summary>
        public static void ApplyTo(Settings target, Settings merged)
        {
            foreach (PropertyInfo property in typeof(Settings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!property.CanWrite || PreservedKeys.Contains(property.Name))
                    continue;

                if (property.Name == nameof(Settings.CustomIntegrations))
                {
                    // mutate the existing collection so live bindings
                    // observe the change
                    target.CustomIntegrations.Clear();
                    foreach (var integration in merged.CustomIntegrations)
                        target.CustomIntegrations.Add(integration);

                    continue;
                }

                property.SetValue(target, property.GetValue(merged));
            }
        }

        private static Settings Clone(Settings current)
        {
            Settings? clone = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(current));

            if (clone is null)
            {
                clone = new Settings
                {
                    AutoUpdatePassword = current.AutoUpdatePassword,
                    GithubApiToken = current.GithubApiToken,
                    IpGeolocationApiKey = current.IpGeolocationApiKey,
                    VirusTotalApiKey = current.VirusTotalApiKey,
                    AutoUpdateEnabled = current.AutoUpdateEnabled
                };
            }

            clone.Normalize();
            return clone;
        }

        /// <summary>
        /// An imported style/icon that depends on a custom theme or a
        /// custom icon file Tide does not have would only produce error
        /// dialogs; fall back to the defaults in that case. Only runs
        /// when the import actually touched the relevant keys, so a
        /// pre-existing state is never silently rewritten.
        /// </summary>
        private static void ApplyImportFallbacks(Settings merged, List<string> importedKeys)
        {
            bool touchedStyle = importedKeys.Contains(nameof(Settings.BootstrapperStyle))
                || importedKeys.Contains(nameof(Settings.SelectedCustomTheme));

            if (touchedStyle && merged.BootstrapperStyle == BootstrapperStyle.CustomDialog && merged.SelectedCustomTheme is null)
            {
                App.Logger.WriteLine(LOG_IDENT, "Imported custom dialog style has no custom theme in Tide; falling back to the default style");
                merged.BootstrapperStyle = BootstrapperStyle.FluentDialog;
            }

            bool touchedIcon = importedKeys.Contains(nameof(Settings.BootstrapperIcon))
                || importedKeys.Contains(nameof(Settings.BootstrapperIconCustomLocation));

            if (touchedIcon && merged.BootstrapperIcon == BootstrapperIcon.IconCustom
                && String.IsNullOrEmpty(merged.BootstrapperIconCustomLocation))
            {
                App.Logger.WriteLine(LOG_IDENT, "Imported custom icon has no icon file in Tide; falling back to the default icon");
                merged.BootstrapperIcon = BootstrapperIcon.IconBloxstrap;
            }
        }

        /// <summary>
        /// Convert one source value to the target property type,
        /// rejecting anything of the wrong shape or out of range.
        /// </summary>
        private static bool TryConvertValue(string key, Type propertyType, JsonNode? node, List<string> skippedKeys, out object? converted)
        {
            converted = null;

            if (propertyType == typeof(bool))
            {
                if (node is JsonValue boolValue && boolValue.TryGetValue<bool>(out bool boolResult))
                {
                    converted = boolResult;
                    return true;
                }

                if (node is JsonValue stringBoolValue && stringBoolValue.TryGetValue<string>(out string boolText)
                    && bool.TryParse(boolText, out bool parsedBool))
                {
                    converted = parsedBool;
                    return true;
                }

                return false;
            }

            if (propertyType == typeof(string))
            {
                // SelectedCustomTheme is the only legitimately-null string
                if (node is null)
                {
                    if (key == nameof(Settings.SelectedCustomTheme))
                    {
                        converted = null;
                        return true;
                    }

                    return false;
                }

                if (node is not JsonValue stringValue || !stringValue.TryGetValue<string>(out string text) || text is null)
                    return false;

                return TryValidateString(key, text, out converted);
            }

            if (propertyType == typeof(int))
            {
                if (node is JsonValue intValue && intValue.TryGetValue<int>(out int intResult))
                {
                    converted = intResult;
                    return true;
                }

                if (node is JsonValue longValue && longValue.TryGetValue<long>(out long longResult)
                    && longResult >= int.MinValue && longResult <= int.MaxValue)
                {
                    converted = (int)longResult;
                    return true;
                }

                return false;
            }

            if (propertyType == typeof(double))
            {
                if (node is JsonValue doubleValue && doubleValue.TryGetValue<double>(out double doubleResult)
                    && !Double.IsNaN(doubleResult) && !Double.IsInfinity(doubleResult))
                {
                    converted = doubleResult;
                    return true;
                }

                return false;
            }

            if (propertyType.IsEnum)
                return TryConvertEnum(propertyType, node, out converted);

            if (propertyType == typeof(ObservableCollection<CustomIntegration>))
                return TryConvertCustomIntegrations(node, skippedKeys, out converted);

            if (propertyType == typeof(List<string>))
                return TryConvertStringList(node, out converted);

            return false;
        }

        private static bool TryConvertStringList(JsonNode? node, out object? converted)
        {
            converted = null;

            if (node is not JsonArray array || array.Count > 64)
                return false;

            var list = new List<string>();

            foreach (var entry in array)
            {
                if (entry is not JsonValue value
                    || !value.TryGetValue<string>(out string text)
                    || text is null
                    || text.Length > 64)
                {
                    return false;
                }

                list.Add(text);
            }

            converted = list;
            return true;
        }

        private static bool TryValidateString(string key, string text, out object? converted)
        {
            converted = null;

            int maxLength = key == nameof(Settings.BootstrapperTitle) || key == nameof(Settings.AppFontFamilyName)
                ? MaxTitleLength
                : MaxStringLength;

            if (text.Length > maxLength)
                return false;

            switch (key)
            {
                case nameof(Settings.BootstrapperTitle):
                    // an empty dialog title is corruption, not a choice
                    if (String.IsNullOrWhiteSpace(text))
                        return false;
                    break;

                case nameof(Settings.Locale):
                    // Tide only ships these locales; anything else would
                    // be stored but never applied
                    if (!Locale.SupportedLocales.ContainsKey(text))
                        return false;
                    break;

                case nameof(Settings.BootstrapperIconCustomLocation):
                    // a path from another launcher/machine is only useful
                    // if the file actually exists here
                    if (!String.IsNullOrEmpty(text) && !File.Exists(text))
                        return false;
                    break;

                case nameof(Settings.SelectedCustomTheme):
                    if (!IsExistingCustomTheme(text))
                        return false;
                    break;

                case nameof(Settings.SettingsBackupFolder):
                    // a backup folder from another machine is only
                    // meaningful when it exists here; otherwise the
                    // extra destination would silently write nowhere
                    if (!String.IsNullOrEmpty(text) && !Directory.Exists(text))
                        return false;
                    break;

                case nameof(Settings.StartupSettingsPage):
                    if (text is not ("integrations" or "games" or "appearance"
                            or "mods" or "fastflags" or "shortcuts" or "accounts"
                            or "manager" or "bootstrapper" or "pcspecs" or "tide" or "last"))
                        return false;
                    break;

                case nameof(Settings.SelectedInstanceId):
                    // instances do not travel with a settings export,
                    // so a non-empty id is only meaningful when that
                    // instance exists on this machine
                    if (!String.IsNullOrEmpty(text)
                        && !InstanceManager.LoadAll().Any(x => String.Equals(x.Id, text, StringComparison.OrdinalIgnoreCase)))
                        return false;
                    break;
            }

            converted = text;
            return true;
        }

        private static bool IsExistingCustomTheme(string name)
        {
            // the name becomes a folder under Paths.CustomThemes, so it
            // must be a plain name, never a path
            if (String.IsNullOrWhiteSpace(name)
                || name.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }) >= 0
                || name == "." || name == "..")
            {
                return false;
            }

            if (String.IsNullOrEmpty(Paths.CustomThemes))
                return false;

            return Directory.Exists(Path.Combine(Paths.CustomThemes, name));
        }

        private static bool TryConvertEnum(Type enumType, JsonNode? node, out object? converted)
        {
            converted = null;

            if (node is JsonValue numberValue)
            {
                int numeric;

                if (numberValue.TryGetValue<int>(out int intValue))
                {
                    numeric = intValue;
                }
                else if (numberValue.TryGetValue<long>(out long longValue)
                    && longValue >= int.MinValue && longValue <= int.MaxValue)
                {
                    numeric = (int)longValue;
                }
                else if (numberValue.TryGetValue<string>(out string enumText) && enumText is not null)
                {
                    return TryParseEnumName(enumType, enumText, out converted);
                }
                else
                {
                    return false;
                }

                // foreign launchers may have extra enum members (e.g. a
                // Voidstrap-only theme); undefined values are skipped
                if (!Enum.IsDefined(enumType, numeric))
                    return false;

                converted = Enum.ToObject(enumType, numeric);
                return true;
            }

            return false;
        }

        private static bool TryParseEnumName(Type enumType, string text, out object? converted)
        {
            converted = null;

            if (Enum.TryParse(enumType, text, true, out object? parsed) && parsed is not null
                && Enum.IsDefined(enumType, parsed))
            {
                converted = parsed;
                return true;
            }

            // WebEnvironment is written by its short description in some
            // places ("prod", "stage", ...) rather than the member name
            if (enumType == typeof(WebEnvironment))
            {
                WebEnvironment? match = text.ToLowerInvariant() switch
                {
                    "prod" => WebEnvironment.Production,
                    "stage" => WebEnvironment.Staging,
                    "dev" => WebEnvironment.Dev,
                    "pizza" => WebEnvironment.DevPizza,
                    "matt" => WebEnvironment.DevMatt,
                    "local" => WebEnvironment.Local,
                    _ => null
                };

                if (match is not null)
                {
                    converted = match.Value;
                    return true;
                }
            }

            return false;
        }

        private static bool TryConvertCustomIntegrations(JsonNode? node, List<string> skippedKeys, out object? converted)
        {
            converted = null;

            if (node is not JsonArray array)
                return false;

            // far more entries than any settings UI produces (the cap
            // below accepts 64): reject the key outright instead of
            // building an unbounded skipped-keys list from a crafted
            // import file
            if (array.Count > 1024)
                return false;

            var integrations = new ObservableCollection<CustomIntegration>();

            for (int i = 0; i < array.Count; i++)
            {
                // every dropped entry counts as skipped, by index only:
                // the location and launch args of a rejected entry are
                // never logged (launch args may carry secrets)
                string skippedKey = $"{nameof(Settings.CustomIntegrations)}[{i}]";

                if (integrations.Count >= MaxCustomIntegrations)
                {
                    skippedKeys.Add(skippedKey);
                    continue;
                }

                if (array[i] is not JsonObject obj)
                {
                    skippedKeys.Add(skippedKey);
                    continue;
                }

                string name = GetOptionalString(obj, nameof(CustomIntegration.Name)) ?? "";
                string? location = GetOptionalString(obj, nameof(CustomIntegration.Location));
                string launchArgs = GetOptionalString(obj, nameof(CustomIntegration.LaunchArgs)) ?? "";

                // an integration without a program to launch is useless,
                // oversized strings are not something a settings UI
                // produced, and the location must be an absolute local
                // .exe path: anything else (relative paths resolved
                // against whatever folder Tide happens to run from,
                // UNC/device paths, scripts and shortcuts the shell
                // would interpret) would turn a settings import into
                // code execution on the next Roblox launch
                if (String.IsNullOrWhiteSpace(location)
                    || name.Length > MaxTitleLength
                    || location.Length > MaxStringLength
                    || launchArgs.Length > MaxStringLength
                    || !IsValidCustomIntegrationLocation(location))
                {
                    skippedKeys.Add(skippedKey);
                    continue;
                }

                bool autoClose = true;
                if (obj[nameof(CustomIntegration.AutoClose)] is JsonValue autoCloseValue
                    && autoCloseValue.TryGetValue<bool>(out bool autoCloseResult))
                {
                    autoClose = autoCloseResult;
                }

                integrations.Add(new CustomIntegration
                {
                    Name = name,
                    Location = location,
                    LaunchArgs = launchArgs,
                    AutoClose = autoClose
                });
            }

            converted = integrations;
            return true;
        }

        /// <summary>
        /// Whether a custom integration location may be launched: an
        /// absolute local Windows path to an .exe file, e.g.
        /// C:\Tools\overlay.exe. Relative and drive-relative paths,
        /// root-relative paths, UNC paths (\\server\share\...),
        /// device paths (\\?\..., \\.\...) and anything that is not
        /// an .exe are all refused. Used on settings import and
        /// again at the launch site in Bootstrapper, so no path into
        /// the settings (import, hand edit, older Tide) can launch
        /// anything this check rejects.
        /// </summary>
        internal static bool IsValidCustomIntegrationLocation(string? location)
        {
            if (String.IsNullOrWhiteSpace(location) || location.Length > MaxStringLength)
                return false;

            // no surrounding whitespace, quotes or control characters:
            // the location is handed to Process.Start as a single
            // file name and must mean exactly what it says
            if (location.Trim() != location
                || location.Any(c => c == '"' || Char.IsControl(c)))
                return false;

            // absolute local path means a drive letter, a colon and a
            // separator (C:\ or C:/). This alone excludes relative
            // paths, drive-relative paths (C:overlay.exe),
            // root-relative paths (\overlay.exe), UNC paths and
            // device paths, which all start differently
            if (location.Length < 4
                || !(location[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z')
                || location[1] != ':'
                || (location[2] != Path.DirectorySeparatorChar && location[2] != Path.AltDirectorySeparatorChar))
                return false;

            // a second colon can only be an alternate data stream
            // (overlay.exe:hidden) or similar trickery
            if (location.IndexOf(':', 2) >= 0)
                return false;

            if (!Path.IsPathFullyQualified(location))
                return false;

            // .exe only, with a real file name in front of it; a
            // trailing dot or space would be stripped by Windows and
            // could turn "overlay.exe." into a different file than
            // the extension check saw
            if (location.EndsWith('.') || location.EndsWith(' '))
                return false;

            if (!String.Equals(Path.GetExtension(location), ".exe", StringComparison.OrdinalIgnoreCase))
                return false;

            if (String.IsNullOrEmpty(Path.GetFileNameWithoutExtension(location)))
                return false;

            return true;
        }

        private static string? GetOptionalString(JsonObject obj, string key)
        {
            if (obj[key] is JsonValue value && value.TryGetValue<string>(out string text))
                return text;

            return null;
        }
    }
}
