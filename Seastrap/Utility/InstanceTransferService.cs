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
    /// like tokens are stripped, lock files are left behind, and
    /// every exported file is scanned for credential markers
    /// (a cookie pasted into a notes file must not ride along
    /// just because its file name looked harmless).
    ///
    /// Import treats the zip as untrusted (it may come from
    /// someone else): the archive is validated with ZipSafety
    /// first, then extracted entry by entry with containment
    /// checks and a cap on the bytes actually written (entry
    /// headers can lie about their size). Executable or script
    /// content is refused outright -- Modifications are copied
    /// into the Roblox version folder at launch, so a planted
    /// DLL would be code execution on the next launch -- and so
    /// are dangerous FastFlags in the imported ClientAppSettings.
    /// Any failure rolls the half-created instance back.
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
                || lower.Contains("apikey")
                || lower.Contains("api_key")
                || lower.Contains("session")
                || lower == ".env"
                || lower.StartsWith(".env.", StringComparison.Ordinal)
                || lower == "id_rsa"
                || lower == "id_ed25519"
                || lower.EndsWith(".lock", StringComparison.Ordinal)
                || lower.EndsWith(".pfx", StringComparison.Ordinal)
                || lower.EndsWith(".p12", StringComparison.Ordinal)
                || lower.EndsWith(".ppk", StringComparison.Ordinal)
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

        /// <summary>
        /// Extensions that must never arrive via an imported
        /// instance: Modifications are overlaid onto the Roblox
        /// version folder, so executables, libraries and scripts
        /// in there are a code-execution vector (DLL sideloading
        /// into the client, a replaced client executable, a
        /// shortcut/script the shell would interpret). The same
        /// list is applied on export so Tide never produces a zip
        /// its own import would refuse.
        /// </summary>
        private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".sys", ".com", ".scr", ".ocx", ".cpl",
            ".drv", ".efi", ".node", ".pyd", ".so", ".dylib",
            ".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js",
            ".jse", ".wsf", ".wsh", ".hta", ".msi", ".msp", ".jar",
            ".lnk", ".url", ".reg", ".inf", ".sh", ".py", ".rb",
            ".pl", ".php", ".aspx", ".xaml", ".application",
            ".appref-ms", ".gadget", ".sct", ".chm", ".ins", ".isp",
            ".lib", ".exp", ".obj"
        };

        private static bool IsExecutableFileName(string fileName) =>
            ExecutableExtensions.Contains(Path.GetExtension(fileName));

        /// <summary>
        /// True when the leading bytes are a Windows PE, an ELF
        /// binary or a script shebang, whatever the file name
        /// claims. Catches a renamed executable that the
        /// extension list alone would wave through.
        /// </summary>
        private static bool LooksExecutable(byte[] head, int length)
        {
            if (length >= 2 && head[0] == (byte)'M' && head[1] == (byte)'Z')
                return true;

            if (length >= 4 && head[0] == 0x7F && head[1] == (byte)'E'
                && head[2] == (byte)'L' && head[3] == (byte)'F')
                return true;

            if (length >= 2 && head[0] == (byte)'#' && head[1] == (byte)'!')
                return true;

            return false;
        }

        /// <summary>
        /// Credential markers scanned for in exported file
        /// contents. Names alone are not enough: the cookie
        /// warning banner, Tide's own secret setting names and
        /// GitHub token prefixes must not leave inside an
        /// innocuously named file.
        /// </summary>
        private static readonly string[] SecretContentMarkers =
        {
            ".ROBLOSECURITY", "WARNING:-DO-NOT-SHARE",
            "AutoUpdatePassword", "GithubApiToken",
            "VirusTotalApiKey", "IpGeolocationApiKey", "FluxerToken",
            "github_pat_", "ghp_", "gho_", "ghu_", "ghs_", "ghr_"
        };

        private static bool ContainsSecretMarker(byte[] buffer, int length)
        {
            // markers are ASCII; a Latin-1 view keeps byte offsets
            // exact without decoding (or allocating) the whole file
            string text = Encoding.Latin1.GetString(buffer, 0, length);
            return SecretContentMarkers.Any(marker =>
                text.Contains(marker, StringComparison.OrdinalIgnoreCase));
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
                        .Take(InstanceLaunchService.MaxPlaceMappings)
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

                // the destination must not be inside the folder being
                // exported: the zip would try to contain itself while
                // it is still being written
                string destinationFull = Path.GetFullPath(zipPath);
                string modsFull = Path.GetFullPath(modsRoot)
                    .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                if (destinationFull.StartsWith(modsFull, StringComparison.OrdinalIgnoreCase))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Instance export refused: destination is inside the instance Modifications folder");
                    return -1;
                }

                // stream to a temp file next to the destination and
                // move it into place only on success: mods can be far
                // too large to buffer in memory, and a failed export
                // must not destroy a previous zip at the destination
                string destinationDirectory = Path.GetDirectoryName(destinationFull) ?? String.Empty;
                Directory.CreateDirectory(destinationDirectory);
                string tempPath = Path.Combine(destinationDirectory,
                    ".tide-instance-" + Guid.NewGuid().ToString("N") + ".tmp");

                try
                {
                    using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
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

                                if (IsSecretLookingFileName(Path.GetFileName(file))
                                    || IsExecutableFileName(file)
                                    || IsExecutableContent(file))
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

                                    // abort the whole export rather than
                                    // silently dropping the file: the
                                    // user must learn a credential was
                                    // sitting in their Modifications
                                    if (!CopyScanningForSecrets(input, zipStream))
                                    {
                                        App.Logger.WriteLine(LOG_IDENT,
                                            "Instance export aborted: a mod file contains a credential marker");
                                        return -1;
                                    }
                                }

                                zipStream.CloseEntry();
                                written++;
                            }
                        }

                        zipStream.Finish();
                    }

                    File.Move(tempPath, destinationFull, overwrite: true);
                    tempPath = String.Empty;
                }
                finally
                {
                    if (!String.IsNullOrEmpty(tempPath))
                    {
                        try { File.Delete(tempPath); }
                        catch (Exception deleteEx)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Could not delete the temporary export file");
                            App.Logger.WriteException(LOG_IDENT, deleteEx);
                        }
                    }
                }

                App.Logger.WriteLine(LOG_IDENT, $"Exported instance {instance.Id}: {written} mod file(s), {skipped} skipped as secret-looking or executable");
                return written;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Instance export failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                return -1;
            }
        }

        private static bool IsExecutableContent(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                byte[] head = new byte[4];
                int read = stream.Read(head, 0, head.Length);
                return LooksExecutable(head, read);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Could not inspect a mod file before export; skipping it");
                App.Logger.WriteException(LOG_IDENT, ex);
                return true;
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
        /// Copies a file into the zip while scanning its contents
        /// for credential markers (with an overlap tail so a marker
        /// split across chunks is still seen). Returns false as
        /// soon as a marker is found; the caller aborts the export
        /// and discards the temp zip, so the partial entry that
        /// may already have been written never reaches the user.
        /// </summary>
        private static bool CopyScanningForSecrets(Stream input, Stream output)
        {
            byte[] buffer = new byte[81920];
            byte[] tail = Array.Empty<byte>();
            int read;

            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (tail.Length > 0)
                {
                    byte[] joined = new byte[tail.Length + read];
                    tail.CopyTo(joined, 0);
                    buffer.AsSpan(0, read).CopyTo(joined.AsSpan(tail.Length));

                    if (ContainsSecretMarker(joined, joined.Length))
                        return false;
                }
                else if (ContainsSecretMarker(buffer, read))
                {
                    return false;
                }

                output.Write(buffer, 0, read);

                int tailLength = Math.Min(64, read);
                tail = buffer.AsSpan(read - tailLength, tailLength).ToArray();
            }

            return true;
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
                if (new FileInfo(path).Length > MaxManifestBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT, "FastFlags file is oversized; exporting an empty set");
                    return Encoding.UTF8.GetBytes("{}");
                }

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
                            string? value = property.Value.ValueKind switch
                            {
                                JsonValueKind.String => property.Value.GetString(),
                                JsonValueKind.True => "True",
                                JsonValueKind.False => "False",
                                JsonValueKind.Number => property.Value.GetRawText(),
                                _ => null
                            };

                            // same shareability bar as a FastFlag
                            // share code: no credential-looking,
                            // endpoint or security-weakening flags
                            if (value is null
                                || IsSecretLookingFlagKey(property.Name)
                                || !FastFlagShareCode.IsShareableFlag(property.Name, value))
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

            // bounded by bytes actually read, not the size the
            // entry header claims
            byte[] buffer = new byte[81920];
            int read;

            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (memory.Length + read > MaxManifestBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Import rejected: instance manifest is oversized");
                    return null;
                }

                memory.Write(buffer, 0, read);
            }

            var manifest = JsonSerializer.Deserialize<ExportManifest>(memory.ToArray());

            if (manifest is null || manifest.FormatVersion != ManifestFormatVersion)
            {
                App.Logger.WriteLine(LOG_IDENT, "Import rejected: unsupported instance manifest format");
                return null;
            }

            manifest.Name ??= String.Empty;
            manifest.PinnedVersionGuid ??= String.Empty;
            manifest.PlaceMappings ??= new List<ExportedPlaceMapping>();

            if (manifest.PlaceMappings.Count > InstanceLaunchService.MaxPlaceMappings)
                manifest.PlaceMappings = manifest.PlaceMappings
                    .Take(InstanceLaunchService.MaxPlaceMappings).ToList();

            manifest.PlaceMappings.RemoveAll(mapping => mapping is null);

            foreach (var mapping in manifest.PlaceMappings)
            {
                mapping.GameName = InstanceManager.SanitizeName(mapping.GameName);
            }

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
                // trim the base so the suffix survives SanitizeName's
                // length cap: a max-length colliding name would
                // otherwise truncate back to itself forever
                string suffix = $" ({number++})";
                string trimmedBase = baseName.Length + suffix.Length > 64
                    ? baseName[..Math.Max(1, 64 - suffix.Length)].TrimEnd()
                    : baseName;
                candidate = InstanceManager.SanitizeName(trimmedBase + suffix);

                if (number > 10000)
                    candidate = InstanceManager.SanitizeName(
                        $"{trimmedBase} ({Guid.NewGuid().ToString("N")[..8]})");
            }

            return candidate;
        }

        /// <summary>
        /// Extracts Modifications/ entries under the new instance's
        /// folder. ZipSafety already rejected traversal names, but
        /// every target is still containment-checked here. The zip
        /// is untrusted, so unlike a plain unzip this also:
        /// - caps the bytes actually written, not the sizes the
        ///   entry headers claim (a lying header is a zip bomb);
        /// - refuses executable/script content by extension and by
        ///   magic bytes, because Modifications are overlaid onto
        ///   the Roblox version folder at launch;
        /// - refuses duplicate targets (including case variants,
        ///   which are the same file on Windows) and reserved
        ///   device names, instead of letting a later entry
        ///   silently replace an earlier checked one;
        /// - cleans the imported ClientAppSettings.json through
        ///   the same FastFlag shareability bar as an export, so
        ///   an imported instance cannot plant endpoint or
        ///   security-weakening flags;
        /// - skips secret-looking file names, as on export.
        /// Returns the file count, or -1 on failure (the caller
        /// rolls the whole instance back).
        /// </summary>
        private static int ExtractModifications(ZipFile zipFile, string modsRoot)
        {
            string rootFullPath = Path.GetFullPath(modsRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalWritten = 0;
            int extracted = 0;

            foreach (ZipEntry entry in zipFile)
            {
                if (entry.IsDirectory)
                    continue;

                string entryName = entry.Name.Replace('\\', '/');

                if (!entryName.StartsWith(ModificationsPrefix, StringComparison.Ordinal))
                    continue;

                string relative = entryName[ModificationsPrefix.Length..];

                if (String.IsNullOrEmpty(relative))
                    continue;

                string fileName = Path.GetFileName(relative);

                if (IsSecretLookingFileName(fileName))
                    continue;

                if (IsExecutableFileName(fileName)
                    || relative.Split('/').Any(segment => IsReservedDeviceName(segment)))
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        "Import rejected: the zip contains executable, script or reserved-name content");
                    return -1;
                }

                string target = Path.GetFullPath(Path.Combine(modsRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

                if (!target.StartsWith(rootFullPath, StringComparison.OrdinalIgnoreCase))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Import rejected: an entry escapes the instance folder");
                    return -1;
                }

                if (!seenTargets.Add(target) || File.Exists(target) || Directory.Exists(target))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Import rejected: duplicate entry for the same file");
                    return -1;
                }

                string? directory = Path.GetDirectoryName(target);
                Directory.CreateDirectory(directory!);

                // a pre-planted junction/symlink inside the fresh
                // instance folder must not redirect the write out
                if (HasReparsePointBetween(rootFullPath, directory!))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Import rejected: a folder inside the instance is a link");
                    return -1;
                }

                bool isFastFlags = String.Equals(relative,
                    "ClientSettings/ClientAppSettings.json", StringComparison.OrdinalIgnoreCase);

                using var input = zipFile.GetInputStream(entry);

                if (isFastFlags)
                {
                    byte[]? cleaned = CleanImportedFastFlags(input);

                    if (cleaned is null)
                        return -1;

                    totalWritten += cleaned.Length;

                    if (totalWritten > MaxTotalUncompressedBytes)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Import rejected: extracted size exceeds the limit");
                        return -1;
                    }

                    using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                    output.Write(cleaned, 0, cleaned.Length);
                    extracted++;
                    continue;
                }

                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                {
                    byte[] buffer = new byte[81920];
                    bool firstChunk = true;
                    int read;

                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (firstChunk && LooksExecutable(buffer, read))
                        {
                            App.Logger.WriteLine(LOG_IDENT,
                                "Import rejected: an entry is executable content under a harmless name");
                            return -1;
                        }

                        firstChunk = false;
                        totalWritten += read;

                        if (totalWritten > MaxTotalUncompressedBytes)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Import rejected: extracted size exceeds the limit");
                            return -1;
                        }

                        output.Write(buffer, 0, read);
                    }
                }

                extracted++;
            }

            return extracted;
        }

        private static bool IsReservedDeviceName(string segment)
        {
            string name = Path.GetFileNameWithoutExtension(segment).ToUpperInvariant();
            return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
                || (name.Length == 4
                    && (name.StartsWith("COM", StringComparison.Ordinal)
                        || name.StartsWith("LPT", StringComparison.Ordinal))
                    && name[3] is >= '0' and <= '9');
        }

        private static bool HasReparsePointBetween(string rootFullPath, string directory)
        {
            string root = rootFullPath.TrimEnd(Path.DirectorySeparatorChar);
            string current = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar);

            while (true)
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return true;

                if (String.Equals(current, root, StringComparison.OrdinalIgnoreCase))
                    return false;

                string? parent = Path.GetDirectoryName(current);

                // walked past the root without meeting it: the
                // directory was never inside the instance folder
                if (parent is null || current.Length <= root.Length)
                    return true;

                current = parent.TrimEnd(Path.DirectorySeparatorChar);
            }
        }

        /// <summary>
        /// The imported ClientAppSettings.json reduced to shareable
        /// flags only (same bar as export/share codes), or null
        /// when it is oversized or unparseable -- an unparseable
        /// flags file is refused rather than copied verbatim,
        /// because verbatim is exactly what could hide a
        /// credential or an endpoint flag.
        /// </summary>
        private static byte[]? CleanImportedFastFlags(Stream input)
        {
            using var memory = new MemoryStream();
            byte[] buffer = new byte[81920];
            int read;

            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (memory.Length + read > MaxManifestBytes)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Import rejected: imported FastFlags file is oversized");
                    return null;
                }

                memory.Write(buffer, 0, read);
            }

            try
            {
                using var document = JsonDocument.Parse(memory.ToArray());
                using var output = new MemoryStream();
                using (var writer = new Utf8JsonWriter(output))
                {
                    writer.WriteStartObject();

                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                        foreach (var property in document.RootElement.EnumerateObject())
                        {
                            string? value = property.Value.ValueKind switch
                            {
                                JsonValueKind.String => property.Value.GetString(),
                                JsonValueKind.True => "True",
                                JsonValueKind.False => "False",
                                JsonValueKind.Number => property.Value.GetRawText(),
                                _ => null
                            };

                            if (value is null || !seen.Add(property.Name)
                                || IsSecretLookingFlagKey(property.Name)
                                || !FastFlagShareCode.IsShareableFlag(property.Name, value))
                                continue;

                            property.WriteTo(writer);
                        }
                    }

                    writer.WriteEndObject();
                }

                return output.ToArray();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Import rejected: imported FastFlags file does not parse");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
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
                if (mapping.PlaceId <= 0)
                    continue;

                // never steal a place that already auto-selects
                // another instance: a crafted import must not
                // redirect launches of a game the user already
                // mapped into the imported environment
                string? existing = InstanceLaunchService.GetMappedInstanceId(mapping.PlaceId);

                if (!String.IsNullOrEmpty(existing)
                    && !String.Equals(existing, instance.Id, StringComparison.OrdinalIgnoreCase))
                {
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Kept the existing instance mapping for place {mapping.PlaceId}");
                    continue;
                }

                InstanceLaunchService.SetPlaceMapping(mapping.PlaceId, instance.Id, mapping.GameName);
            }
        }
    }
}
