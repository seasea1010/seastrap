using System.Text.Json.Nodes;

namespace Seastrap.Utility
{
    /// <summary>
    /// Generational (rotating) backups of the Tide settings, plus the
    /// settings diff used before any restore. Every backup file is
    /// built by <see cref="SettingsTransfer.BuildExportObject"/>, so
    /// the same allowlist that protects exports and Gist sync applies
    /// here: the auto-update password, GitHub / ipgeolocation /
    /// VirusTotal keys, unknown fields from a newer build and account
    /// cookies (which are not part of Settings at all) never reach a
    /// backup file. Restores go through
    /// <see cref="SettingsTransfer.PrepareImport"/>, so preserved
    /// secrets on this machine are never overwritten either.
    ///
    /// Backups live in Paths.Base\SettingsBackups and are named
    /// tide-settings-yyyyMMdd-HHmmss-fff-&lt;reason&gt;.json. The same
    /// naming is used for copies written to a user-chosen folder
    /// (item 74), so a synced folder (OneDrive / Google Drive desktop
    /// client) can carry them without Tide talking to any cloud API.
    /// </summary>
    public static class SettingsBackupService
    {
        private const string LOG_IDENT = "SettingsBackupService";

        public const string FilePrefix = "tide-settings-";

        // a settings export is a few KB; refuse anything absurd when
        // listing/restoring from a folder other programs also write to
        private const long MaxBackupFileBytes = 5 * 1024 * 1024;

        private static readonly object IoLock = new();

        private static readonly Regex BackupFileNamePattern = new(
            @"^tide-settings-\d{8}-\d{6}-\d{3}-[a-z0-9-]+\.json$",
            RegexOptions.IgnoreCase);

        public sealed class BackupEntry
        {
            public string Path { get; }
            public string FileName { get; }
            public DateTime LastWriteLocal { get; }
            public long SizeBytes { get; }

            public BackupEntry(string path)
            {
                Path = path;
                FileName = System.IO.Path.GetFileName(path);
                var info = new FileInfo(path);
                LastWriteLocal = info.LastWriteTime;
                SizeBytes = info.Exists ? info.Length : 0;
            }

            public string Display =>
                $"{LastWriteLocal:yyyy-MM-dd HH:mm:ss}  ({SizeBytes / 1024.0:0.0} KB)  {FileName}";
        }

        public sealed class DiffEntry
        {
            public string Key { get; }
            public string Current { get; }
            public string Other { get; }

            public DiffEntry(string key, string current, string other)
            {
                Key = key;
                Current = current;
                Other = other;
            }

            public string Display => $"{Key}: {Current}  ->  {Other}";
        }

        public static string BackupDirectory =>
            Path.Combine(Paths.Base, "SettingsBackups");

        private static string SanitizeReason(string? reason)
        {
            if (String.IsNullOrWhiteSpace(reason))
                return "manual";

            var chars = reason.Trim().ToLowerInvariant()
                .Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
                .Take(24)
                .ToArray();

            return chars.Length == 0 ? "manual" : new string(chars);
        }

        private static string NewBackupFileName(string reason) =>
            $"{FilePrefix}{DateTime.Now:yyyyMMdd-HHmmss-fff}-{SanitizeReason(reason)}.json";

        /// <summary>
        /// Canonical form for change detection: the export object
        /// without its timestamp, so two exports of identical settings
        /// compare equal.
        /// </summary>
        private static string CanonicalJson(JsonObject node)
        {
            // clone through a serialise/parse round-trip so the
            // caller's node is never mutated
            var copy = (JsonObject)JsonNode.Parse(node.ToJsonString())!;
            copy.Remove(SettingsTransfer.ExportedAtKey);
            return copy.ToJsonString();
        }

        /// <summary>
        /// Write a new generational backup of the current settings.
        /// Unless <paramref name="force"/> is set, a backup identical
        /// to the newest existing one is skipped (returns null), so
        /// opening the settings window repeatedly does not churn the
        /// generations. Older generations beyond the configured keep
        /// count are pruned after a successful write.
        /// </summary>
        public static string? CreateBackup(string reason, bool force = false)
        {
            lock (IoLock)
            {
                try
                {
                    Directory.CreateDirectory(BackupDirectory);

                    var node = SettingsTransfer.BuildExportObject(App.Settings.Prop);

                    if (!force)
                    {
                        string? latest = ListBackups(BackupDirectory).FirstOrDefault()?.Path;

                        if (latest is not null && TryReadBackup(latest, out var latestNode)
                            && CanonicalJson(latestNode!) == CanonicalJson(node))
                        {
                            App.Logger.WriteLine(LOG_IDENT, "Settings unchanged since the newest backup; skipping");
                            return null;
                        }
                    }

                    string path = WriteBackupFile(BackupDirectory, reason, node);
                    Prune(BackupDirectory, App.Settings.Prop.SettingsBackupKeepCount);
                    App.Logger.WriteLine(LOG_IDENT, $"Wrote settings backup '{Path.GetFileName(path)}' ({SanitizeReason(reason)})");
                    return path;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to create a settings backup");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return null;
                }
            }
        }

        /// <summary>
        /// Automatic backup taken when the settings window opens, if
        /// the user left it enabled. Change-deduped like
        /// <see cref="CreateBackup"/>.
        /// </summary>
        public static void CreateAutoBackupIfEnabled()
        {
            if (App.Settings.Prop.SettingsBackupAutoEnabled)
                CreateBackup("auto");
        }

        private static string WriteBackupFile(string directory, string reason, JsonObject node)
        {
            Directory.CreateDirectory(directory);

            string finalPath = Path.Combine(directory, NewBackupFileName(reason));

            // two backups inside the same millisecond (restore taking
            // a pre-backup right after a manual one) must not collide
            for (int i = 2; File.Exists(finalPath) && i < 100; i++)
            {
                string name = NewBackupFileName(reason);
                finalPath = Path.Combine(directory,
                    name[..^".json".Length] + $"-{i}.json");
            }

            // write-then-move so a crash mid-write never leaves a
            // truncated file that looks like a usable generation.
            // The temp name is unpredictable and created with
            // CreateNew: in a synced/shared folder a pre-planted
            // symlink at a predictable temp path would otherwise
            // redirect the write onto an arbitrary file.
            string tempPath = Path.Combine(directory,
                ".tide-settings-" + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
                {
                    using (var writer = new StreamWriter(stream, leaveOpen: true))
                    {
                        writer.Write(node.ToJsonString(
                            new JsonSerializerOptions { WriteIndented = true }));
                        writer.Flush();
                    }

                    // flush to disk before the move, like JsonManager:
                    // a power loss must not leave a present-but-empty
                    // generation that looks usable
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, finalPath, overwrite: false);
                tempPath = String.Empty;
                return finalPath;
            }
            finally
            {
                if (!String.IsNullOrEmpty(tempPath))
                {
                    try { File.Delete(tempPath); }
                    catch (Exception deleteEx)
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Could not delete the temporary backup file");
                        App.Logger.WriteException(LOG_IDENT, deleteEx);
                    }
                }
            }
        }

        public static IReadOnlyList<BackupEntry> ListBackups(string? directory = null)
        {
            directory ??= BackupDirectory;

            try
            {
                if (!Directory.Exists(directory))
                    return Array.Empty<BackupEntry>();

                return Directory.GetFiles(directory, FilePrefix + "*.json")
                    // only files this service wrote (timestamp + reason
                    // suffix): a settings export the user saved into
                    // the same folder must never be listed as a
                    // generation or pruned away
                    .Where(path => BackupFileNamePattern.IsMatch(Path.GetFileName(path)))
                    // a symlink/junction planted in a synced folder
                    // must not be listed, restored through, or
                    // pruned: only real files this service wrote
                    .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    .Select(path => new BackupEntry(path))
                    .Where(entry => entry.SizeBytes is > 0 and <= MaxBackupFileBytes)
                    .OrderByDescending(entry => entry.LastWriteLocal)
                    .ThenByDescending(entry => entry.FileName, StringComparer.Ordinal)
                    .ToList();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to list settings backups in '{directory}'");
                App.Logger.WriteException(LOG_IDENT, ex);
                return Array.Empty<BackupEntry>();
            }
        }

        private static void Prune(string directory, int keepCount)
        {
            keepCount = Math.Clamp(keepCount, 1, 50);

            foreach (var entry in ListBackups(directory).Skip(keepCount))
            {
                try
                {
                    File.Delete(entry.Path);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to prune old backup '{entry.FileName}'");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        public static bool DeleteBackup(string path)
        {
            lock (IoLock)
            {
                try
                {
                    // only ever delete our own backup files inside the
                    // backup directory, never an arbitrary path a
                    // caller (or a crafted list entry) hands us
                    string full = Path.GetFullPath(path);
                    string root = Path.GetFullPath(BackupDirectory);

                    if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                        || !BackupFileNamePattern.IsMatch(Path.GetFileName(full)))
                    {
                        App.Logger.WriteLine(LOG_IDENT, "Refused to delete a file outside the settings backup directory");
                        return false;
                    }

                    File.Delete(full);
                    return true;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to delete a settings backup");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return false;
                }
            }
        }

        public static bool TryReadBackup(string path, out JsonObject? node)
        {
            node = null;

            try
            {
                var info = new FileInfo(path);

                if (!info.Exists || info.Length > MaxBackupFileBytes)
                    return false;

                node = SettingsTransfer.ReadSettingsFile(path);
                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to read settings backup '{Path.GetFileName(path)}'");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        /// <summary>
        /// Diff the current settings against another settings object
        /// (a backup, a profile, a folder copy). Both sides are
        /// compared through the export allowlist shape, so secret keys
        /// are absent; defensively, any key that still looks like a
        /// secret is masked, and CustomIntegrations are compared by
        /// name and location only, because launch arguments can
        /// carry secrets but the program being launched must be
        /// visible before a restore is confirmed.
        /// </summary>
        public static IReadOnlyList<DiffEntry> DiffAgainst(JsonObject other)
        {
            var current = SettingsTransfer.BuildExportObject(App.Settings.Prop);
            return Diff(current, other);
        }

        public static IReadOnlyList<DiffEntry> Diff(JsonObject current, JsonObject other)
        {
            var entries = new List<DiffEntry>();

            var keys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string key in current.Select(x => x.Key))
                keys.Add(key);
            foreach (string key in other.Select(x => x.Key))
                keys.Add(key);

            keys.Remove(SettingsTransfer.ExportMarkerKey);
            keys.Remove(SettingsTransfer.ExportedAtKey);

            foreach (string key in keys)
            {
                string currentText = DescribeValue(key, current[key]);
                string otherText = DescribeValue(key, other[key]);

                if (!String.Equals(currentText, otherText, StringComparison.Ordinal))
                    entries.Add(new DiffEntry(key, currentText, otherText));
            }

            return entries;
        }

        private static bool LooksSecret(string key) =>
            key.Contains("Password", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Token", StringComparison.OrdinalIgnoreCase)
            || key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Cookie", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Secret", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Credential", StringComparison.OrdinalIgnoreCase)
            || key.Contains("Auth", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("Key", StringComparison.OrdinalIgnoreCase);

        private static string DescribeValue(string key, JsonNode? node)
        {
            if (node is null)
                return "(none)";

            if (LooksSecret(key))
                return "•••";

            if (key == nameof(Settings.CustomIntegrations) && node is JsonArray integrations)
            {
                // Integrations are programs Tide launches, so the
                // restore confirmation is only informed if the diff
                // names them and where they point. Launch arguments
                // stay hidden: they can carry secrets.
                var parts = integrations.Take(8).Select(entry =>
                {
                    if (entry is not JsonObject obj)
                        return "(invalid)";

                    string name = obj[nameof(CustomIntegration.Name)] is JsonValue nameValue
                        && nameValue.TryGetValue<string>(out string nameText) ? nameText : String.Empty;
                    string location = obj[nameof(CustomIntegration.Location)] is JsonValue locationValue
                        && locationValue.TryGetValue<string>(out string locationText) ? locationText : String.Empty;
                    return String.IsNullOrEmpty(name) ? location : $"{name} -> {location}";
                });

                string summary = String.Join("; ", parts);

                if (integrations.Count > 8)
                    summary += $"; (+{integrations.Count - 8} more)";

                string clean = SanitizeForDisplay(summary);
                return clean.Length > 512 ? clean[..509] + "..." : clean;
            }

            string text = node switch
            {
                JsonArray array => String.Join(", ", array.Select(x => x?.ToJsonString() ?? "null")),
                _ => node.ToJsonString()
            };

            text = SanitizeForDisplay(text);

            return text.Length > 120 ? text[..117] + "..." : text;
        }

        /// <summary>
        /// One-line, spoof-resistant rendering for the diff: control
        /// characters and bidi/zero-width format characters from a
        /// crafted backup must not be able to fake extra diff lines
        /// or make one value look like another.
        /// </summary>
        private static string SanitizeForDisplay(string text)
        {
            var chars = text.Select(c =>
                Char.IsControl(c)
                || c is '\u200B' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF'
                || c is >= '\u202A' and <= '\u202E'
                || c is >= '\u2066' and <= '\u2069'
                    ? ' '
                    : c).ToArray();

            return new string(chars).Trim();
        }

        /// <summary>
        /// Restore a backup/profile/folder object onto the live
        /// settings: a pre-restore generational backup is taken
        /// first, then the object goes through the exact import
        /// validation (secrets preserved) and the normal save path.
        /// Returns false (applying nothing) when the object cannot be
        /// prepared; throws nothing.
        /// </summary>
        public static bool ApplySettingsObject(JsonObject node, string reason,
            out int importedCount, out int skippedCount)
        {
            importedCount = 0;
            skippedCount = 0;

            SettingsTransfer.ImportPlan plan;

            try
            {
                plan = SettingsTransfer.PrepareImport(node, App.Settings.Prop);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to prepare a settings restore");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }

            importedCount = plan.ImportedKeys.Count;
            skippedCount = plan.SkippedKeys.Count;

            if (plan.ImportedKeys.Count == 0)
                return false;

            // This path cannot ask the user (backup/profile restore,
            // scheduled profile switches), so a changed custom
            // integration list is never applied here: PrepareImport
            // held it back and the merged settings keep the current
            // integrations. Counted as skipped and logged by count
            // only, never silently dropped. Restoring integrations
            // goes through the settings import, which shows every
            // executable and its arguments for confirmation.
            if (plan.HasPendingCustomIntegrations)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    $"Restore carries {plan.PendingCustomIntegrations.Count} custom integration(s) differing from the current list; not applied without the import confirmation dialog");
                skippedCount++;
            }

            // the state being replaced becomes the newest generation,
            // so a restore is itself undoable. If that backup cannot
            // be written, refuse the restore instead of applying it
            // with no way back.
            if (CreateBackup("pre-" + SanitizeReason(reason), force: true) is null)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    "Settings restore refused: the pre-restore backup could not be written");
                return false;
            }

            try
            {
                SettingsTransfer.ApplyTo(App.Settings.Prop, plan.Merged);
                App.Settings.Save();
                return App.Settings.LastSaveSucceeded;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply a settings restore");
                App.Logger.WriteException(LOG_IDENT, ex);
                return false;
            }
        }

        public static bool RestoreBackup(string path, out int importedCount, out int skippedCount)
        {
            importedCount = 0;
            skippedCount = 0;

            return TryReadBackup(path, out var node)
                && ApplySettingsObject(node!, "restore", out importedCount, out skippedCount);
        }

        // ---- item 74: extra destinations (user-chosen / synced folder)

        /// <summary>
        /// Write the current settings (export allowlist, secret-free)
        /// as a new generational file in a user-chosen folder and
        /// prune that folder to the configured keep count. This is
        /// how OneDrive / Google Drive are supported: Tide writes
        /// into the folder their desktop client syncs; Tide itself
        /// holds no cloud credentials and calls no cloud API.
        /// </summary>
        public static string? BackupToFolder(string folder)
        {
            lock (IoLock)
            {
                try
                {
                    if (String.IsNullOrWhiteSpace(folder))
                        return null;

                    // pruning deletes old generations from this
                    // folder, so it must never be a drive root or a
                    // Windows system folder (an imported settings
                    // file can point the folder at any existing
                    // directory; the user still has to press the
                    // button, but the blast radius stays bounded)
                    string fullFolder = Path.GetFullPath(folder)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    string? folderRoot = Path.GetPathRoot(fullFolder);

                    if (String.IsNullOrEmpty(fullFolder)
                        || String.Equals(fullFolder, folderRoot?.TrimEnd(
                            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                            StringComparison.OrdinalIgnoreCase)
                        || IsSystemFolder(fullFolder))
                    {
                        App.Logger.WriteLine(LOG_IDENT,
                            "Refused to write settings backups into a drive root or system folder");
                        return null;
                    }

                    var node = SettingsTransfer.BuildExportObject(App.Settings.Prop);
                    string path = WriteBackupFile(folder, "folder", node);
                    Prune(folder, App.Settings.Prop.SettingsBackupKeepCount);
                    App.Logger.WriteLine(LOG_IDENT, $"Wrote settings backup to a chosen folder as '{Path.GetFileName(path)}'");
                    return path;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to write a settings backup to the chosen folder");
                    App.Logger.WriteException(LOG_IDENT, ex);
                    return null;
                }
            }
        }

        private static bool IsSystemFolder(string fullFolder)
        {
            foreach (var folder in new[]
            {
                Environment.SpecialFolder.Windows,
                Environment.SpecialFolder.System,
                Environment.SpecialFolder.ProgramFiles,
                Environment.SpecialFolder.ProgramFilesX86
            })
            {
                string path = Environment.GetFolderPath(folder);

                if (!String.IsNullOrEmpty(path)
                    && (String.Equals(fullFolder, path, StringComparison.OrdinalIgnoreCase)
                        || fullFolder.StartsWith(path + Path.DirectorySeparatorChar,
                            StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Candidate local sync folders for well-known cloud drives,
        /// only those that actually exist on this machine. Detection
        /// is by the environment variables / well-known folder names
        /// the sync clients themselves use; nothing is probed over
        /// the network.
        /// </summary>
        public static IReadOnlyList<(string Label, string Path)> DetectSyncFolders()
        {
            var found = new List<(string, string)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string label, string? path)
            {
                if (String.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
                    return;

                string full = Path.GetFullPath(path);

                if (seen.Add(full))
                    found.Add((label, full));
            }

            // OneDrive publishes its root(s) through environment variables
            Add("OneDrive", Environment.GetEnvironmentVariable("OneDrive"));
            Add("OneDrive", Environment.GetEnvironmentVariable("OneDriveConsumer"));
            Add("OneDrive", Environment.GetEnvironmentVariable("OneDriveCommercial"));

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            Add("OneDrive", Path.Combine(profile, "OneDrive"));

            // Google Drive for desktop: a mirrored folder under the
            // profile, or a virtual drive letter holding "My Drive"
            Add("Google Drive", Path.Combine(profile, "Google Drive"));
            Add("Google Drive", Path.Combine(profile, "My Drive"));

            foreach (string drive in new[] { "G:\\", "H:\\" })
                Add("Google Drive", Path.Combine(drive, "My Drive"));

            return found;
        }
    }
}
