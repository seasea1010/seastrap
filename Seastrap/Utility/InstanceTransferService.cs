using ICSharpCode.SharpZipLib.Zip;

namespace Seastrap.Utility
{
    /// <summary>
    /// Instance export/import as a zip: a manifest (name, version
    /// pin, launch preset, auto-restart, per-game mappings) plus
    /// the instance's Modifications folder.
    ///
    /// Secrets never travel: the pinned account is not exported
    /// at all (not even its user id), files whose names look like
    /// credential material are skipped, FastFlag keys that look
    /// like tokens are stripped, and lock files are left behind.
    /// Import validates the archive with ZipSafety first, then
    /// extracts entry by entry with its own containment checks,
    /// and rolls the half-created instance back on any failure.
    /// </summary>
    internal static class InstanceTransferService
    {
        private const string LOG_IDENT = "InstanceTransferService";

        private const string ManifestEntryName = "tide-instance.json";
        private const string ModificationsPrefix = "Modifications/";
        private const int ManifestFormatVersion = 1;
        private const int MaxEntries = 10000;
        private const long MaxTotalUncompressedBytes = 4L * 1024 * 1024 * 1024;
        private const long MaxManifestBytes = 1024 * 1024;

        private sealed class ExportManifest
        {
            public int FormatVersion { get; set; }
            public string Name { get; set; } = String.Empty;
            public string PinnedVersionGuid { get; set; } = String.Empty;
            public bool AutoRestartOnCrash { get; set; }
            public LaunchArgumentPreset? Preset { get; set; }
            public List<ExportedPlaceMapping> PlaceMappings { get; set; } = new();
            public DateTime ExportedUtc { get; set; }
        }

        private sealed class ExportedPlaceMapping
        {
            public long PlaceId { get; set; }
            public string GameName { get; set; } = String.Empty;
        }

        /// <summary>
        /// File names that must never leave the machine inside an
        /// export. Modifications should not contain credentials,
        /// but a stray cookie/account file dropped in there must
        /// not ride along just because it was in the folder.
        /// </summary>
        private static bool IsSecretLookingFileName(string fileName)
        {
            string lower = fileName.ToLowerInvariant();

            return lower.Contains("cookie")
                || lower.Contains("roblosecurity")
                || lower.Contains("password")
                || lower.Contains("passwd")
                || lower.Contains("secret")
                || lower.Contains("token")
                || lower.Contains("credential")
                || lower.Contains("account")
                || lower.EndsWith(".lock", StringComparison.Ordinal)
                || lower.EndsWith(".pfx", StringComparison.Ordinal)
                || lower.EndsWith(".pem", StringComparison.Ordinal)
                || lower.EndsWith(".key", StringComparison.Ordinal);
        }

        private static bool IsSecretLookingFlagKey(string key)
        {
            string lower = key.ToLowerInvariant();

            return lower.Contains("cookie")
                || lower.Contains("password")
                || lower.Contains("secret")
                || lower.Contains("token")
                || lower.Contains("credential")
                || lower.Contains("auth");
        }

        // ------------------------------------------------ export

        /// <summary>
        /// Writes the instance to <paramref name="zipPath"/>
        /// (overwriting). Returns the number of mod files written,
        /// or -1 on failure. The pinned account is deliberately
        /// not part of the manifest.
        /// </summary>
        public static int Export(RobloxInstance instance, string zipPath)
        {
            try
            {
                var extras = InstanceLaunchService.GetExtras(instance.Id);
                var preset = InstanceLaunchService.GetAssignedPreset(instance.Id);
                var store = InstanceLaunchService.LoadSnapshot();

                var manifest = new ExportManifest
                {
                    FormatVersion = ManifestFormatVersion,
                    Name = instance.Name,
                    PinnedVersionGuid = instance.PinnedVersionGuid,
                    AutoRestartOnCrash = extras.AutoRestartOnCrash,
                    // a fresh id on import; the definition travels, not the identity
                    Preset = preset is null ? null : new LaunchArgumentPreset
                    {
                        Id = String.Empty,
                        Name = preset.Name,
                        Channel = preset.Channel,
                        Force = preset.Force,
                        Vng = preset.Vng,
                        NoVng = preset.NoVng,
                        Quiet = preset.Quiet
                    },
                    PlaceMappings = store.PlaceInstanceMap
                        .Where(kv => String.Equals(kv.Value, instance.Id, StringComparison.OrdinalIgnoreCase))
                        .Select(kv => new ExportedPlaceMapping
                        {
                            PlaceId = long.Parse(kv.Key, CultureInfo.InvariantCulture),
                            GameName = store.PlaceNames.TryGetValue(kv.Key, out string? name) ? name : String.Empty
                        })
                        .ToList(),
                    ExportedUtc = DateTime.UtcNow
                };

                string modsRoot = InstanceManager.ModificationsDirectory(instance);
                int written = 0;
                int skipped = 0;

                // stream straight to the destination file: mods can
                // be far too large to buffer in memory first
                using (var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write))
                using (var zipStream = new ZipOutputStream(fileStream))
                {
                    zipStream.SetLevel(6);

                    var manifestEntry = new ZipEntry(ManifestEntryName)
                    {
                        DateTime = DateTime.Now
                    };
                    zipStream.PutNextEntry(manifestEntry);
                    byte[] manifestBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
                    zipStream.Write(manifestBytes, 0, manifestBytes.Length);
                    zipStream.CloseEntry();

                    if (Directory.Exists(modsRoot))
                    {
                        foreach (string file in EnumerateModFiles(modsRoot))
                        {
                            string relative = Path.GetRelativePath(modsRoot, file).Replace('\\', '/');

                            if (IsSecretLookingFileName(Path.GetFileName(file)))
                            {
                                skipped++;
                                continue;
                            }

                            var entry = new ZipEntry(ModificationsPrefix + relative)
                            {
                                DateTime = File.GetLastWriteTime(file)
                            };
                            zipStream.PutNextEntry(entry);

                            if (String.Equals(relative, "ClientSettings/ClientAppSettings.json", StringComparison.OrdinalIgnoreCase))
                            {
                                byte[] cleaned = BuildCleanedFastFlags(file);
                                zipStream.Write(cleaned, 0, cleaned.Length);
                            }
                            else
                            {
                                using var input = File.OpenRead(file);
                                input.CopyTo(zipStream);
                            }

                            zipStream.CloseEntry();
                            written++;
                        }
                    }

                    zipStream.Finish();
                }

                App.Logger.WriteLine(LOG_IDENT, $"Exported instance {instance.Id}: {written} mod file(s), {skipped} skipped as secret-looking");
                return written;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Instance export failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                return -1;
            }
        }

        /// <summary>Mod files without following symlinks/junctions out of the folder.</summary>
        private static IEnumerable<string> EnumerateModFiles(string modsRoot)
        {
            var pending = new Stack<string>();
            pending.Push(modsRoot);

            while (pending.Count > 0)
            {
                string current = pending.Pop();

                foreach (string dir in Directory.GetDirectories(current))
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(dir);
                }

                foreach (string file in Directory.GetFiles(current))
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                        yield return file;
                }
            }
        }

        /// <summary>
        /// ClientAppSettings.json with secret-looking flag keys
        /// removed. Unparseable files export as an empty flag set
        /// rather than verbatim: the raw text is exactly what
        /// could be hiding a credential.
        /// </summary>
        private static byte[] BuildCleanedFastFlags(string path)
        {
            try
            {
                // copy surviving properties verbatim so numeric /
                // boolean flag values keep their JSON types
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                using var memory = new MemoryStream();
                using (var writer = new Utf8JsonWriter(memory))
                {
                    writer.WriteStartObject();

                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var property in document.RootElement.EnumerateObject())
                        {
                            if (IsSecretLookingFlagKey(property.Name))
                                continue;

                            property.WriteTo(writer);
                        }
                    }

                    writer.WriteEndObject();
                }

                return memory.ToArray();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not clean FastFlags for export; exporting an empty set");
                App.Logger.WriteException(LOG_IDENT, ex);
                return Encoding.UTF8.GetBytes("{}");
            }
        }

        // ------------------------------------------------ import

        /// <summary>
        /// Imports an exported instance zip as a new instance.
        /// The name is made unique against existing instances.
        /// Returns the created instance, or null on any failure
        /// (nothing is left behind in that case).
        /// </summary>
        public static RobloxInstance? Import(string zipPath)
        {
            RobloxInstance? created = null;

            try
            {
                if (!ZipSafety.ValidateArchive(zipPath, MaxEntries, MaxTotalUncompressedBytes, LOG_IDENT))
                    return null;

                using var zipFile = new ZipFile(zipPath);

                var manifest = ReadManifest(zipFile);

                if (manifest is null)
                    return null;

                string name = MakeUniqueName(InstanceManager.SanitizeName(manifest.Name));
                string pin = InstanceManager.IsUsableVersionGuid(manifest.PinnedVersionGuid)
                    ? manifest.PinnedVersionGuid.ToLowerInvariant()
                    : String.Empty;

                created = InstanceManager.Create(name, pin, copyCurrentModifications: false);

                if (created is null)
                    return null;

                string modsRoot = InstanceManager.ModificationsDirectory(created);
                Directory.CreateDirectory(modsRoot);

                int extracted = ExtractModifications(zipFile, modsRoot);

                if (extracted < 0)
                {
                    InstanceManager.Delete(created.Id);
                    return null;
                }

                ApplyImportedExtras(created, manifest);

                App.Logger.WriteLine(LOG_IDENT, $"Imported instance {created.Id} ({created.Name}) with {extracted} mod file(s)");
                return created;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Instance import failed");
                App.Logger.WriteException(LOG_IDENT, ex);

                if (created is not null)
                {
                    try
                    {
                        InstanceManager.Delete(created.Id);
                    }
                    catch (Exception deleteEx)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Could not roll back the half-imported instance");
                        App.Logger.WriteException(LOG_IDENT, deleteEx);
                    }
                }

                return null;
            }
        }

        private static ExportManifest? ReadManifest(ZipFile zipFile)
        {
            var entry = zipFile.GetEntry(ManifestEntryName);

            if (entry is null || entry.Size <= 0 || entry.Size > MaxManifestBytes)
            {
                App.Logger.WriteLine(LOG_IDENT, "Import rejected: no usable instance manifest in the zip");
                return null;
            }

            using var stream = zipFile.GetInputStream(entry);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);

            var manifest = JsonSerializer.Deserialize<ExportManifest>(memory.ToArray());

            if (manifest is null || manifest.FormatVersion != ManifestFormatVersion)
            {
                App.Logger.WriteLine(LOG_IDENT, "Import rejected: unsupported instance manifest format");
                return null;
            }

            manifest.PlaceMappings ??= new List<ExportedPlaceMapping>();
            return manifest;
        }

        private static string MakeUniqueName(string desired)
        {
            var existing = InstanceManager.LoadAll();

            string baseName = String.IsNullOrEmpty(desired)
                ? Strings.Menu_Manager_Launch_ImportedInstanceName
                : desired;

            string candidate = baseName;
            int number = 2;

            while (existing.Any(x => String.Equals(x.Name, candidate, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(x.Id, candidate, StringComparison.OrdinalIgnoreCase))
                || String.Equals(candidate, "default", StringComparison.OrdinalIgnoreCase))
            {
                candidate = InstanceManager.SanitizeName($"{baseName} ({number++})");
            }

            return candidate;
        }

        /// <summary>
        /// Extracts Modifications/ entries under the new instance's
        /// folder. ZipSafety already rejected traversal names, but
        /// every target is still containment-checked here, and
        /// secret-looking file names are skipped on the way in too
        /// (a hand-crafted zip must not plant them). Returns the
        /// file count, or -1 on failure.
        /// </summary>
        private static int ExtractModifications(ZipFile zipFile, string modsRoot)
        {
            string rootFullPath = Path.GetFullPath(modsRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            int extracted = 0;

            foreach (ZipEntry entry in zipFile)
            {
                if (entry.IsDirectory)
                    continue;

                string entryName = entry.Name.Replace('\\', '/');

                if (!entryName.StartsWith(ModificationsPrefix, StringComparison.Ordinal))
                    continue;

                string relative = entryName[ModificationsPrefix.Length..];

                if (String.IsNullOrEmpty(relative)
                    || IsSecretLookingFileName(Path.GetFileName(relative)))
                    continue;

                string target = Path.GetFullPath(Path.Combine(modsRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

                if (!target.StartsWith(rootFullPath, StringComparison.OrdinalIgnoreCase))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Import rejected: an entry escapes the instance folder");
                    return -1;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                using var input = zipFile.GetInputStream(entry);
                using var output = new FileStream(target, FileMode.Create, FileAccess.Write);
                input.CopyTo(output);
                extracted++;
            }

            return extracted;
        }

        private static void ApplyImportedExtras(RobloxInstance instance, ExportManifest manifest)
        {
            // best-effort: the instance and its mods are the import;
            // extras failing to save must not roll that back
            if (manifest.AutoRestartOnCrash)
                InstanceLaunchService.SetAutoRestart(instance.Id, true);

            if (manifest.Preset is not null)
            {
                var preset = manifest.Preset;
                var createdPreset = InstanceLaunchService.CreatePreset(
                    preset.Name, preset.Channel, preset.Force, preset.Vng, preset.NoVng, preset.Quiet);

                // a name clash reuses the existing preset of that
                // name only when it means the same flags; otherwise
                // the import simply has no preset rather than a
                // silently different one
                if (createdPreset is null)
                {
                    createdPreset = InstanceLaunchService.LoadSnapshot().Presets.FirstOrDefault(p =>
                        String.Equals(p.Name, InstanceManager.SanitizeName(preset.Name), StringComparison.OrdinalIgnoreCase)
                        && String.Equals(p.Channel, (preset.Channel ?? String.Empty).Trim(), StringComparison.OrdinalIgnoreCase)
                        && p.Force == preset.Force && p.Vng == preset.Vng
                        && p.NoVng == preset.NoVng && p.Quiet == preset.Quiet);
                }

                if (createdPreset is not null)
                    InstanceLaunchService.AssignPreset(instance.Id, createdPreset.Id);
            }

            foreach (var mapping in manifest.PlaceMappings.Take(InstanceLaunchService.MaxPlaceMappings))
            {
                if (mapping.PlaceId > 0)
                    InstanceLaunchService.SetPlaceMapping(mapping.PlaceId, instance.Id, mapping.GameName);
            }
        }
    }
}
