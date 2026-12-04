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
            return MD5Hash.Stringify(App.MD5Provider.ComputeHash(fileStream));
        }

        public FontModPresetTask() : base("ModPreset", "TextFont")
        {
            string? appliedFont = Paths.GetAppliedCustomFont();

            if (appliedFont is not null)
                OriginalState = appliedFont;
        }

        private static void DeleteAppliedFontFile(string path, string? keepPath)
        {
            if (keepPath is not null && String.Equals(path, keepPath, StringComparison.InvariantCultureIgnoreCase))
                return;

            if (!File.Exists(path))
                return;

            Filesystem.AssertReadOnly(path);
            File.Delete(path);
        }

        public override void Execute()
        {
            string? regularTarget = null;
            string? boldTarget = null;

            if (!String.IsNullOrEmpty(NewState) && File.Exists(NewState))
            {
                // keep the source's real extension: a .otf font must be
                // applied as CustomFont.otf, not renamed to .ttf
                regularTarget = Paths.GetCustomFontPath(Path.GetExtension(NewState));

                if (!String.IsNullOrEmpty(BoldSourcePath) && File.Exists(BoldSourcePath))
                    boldTarget = Paths.GetCustomFontPath(Path.GetExtension(BoldSourcePath), bold: true);
            }

            // clear out every previously applied font file first (regular
            // and bold, both extensions) so exactly the new set remains;
            // with an empty state this deletes all of them (restore). a
            // target that is its own source (the task pointing at the
            // already-applied file) is kept in place.
            foreach (string path in Paths.AllCustomFontPaths)
            {
                string? keepPath = null;

                if (regularTarget is not null && String.Equals(path, regularTarget, StringComparison.InvariantCultureIgnoreCase))
                    keepPath = NewState;
                else if (boldTarget is not null && String.Equals(path, boldTarget, StringComparison.InvariantCultureIgnoreCase))
                    keepPath = BoldSourcePath;

                DeleteAppliedFontFile(path, keepPath);
            }

            if (regularTarget is not null)
            {
                Directory.CreateDirectory(Paths.CustomFontsFolder);

                if (!String.Equals(NewState, regularTarget, StringComparison.InvariantCultureIgnoreCase))
                {
                    Filesystem.AssertReadOnly(regularTarget);
                    File.Copy(NewState, regularTarget, true);
                }

                if (boldTarget is not null && !String.Equals(BoldSourcePath, boldTarget, StringComparison.InvariantCultureIgnoreCase))
                {
                    Filesystem.AssertReadOnly(boldTarget);
                    File.Copy(BoldSourcePath!, boldTarget, true);
                }
            }

            OriginalState = NewState;
        }
    }
}
