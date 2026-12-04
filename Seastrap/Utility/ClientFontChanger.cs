using FontFamilyJson = Seastrap.Models.FontFamily;

namespace Seastrap.Utility
{
    /// <summary>
    /// Replaces the font files of a Roblox version folder with the font the
    /// user picked in Tide's settings (Settings.ClientFontFamilyName).
    ///
    /// The files to replace are the ones referenced by the primary font
    /// families (Builder, GothamSSm, Montserrat) in content\fonts\families;
    /// if none of those can be read, every font file directly under
    /// content\fonts is replaced instead. The original files are backed up
    /// to a "fonts-backup-tide" folder inside content\fonts before the first
    /// modification, and are never overwritten once backed up.
    ///
    /// This is applied by the bootstrapper on every launch (see
    /// Bootstrapper.ApplyModifications), so it re-applies automatically
    /// after Roblox updates install a fresh version folder. All failures are
    /// caught and logged; applying the font must never block a launch.
    /// </summary>
    public static class ClientFontChanger
    {
        public const string BackupFolderName = "fonts-backup-tide";

        private static readonly string[] PriorityFamilyNames = { "Builder", "GothamSSm", "Montserrat" };

        // filenames containing one of these are treated as bold-ish targets
        private static readonly string[] BoldTokens = { "Bold", "700", "Black", "Heavy" };

        // the legacy custom font mod (Paths.CustomFont) points every family
        // at this file; leave it alone so the two features do not fight
        private const string LegacyCustomFontFileName = "CustomFont.ttf";

        /// <summary>
        /// Apply the configured client font to a version folder. Honours the
        /// ClientFontEnabled setting. Never throws.
        /// </summary>
        public static void Apply(string versionDirectory)
        {
            const string LOG_IDENT = "ClientFontChanger::Apply";

            try
            {
                if (!App.Settings.Prop.ClientFontEnabled)
                    return;

                string familyName = App.Settings.Prop.ClientFontFamilyName;

                if (String.IsNullOrWhiteSpace(familyName))
                {
                    App.Logger.WriteLine(LOG_IDENT, "Client font is enabled but no family is selected, skipping");
                    return;
                }

                var fontFiles = FontHelper.ResolveFontFiles(familyName);

                if (fontFiles is null)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not resolve font files for '{familyName}', skipping");
                    return;
                }

                string fontsFolder = Path.Combine(versionDirectory, "content", "fonts");

                if (!Directory.Exists(fontsFolder))
                {
                    App.Logger.WriteLine(LOG_IDENT, $"No fonts folder found in {versionDirectory}, skipping");
                    return;
                }

                var targets = CollectTargetFiles(fontsFolder);

                if (targets.Count == 0)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"No font files to replace in {fontsFolder}, skipping");
                    return;
                }

                string backupFolder = Path.Combine(fontsFolder, BackupFolderName);

                Directory.CreateDirectory(backupFolder);

                // back up the originals first; never overwrite an existing backup
                foreach (string target in targets)
                {
                    string backupPath = Path.Combine(backupFolder, Path.GetFileName(target));

                    if (!File.Exists(backupPath))
                    {
                        File.Copy(target, backupPath);
                        App.Logger.WriteLine(LOG_IDENT, $"Backed up {Path.GetFileName(target)}");
                    }
                }

                foreach (string target in targets)
                {
                    string source = IsBoldTarget(target) && fontFiles.BoldFilePath is not null
                        ? fontFiles.BoldFilePath
                        : fontFiles.RegularFilePath;

                    Filesystem.AssertReadOnly(target);
                    File.Copy(source, target, true);

                    App.Logger.WriteLine(LOG_IDENT, $"Replaced {Path.GetFileName(target)} with {Path.GetFileName(source)}");
                }

                App.Logger.WriteLine(LOG_IDENT, $"Applied font '{familyName}' to {targets.Count} file(s) in {versionDirectory}");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to apply the client font");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Copy the backed-up original fonts of a version folder back and
        /// remove the backup. Returns false when there is nothing to restore.
        /// </summary>
        public static bool Restore(string versionDirectory)
        {
            const string LOG_IDENT = "ClientFontChanger::Restore";

            try
            {
                string fontsFolder = Path.Combine(versionDirectory, "content", "fonts");
                string backupFolder = Path.Combine(fontsFolder, BackupFolderName);

                if (!Directory.Exists(backupFolder))
                    return false;

                foreach (string backupFile in Directory.GetFiles(backupFolder))
                {
                    string target = Path.Combine(fontsFolder, Path.GetFileName(backupFile));

                    Filesystem.AssertReadOnly(target);
                    File.Copy(backupFile, target, true);

                    App.Logger.WriteLine(LOG_IDENT, $"Restored {Path.GetFileName(backupFile)}");
                }

                Directory.Delete(backupFolder, true);

                App.Logger.WriteLine(LOG_IDENT, $"Restored the original fonts in {versionDirectory}");

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to restore the original fonts");
                App.Logger.WriteException(LOG_IDENT, ex);

                return false;
            }
        }

        /// <summary>
        /// Restore the original fonts for the currently installed Player and
        /// Studio version folders, if they have a backup. Returns true if
        /// anything was restored.
        /// </summary>
        public static bool RestoreInstalled()
        {
            bool restored = false;

            foreach (var state in new[] { App.PlayerState, App.StudioState })
            {
                if (!state.IsSaved)
                    continue;

                string versionGuid = state.Prop.VersionGuid;

                if (String.IsNullOrEmpty(versionGuid))
                    continue;

                string versionDirectory = Path.Combine(Paths.Versions, versionGuid);

                if (Directory.Exists(versionDirectory) && Restore(versionDirectory))
                    restored = true;
            }

            return restored;
        }

        private static List<string> CollectTargetFiles(string fontsFolder)
        {
            const string LOG_IDENT = "ClientFontChanger::CollectTargetFiles";

            var targets = new List<string>();

            string familiesFolder = Path.Combine(fontsFolder, "families");

            if (Directory.Exists(familiesFolder))
            {
                foreach (string familyName in PriorityFamilyNames)
                {
                    string jsonPath = Path.Combine(familiesFolder, $"{familyName}.json");

                    if (!File.Exists(jsonPath))
                        continue;

                    FontFamilyJson? familyData = null;

                    try
                    {
                        familyData = JsonSerializer.Deserialize<FontFamilyJson>(File.ReadAllText(jsonPath));
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to read {jsonPath}");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }

                    if (familyData?.Faces is null)
                        continue;

                    foreach (var face in familyData.Faces)
                    {
                        if (String.IsNullOrEmpty(face.AssetId))
                            continue;

                        // asset ids look like "rbxasset://fonts/<filename>"
                        string fileName = face.AssetId.Split('/').Last();

                        if (!fileName.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase)
                            && !fileName.EndsWith(".otf", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (String.Equals(fileName, LegacyCustomFontFileName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string candidate = Path.Combine(fontsFolder, fileName);

                        if (File.Exists(candidate) && !targets.Contains(candidate))
                            targets.Add(candidate);
                    }
                }
            }

            if (targets.Count == 0)
            {
                // fall back to every font file directly under content\fonts
                // (the backup folder is a subfolder, so it is not picked up)
                foreach (string file in Directory.GetFiles(fontsFolder, "*.ttf").Concat(Directory.GetFiles(fontsFolder, "*.otf")))
                {
                    if (!String.Equals(Path.GetFileName(file), LegacyCustomFontFileName, StringComparison.OrdinalIgnoreCase))
                        targets.Add(file);
                }
            }

            return targets;
        }

        private static bool IsBoldTarget(string filePath)
        {
            string fileName = Path.GetFileName(filePath);

            return BoldTokens.Any(x => fileName.Contains(x, StringComparison.OrdinalIgnoreCase));
        }
    }
}
