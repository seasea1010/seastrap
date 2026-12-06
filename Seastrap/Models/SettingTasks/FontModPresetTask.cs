using Seastrap.Models.SettingTasks.Base;

namespace Seastrap.Models.SettingTasks
{
    public class FontModPresetTask : StringBaseTask
    {
        /// <summary>
        /// Optional path of a bold (700) font file to apply alongside the
        /// regular font in <see cref="StringBaseTask.NewState"/>. Set by
        /// the Google Fonts path, which downloads both weights; local file
        /// picks leave this null and get no separate bold file.
        /// </summary>
        public string? BoldSourcePath { get; set; }

        public string? GetFileHash()
        {
            string? appliedFont = Paths.GetAppliedCustomFont();

            if (appliedFont is null)
                return null;

            using var fileStream = File.OpenRead(appliedFont);
            return MD5Hash.FromStream(fileStream);
        }

        public FontModPresetTask() : base("ModPreset", "TextFont")
        {
            string? appliedFont = Paths.GetAppliedCustomFont();

            if (appliedFont is not null)
                OriginalState = appliedFont;
        }

        public override void Execute()
        {
            const string LOG_IDENT = "FontModPresetTask::Execute";

            // a source that existed when the preset was chosen may be gone
            // by the time it is applied (deleted download, unplugged
            // drive): never let that delete the currently applied font or
            // mark the task applied with a font that does not exist
            if (!String.IsNullOrEmpty(NewState) && !File.Exists(NewState))
            {
                App.Logger.WriteLine(LOG_IDENT, $"The font file '{NewState}' no longer exists, leaving the applied font unchanged");
                return;
            }

            string? regularTarget = null;
            string? boldTarget = null;

            if (!String.IsNullOrEmpty(NewState))
            {
                // keep the source's real extension: a .otf font must be
                // applied as CustomFont.otf, not renamed to .ttf
                regularTarget = Paths.GetCustomFontPath(Path.GetExtension(NewState));

                if (!String.IsNullOrEmpty(BoldSourcePath) && File.Exists(BoldSourcePath))
                    boldTarget = Paths.GetCustomFontPath(Path.GetExtension(BoldSourcePath), bold: true);
            }

            // stage the new files under temp names in the same folder
            // first: if a copy fails midway, the currently applied font is
            // still fully in place, which delete-first-then-copy would
            // not leave behind
            string? stagedRegular = null;
            string? stagedBold = null;

            try
            {
                Directory.CreateDirectory(Paths.CustomFontsFolder);

                if (regularTarget is not null && !String.Equals(NewState, regularTarget, StringComparison.InvariantCultureIgnoreCase))
                {
                    stagedRegular = regularTarget + ".tmp";
                    File.Copy(NewState, stagedRegular, true);
                }

                if (boldTarget is not null && !String.Equals(BoldSourcePath, boldTarget, StringComparison.InvariantCultureIgnoreCase))
                {
                    stagedBold = boldTarget + ".tmp";
                    File.Copy(BoldSourcePath!, stagedBold, true);
                }
            }
            catch
            {
                try { if (stagedRegular is not null) File.Delete(stagedRegular); } catch { }
                try { if (stagedBold is not null) File.Delete(stagedBold); } catch { }
                throw;
            }

            // move every previously applied font file (regular and bold,
            // both extensions) aside as a backup instead of deleting it,
            // so exactly the new set remains on success and the old set
            // can be restored if a move into place fails; with an empty
            // state this removes all of them (restore). a target that is
            // its own source (the task pointing at the already-applied
            // file) is kept in place and needs no backup.
            var backups = new List<(string OriginalPath, string BackupPath)>();
            var placedTargets = new List<string>();

            try
            {
                foreach (string path in Paths.AllCustomFontPaths)
                {
                    string? keepPath = null;

                    if (regularTarget is not null && String.Equals(path, regularTarget, StringComparison.InvariantCultureIgnoreCase))
                        keepPath = NewState;
                    else if (boldTarget is not null && String.Equals(path, boldTarget, StringComparison.InvariantCultureIgnoreCase))
                        keepPath = BoldSourcePath;

                    if (keepPath is not null && String.Equals(path, keepPath, StringComparison.InvariantCultureIgnoreCase))
                        continue;

                    if (!File.Exists(path))
                        continue;

                    string backupPath = path + ".bak";
                    Filesystem.AssertReadOnly(path);
                    Filesystem.AssertReadOnly(backupPath);
                    File.Move(path, backupPath, true);
                    backups.Add((path, backupPath));
                }

                // move the staged files into place (same folder, so this
                // is a rename, not another copy)
                if (stagedRegular is not null)
                {
                    Filesystem.AssertReadOnly(regularTarget!);
                    File.Move(stagedRegular, regularTarget!, true);
                    placedTargets.Add(regularTarget!);
                }

                if (stagedBold is not null)
                {
                    Filesystem.AssertReadOnly(boldTarget!);
                    File.Move(stagedBold, boldTarget!, true);
                    placedTargets.Add(boldTarget!);
                }
            }
            catch
            {
                // restore the previously applied font: remove anything
                // newly placed, then move the backups back
                foreach (string placedTarget in placedTargets)
                {
                    try { Filesystem.AssertReadOnly(placedTarget); File.Delete(placedTarget); } catch { }
                }

                foreach (var (originalPath, backupPath) in backups)
                {
                    try
                    {
                        Filesystem.AssertReadOnly(originalPath);
                        File.Move(backupPath, originalPath, true);
                    }
                    catch
                    {
                        // best effort restore; the failure itself is
                        // reported by the rethrow below
                    }
                }

                try { if (stagedRegular is not null) File.Delete(stagedRegular); } catch { }
                try { if (stagedBold is not null) File.Delete(stagedBold); } catch { }

                throw;
            }

            // the new set is in place; the backups of the old set go away
            foreach (var (_, backupPath) in backups)
            {
                try { Filesystem.AssertReadOnly(backupPath); File.Delete(backupPath); } catch { }
            }

            OriginalState = NewState;
        }
    }
}
