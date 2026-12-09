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
    ///   IsValidCustomIntegrationLocation), is not a known script
    ///   interpreter / LOLBin that executes whatever its arguments
    ///   say, and its launch arguments carry no URL, UNC path,
    ///   environment-variable expansion or shell metacharacters
    ///   (see IsValidCustomIntegrationLaunchArgs). Anything else is
    ///   dropped and counted as skipped instead of becoming a
    ///   launch-time code execution vector planted by a settings
    ///   file. The launch site re-validates location and arguments
    ///   with the same checks, so a hand-edited Settings.json cannot
    ///   bypass this either (the interpreter list is import-only:
    ///   adding one by hand in the settings UI is the user's own
    ///   explicit choice).
    /// - Even a fully valid imported integration list is not applied
    ///   by PrepareImport: when it differs from the current list it
    ///   is held back as ImportPlan.PendingCustomIntegrations and
    ///   the merged settings keep the current integrations until the
    ///   caller shows the user every executable and its arguments
    ///   and explicitly accepts them
    ///   (ImportPlan.AcceptCustomIntegrations). Callers that cannot
    ///   ask (backup/profile restore, scheduled profile switches)
    ///   therefore never gain new launch-time programs silently.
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
        /// Keys that must never be exported or imported. The first
        /// four are vault-protected secrets; AutoUpdateEnabled is bound
        /// to the stored update password (see class summary). The rest
        /// are settings an import confirmation (which shows counts,
        /// not values) must not be able to change silently:
        /// DisabledPluginIds (clearing it would re-enable plugins the
        /// user deliberately disabled -- code execution),
        /// DeveloperMode/WebEnvironment (redirect Tide's service
        /// endpoints to dev environments), SettingsBackupFolder
        /// (automatic backups would start writing to a folder the
        /// file chose, e.g. a synced/shared one) and
        /// RestrictedLaunchEnabled (turning a security feature off).
        /// </summary>
        private static readonly HashSet<string> PreservedKeys = new(StringComparer.Ordinal)
        {
            nameof(Settings.AutoUpdatePassword),
            nameof(Settings.GithubApiToken),
            nameof(Settings.IpGeolocationApiKey),
            nameof(Settings.VirusTotalApiKey),
            nameof(Settings.FluxerToken),
            nameof(Settings.AutoUpdateEnabled),
            nameof(Settings.DisabledPluginIds),
            nameof(Settings.DeveloperMode),
            nameof(Settings.WebEnvironment),
            nameof(Settings.SettingsBackupFolder),
            nameof(Settings.RestrictedLaunchEnabled)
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

            private List<CustomIntegration>? _pendingCustomIntegrations;

            /// <summary>
            /// Validated custom integrations from the source that
            /// differ from the current list. They are NOT in
            /// <see cref="Merged"/> (which keeps the current
            /// integrations) until the caller has shown them to the
            /// user and called <see cref="AcceptCustomIntegrations"/>.
            /// Empty when the source did not change the integrations,
            /// and also when it clears them -- use
            /// <see cref="HasPendingCustomIntegrations"/> to tell
            /// "no change" from "clear the list".
            /// </summary>
            public IReadOnlyList<CustomIntegration> PendingCustomIntegrations
                => _pendingCustomIntegrations ?? (IReadOnlyList<CustomIntegration>)Array.Empty<CustomIntegration>();

            /// <summary>True when the source changes the integration
            /// list (including clearing it) and that change is held
            /// back pending user confirmation.</summary>
            public bool HasPendingCustomIntegrations => _pendingCustomIntegrations is not null;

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

            internal void HoldBackCustomIntegrations(List<CustomIntegration> pending)
                => _pendingCustomIntegrations = pending;

            /// <summary>
            /// Apply the held-back integrations to the merged
            /// settings. Call only after the user has seen every
            /// executable path and its launch arguments and agreed.
            /// </summary>
            public void AcceptCustomIntegrations()
            {
                if (_pendingCustomIntegrations is null)
                    return;

                Merged.CustomIntegrations = new ObservableCollection<CustomIntegration>(
                    _pendingCustomIntegrations.Select(CloneIntegration));
                _pendingCustomIntegrations = null;
            }

            internal static CustomIntegration CloneIntegration(CustomIntegration integration) => new()
            {
                Name = integration.Name ?? "",
                Location = integration.Location ?? "",
                LaunchArgs = integration.LaunchArgs ?? "",
                AutoClose = integration.AutoClose
            };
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
            ArgumentNullException.ThrowIfNull(current);

            // export a normalised clone, never the live object:
            // a null collection / empty title / unknown locale in
            // memory would otherwise be written verbatim and then
            // counted as skipped (or worse, applied) on import,
            // breaking the export->import round trip
            Settings clone = Clone(current);
            string json = JsonSerializer.Serialize(clone);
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

            // DeveloperMode is a preserved key (see PreservedKeys):
            // it is neither exported nor imported, so there is no
            // round-trip to preserve for it here.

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

            // read through a capped stream, not ReadAllText: the size
            // check above and the read are not atomic, and a file that
            // grows (or is swapped) between them must not be read
            // unbounded into memory
            string contents;

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var buffer = new MemoryStream())
            {
                var chunk = new byte[81920];
                int read;

                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > MaxImportFileBytes)
                        throw new InvalidDataException("Settings file is too large");

                    buffer.Write(chunk, 0, read);
                }

                // strict UTF-8: invalid bytes are a malformed file
                // to reject, not mojibake settings to apply
                contents = new UTF8Encoding(false, true).GetString(buffer.ToArray()).TrimStart('\uFEFF');
            }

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
            merged.FluxerToken = current.FluxerToken;
            merged.AutoUpdateEnabled = current.AutoUpdateEnabled;
            merged.DisabledPluginIds = new List<string>(current.DisabledPluginIds ?? new List<string>());
            merged.DeveloperMode = current.DeveloperMode;
            merged.WebEnvironment = current.WebEnvironment;
            merged.SettingsBackupFolder = current.SettingsBackupFolder;
            merged.RestrictedLaunchEnabled = current.RestrictedLaunchEnabled;

            ApplyImportFallbacks(merged, importedKeys);

            // Custom integrations launch programs on every Roblox
            // launch, so a changed list from an import is never
            // applied here: it is held back on the plan and the
            // merged settings keep the current integrations until
            // the caller confirms with the user (see class summary).
            // Only counts are logged; locations and launch args of
            // an unconfirmed import stay out of the log.
            List<CustomIntegration>? pendingIntegrations = null;

            if (importedKeys.Contains(nameof(Settings.CustomIntegrations))
                && !CustomIntegrationsEqual(merged.CustomIntegrations,
                    current.CustomIntegrations ?? new ObservableCollection<CustomIntegration>()))
            {
                pendingIntegrations = merged.CustomIntegrations
                    .Select(ImportPlan.CloneIntegration).ToList();
                merged.CustomIntegrations = new ObservableCollection<CustomIntegration>(
                    (current.CustomIntegrations ?? new ObservableCollection<CustomIntegration>())
                        .Where(x => x is not null).Select(ImportPlan.CloneIntegration));

                App.Logger.WriteLine(LOG_IDENT,
                    $"Import carries {pendingIntegrations.Count} custom integration(s) differing from the current {current.CustomIntegrations?.Count ?? 0}; held back pending explicit user confirmation");
            }

            App.Logger.WriteLine(LOG_IDENT, $"Prepared settings import: {importedKeys.Count} imported, {skippedKeys.Count} skipped, {fastFlags.Count} FastFlags, {skippedFastFlagKeys.Count} FastFlags skipped");
            // key names are attacker-controlled text from the import
            // file: cap and flatten them before logging so a crafted
            // file cannot forge log lines or flood the log
            if (skippedKeys.Count > 0)
                App.Logger.WriteLine(LOG_IDENT, $"Skipped keys: {String.Join(", ", skippedKeys.Take(32).Select(SanitizeKeyForLog))}{(skippedKeys.Count > 32 ? ", ..." : "")}");
            if (skippedFastFlagKeys.Count > 0)
                App.Logger.WriteLine(LOG_IDENT, $"Skipped FastFlags: {String.Join(", ", skippedFastFlagKeys.Take(32).Select(SanitizeKeyForLog))}{(skippedFastFlagKeys.Count > 32 ? ", ..." : "")}");

            var plan = new ImportPlan(merged, importedKeys, skippedKeys, fastFlags, skippedFastFlagKeys, hasFastFlagsSection);

            if (pendingIntegrations is not null)
                plan.HoldBackCustomIntegrations(pendingIntegrations);

            return plan;
        }

        private static string SanitizeKeyForLog(string key)
        {
            string flattened = new(key.Take(64).Select(c => Char.IsControl(c) ? '?' : c).ToArray());
            return key.Length > 64 ? flattened + "..." : flattened;
        }

        private static bool CustomIntegrationsEqual(
            IEnumerable<CustomIntegration> left, IEnumerable<CustomIntegration> right)
        {
            var leftList = left.ToList();
            var rightList = right.ToList();

            if (leftList.Count != rightList.Count)
                return false;

            for (int i = 0; i < leftList.Count; i++)
            {
                if (!String.Equals(leftList[i].Name ?? "", rightList[i].Name ?? "", StringComparison.Ordinal)
                    || !String.Equals(leftList[i].Location ?? "", rightList[i].Location ?? "", StringComparison.OrdinalIgnoreCase)
                    || !String.Equals(leftList[i].LaunchArgs ?? "", rightList[i].LaunchArgs ?? "", StringComparison.Ordinal)
                    || leftList[i].AutoClose != rightList[i].AutoClose)
                    return false;
            }

            return true;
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
                    || name.Length > 128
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
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(merged);

            foreach (PropertyInfo property in typeof(Settings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                // UnknownFields stays with the live settings: it is
                // this build's record of newer fields in the local
                // file, not something an import may replace
                if (!property.CanWrite || PreservedKeys.Contains(property.Name)
                    || property.Name == nameof(Settings.UnknownFields))
                    continue;

                if (property.Name == nameof(Settings.CustomIntegrations))
                {
                    // mutate the existing collection so live bindings
                    // observe the change
                    target.CustomIntegrations ??= new ObservableCollection<CustomIntegration>();
                    target.CustomIntegrations.Clear();
                    foreach (var integration in merged.CustomIntegrations
                        ?? new ObservableCollection<CustomIntegration>())
                    {
                        if (integration is not null)
                            target.CustomIntegrations.Add(ImportPlan.CloneIntegration(integration));
                    }

                    continue;
                }

                object? value = property.GetValue(merged);

                // never alias the plan's lists into the live settings
                if (value is List<string> list)
                    value = new List<string>(list);

                property.SetValue(target, value);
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
                    FluxerToken = current.FluxerToken,
                    AutoUpdateEnabled = current.AutoUpdateEnabled,
                    DisabledPluginIds = new List<string>(current.DisabledPluginIds ?? new List<string>()),
                    DeveloperMode = current.DeveloperMode,
                    WebEnvironment = current.WebEnvironment,
                    SettingsBackupFolder = current.SettingsBackupFolder,
                    RestrictedLaunchEnabled = current.RestrictedLaunchEnabled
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

            if (propertyType == typeof(DateTimeOffset?))
            {
                // ModThemeAutoUpdateLastCheckUtc: exported as an ISO
                // string (or null); without this branch the key was
                // always counted as skipped on import
                if (node is null)
                {
                    converted = null;
                    return true;
                }

                if (node is JsonValue dateValue
                    && dateValue.TryGetValue<string>(out string dateText)
                    && dateText is not null && dateText.Length <= 64
                    && DateTimeOffset.TryParse(dateText, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out DateTimeOffset parsed))
                {
                    converted = parsed;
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
                    // be stored but never applied. Case variants of a
                    // shipped locale canonicalise to its exact key.
                    string? localeKey = Locale.SupportedLocales.Keys.FirstOrDefault(candidateKey =>
                        String.Equals(candidateKey, text.Trim(), StringComparison.OrdinalIgnoreCase));

                    if (localeKey is null)
                        return false;

                    converted = localeKey;
                    return true;

                case nameof(Settings.BootstrapperIconCustomLocation):
                    // a path from another launcher/machine is only useful
                    // if the file actually exists here. It must be an
                    // absolute local .ico path: merely probing a UNC
                    // path with File.Exists would make Windows
                    // authenticate to that server (credential leak),
                    // and the value is later handed to the icon loader.
                    if (!String.IsNullOrEmpty(text)
                        && (!IsAbsoluteLocalPath(text)
                            || !String.Equals(Path.GetExtension(text), ".ico", StringComparison.OrdinalIgnoreCase)
                            || !File.Exists(text)))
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
                    if (!String.IsNullOrEmpty(text)
                        && (!IsAbsoluteLocalPath(text) || !Directory.Exists(text)))
                        return false;
                    break;

                case nameof(Settings.StartupSettingsPage):
                    // Normalize lower-cases this, so accept (and store)
                    // the canonical lower-case form
                    string startupPage = text.Trim().ToLowerInvariant();

                    if (startupPage is not ("integrations" or "games" or "appearance"
                            or "mods" or "fastflags" or "shortcuts" or "accounts"
                            or "manager" or "bootstrapper" or "pcspecs" or "tide" or "last"))
                        return false;

                    converted = startupPage;
                    return true;

                case nameof(Settings.AccountSwitchHotkey):
                    // Normalize truncates past 40 chars; an over-long
                    // imported spec would be silently mangled into a
                    // different (probably unparseable) hotkey
                    if (String.IsNullOrWhiteSpace(text) || text.Trim().Length > 40)
                        return false;

                    converted = text.Trim();
                    return true;

                case nameof(Settings.SelectedInstanceId):
                    // instances do not travel with a settings export,
                    // so a non-empty id is only meaningful when that
                    // instance exists on this machine; store the
                    // instance's exact id, not the file's casing
                    if (!String.IsNullOrEmpty(text))
                    {
                        var instance = InstanceManager.LoadAll().FirstOrDefault(x =>
                            String.Equals(x.Id, text.Trim(), StringComparison.OrdinalIgnoreCase));

                        if (instance is null)
                            return false;

                        converted = instance.Id;
                        return true;
                    }
                    break;
            }

            converted = text;
            return true;
        }

        // "C:\..." only: excludes relative, drive-relative,
        // root-relative, UNC and device paths
        private static bool IsAbsoluteLocalPath(string path)
            => path.Length >= 3
                && path[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z'
                && path[1] == ':'
                && (path[2] == Path.DirectorySeparatorChar || path[2] == Path.AltDirectorySeparatorChar)
                && path.IndexOf(':', 2) < 0
                && !path.Any(c => c == '"' || c == '%' || Char.IsControl(c));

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

                // a field that is present but not a string is a
                // malformed entry, not an empty one
                if (HasNonStringField(obj, nameof(CustomIntegration.Name))
                    || HasNonStringField(obj, nameof(CustomIntegration.Location))
                    || HasNonStringField(obj, nameof(CustomIntegration.LaunchArgs))
                    || (obj[nameof(CustomIntegration.AutoClose)] is not null
                        && !(obj[nameof(CustomIntegration.AutoClose)] is JsonValue autoCloseCheck
                            && autoCloseCheck.TryGetValue<bool>(out _))))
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
                    || !IsValidCustomIntegrationLocation(location)
                    || IsInterpreterLocation(location)
                    || !IsValidCustomIntegrationLaunchArgs(launchArgs))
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
            // '%' is rejected too: the launch site uses
            // UseShellExecute, which expands %NAME% in the file name,
            // so the path that runs must be the path that was checked
            if (location.Trim() != location
                || location.Any(c => c == '"' || c == '%' || Char.IsControl(c)))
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

        // Programs whose whole job is executing whatever their
        // arguments name: an imported integration pointing at one of
        // these is a script delivery mechanism, not an overlay or a
        // companion app, whatever the arguments look like. Import
        // only -- the settings UI can still add one by hand.
        private static readonly HashSet<string> InterpreterFileNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe",
            "cscript.exe", "mshta.exe", "rundll32.exe", "regsvr32.exe",
            "msiexec.exe", "conhost.exe", "wmic.exe", "msbuild.exe",
            "installutil.exe", "regasm.exe", "regsvcs.exe",
            "forfiles.exe", "pcalua.exe", "mofcomp.exe", "bash.exe",
            "wsl.exe", "python.exe", "pythonw.exe", "node.exe",
            "java.exe", "javaw.exe", "perl.exe", "ruby.exe", "php.exe"
        };

        private static bool IsInterpreterLocation(string location)
            => InterpreterFileNames.Contains(Path.GetFileName(location));

        /// <summary>
        /// Whether custom integration launch arguments may be used:
        /// plain flags and local paths only. Rejected: control
        /// characters (including CR/LF, which the launch site would
        /// otherwise have to flatten), shell metacharacters
        /// (&amp; | ; ` $ &lt; &gt; ^), environment-variable expansion
        /// (%NAME%), URLs (anything with "://", plus bare
        /// www.-style hosts), UNC paths (\\server\share), and
        /// interpreter switches that turn the target into a command
        /// runner (/c, /k, -command, -encodedcommand and friends)
        /// even when the target itself is not on the interpreter
        /// list. Used on settings import and again at the launch
        /// site in Bootstrapper, matching the location check.
        /// Arguments are never logged by either caller, so a
        /// rejection cannot leak a secret an argument carried.
        /// </summary>
        internal static bool IsValidCustomIntegrationLaunchArgs(string? launchArgs)
        {
            if (launchArgs is null)
                return true;

            if (launchArgs.Length > MaxStringLength)
                return false;

            if (launchArgs.Any(Char.IsControl))
                return false;

            if (launchArgs.IndexOfAny(new[] { '&', '|', ';', '`', '$', '<', '>', '^' }) >= 0)
                return false;

            // %NAME% expansion: a pair of percent signs with a name
            // between them. A lone % (e.g. "50%") stays allowed.
            int firstPercent = launchArgs.IndexOf('%');

            if (firstPercent >= 0 && launchArgs.IndexOf('%', firstPercent + 1) > firstPercent + 1)
                return false;

            if (launchArgs.Contains("://", StringComparison.Ordinal)
                || launchArgs.Contains("\\\\", StringComparison.Ordinal))
                return false;

            foreach (string token in launchArgs.Split(
                new[] { ' ', '\t', '"' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = token.TrimStart('-', '/');

                if (token.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(token, "/c", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(token, "/k", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(trimmed, "command", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(trimmed, "encodedcommand", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(trimmed, "enc", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(trimmed, "e", StringComparison.OrdinalIgnoreCase)
                        && token.StartsWith("-", StringComparison.Ordinal))
                    return false;
            }

            return true;
        }

        private static bool HasNonStringField(JsonObject obj, string key)
            => obj[key] is not null
                && !(obj[key] is JsonValue value && value.TryGetValue<string>(out _));

        private static string? GetOptionalString(JsonObject obj, string key)
        {
            if (obj[key] is JsonValue value && value.TryGetValue<string>(out string text))
                return text;

            return null;
        }
    }
}
