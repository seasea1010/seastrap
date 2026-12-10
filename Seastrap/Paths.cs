namespace Seastrap
{
    static class Paths
    {
        // note that these are directories that aren't tethered to the basedirectory
        // so these can safely be called before initialization
        public static string Temp => Path.Combine(Path.GetTempPath(), App.ProjectName);
        public static string UserProfile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        public static string Desktop => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        public static string WindowsStartMenu => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs");
        public static string System => Environment.GetFolderPath(Environment.SpecialFolder.System);

        public static string Process => Environment.ProcessPath!;

        /// <summary>
        /// The native launcher executable that extracted and started
        /// this managed copy, when Tide was launched through it
        /// (the shipped Tide.exe is the launcher; the managed
        /// executable inside it is unsigned on its own and runs
        /// from a hash-named cache folder under %TEMP%). Null when
        /// the managed executable was run directly (development
        /// builds, older installs).
        /// </summary>
        public static string? LauncherPath
        {
            get
            {
                string? path = Environment.GetEnvironmentVariable("TIDE_LAUNCHER_PATH");
                return String.IsNullOrWhiteSpace(path) ? null : path;
            }
        }

        /// <summary>
        /// The file that represents Tide as a distributable: the
        /// signed launcher when launched through it, otherwise this
        /// process itself. Install/update/signer/shortcut logic
        /// must use this, never <see cref="Process"/>, because the
        /// extracted managed copy is unsigned and lives in a cache
        /// folder that must not be copied into the install
        /// directory or pointed at by shortcuts.
        /// </summary>
        public static string DistributablePath => LauncherPath ?? Process;

        public static string TempUpdates => Path.Combine(Temp, "Updates");
        public static string TempLogs => Path.Combine(Temp, "Logs");

        public static string Base { get; private set; } = "";
        public static string Downloads { get; private set; } = "";
        public static string Logs { get; private set; } = "";
        public static string Integrations { get; private set; } = "";
        public static string Versions { get; private set; } = "";
        public static string VersionsVng { get; private set; } = "";
        public static string Classic { get; private set; } = "";
        public static string Modifications { get; private set; } = "";
        public static string Instances { get; private set; } = "";
        public static string CustomThemes { get; private set; } = "";
        public static string Fonts { get; private set; } = "";
        public static string Quarantine { get; private set; } = "";

        // integrity-verification state files, directly under Base.
        // computed (not stored) so they always follow Base; only
        // meaningful after Initialize has run. the Quarantine folder
        // itself is created on demand by BuildQuarantine, not here.
        public static string VerifiedBuildPinsFile => Path.Combine(Base, "VerifiedBuildPins.json");
        public static string VirusTotalCacheFile => Path.Combine(Base, "VirusTotalCache.json");

        public static string Application { get; private set; } = "";
        public static string ApplicationOld { get; private set; } = "";

        public static string CustomFontsFolder => Path.Combine(Modifications, "content\\fonts");

        // the applied custom font keeps the source file's real format: a
        // .ttf source is applied as CustomFont.ttf and a .otf source as
        // CustomFont.otf (renaming one format to the other's extension
        // makes the client silently reject it). exactly one regular file
        // (and at most one bold file) exists at a time.
        private static readonly string[] CustomFontExtensions = { ".ttf", ".otf" };

        public static string GetCustomFontPath(string? extension, bool bold = false)
            => GetCustomFontPath(Modifications, extension, bold);

        /// <summary>
        /// Same as <see cref="GetCustomFontPath(string?, bool)"/> but
        /// inside a specific Modifications root (an instance's own
        /// folder instead of the shared one).
        /// </summary>
        public static string GetCustomFontPath(string modificationsRoot, string? extension, bool bold = false)
        {
            string ext = String.IsNullOrEmpty(extension) ? ".ttf" : extension.StartsWith(".") ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();

            if (!CustomFontExtensions.Contains(ext))
                ext = ".ttf";

            return Path.Combine(modificationsRoot, "content\\fonts", (bold ? "CustomFontBold" : "CustomFont") + ext);
        }

        /// <summary>
        /// Every file an applied custom font can occupy (regular and bold,
        /// both extensions), whether it currently exists or not.
        /// </summary>
        public static IEnumerable<string> AllCustomFontPaths => AllCustomFontPathsIn(Modifications);

        public static IEnumerable<string> AllCustomFontPathsIn(string modificationsRoot)
        {
            foreach (string ext in CustomFontExtensions)
            {
                yield return GetCustomFontPath(modificationsRoot, ext);
                yield return GetCustomFontPath(modificationsRoot, ext, bold: true);
            }
        }

        /// <summary>
        /// The currently applied regular custom font file, or null when no
        /// custom font is applied.
        /// </summary>
        public static string? GetAppliedCustomFont() => GetAppliedCustomFont(Modifications);

        public static string? GetAppliedCustomFont(string modificationsRoot)
        {
            foreach (string ext in CustomFontExtensions)
            {
                string path = GetCustomFontPath(modificationsRoot, ext);

                if (File.Exists(path))
                    return path;
            }

            return null;
        }

        /// <summary>
        /// The currently applied bold custom font file, or null when the
        /// applied font has no separate bold file.
        /// </summary>
        public static string? GetAppliedCustomFontBold() => GetAppliedCustomFontBold(Modifications);

        public static string? GetAppliedCustomFontBold(string modificationsRoot)
        {
            foreach (string ext in CustomFontExtensions)
            {
                string path = GetCustomFontPath(modificationsRoot, ext, bold: true);

                if (File.Exists(path))
                    return path;
            }

            return null;
        }

        public static bool Initialized => !String.IsNullOrEmpty(Base);

        public static void Initialize(string baseDirectory)
        {
            Base = baseDirectory;
            Downloads = Path.Combine(Base, "Downloads");
            Logs = Path.Combine(Base, "Logs");
            Integrations = Path.Combine(Base, "Integrations");
            Versions = Path.Combine(Base, "Versions");
            VersionsVng = Path.Combine(Base, "Versions-VNG");
            Classic = Path.Combine(Base, "Classic");
            Modifications = Path.Combine(Base, "Modifications");
            Instances = Path.Combine(Base, "Instances");
            CustomThemes = Path.Combine(Base, "CustomThemes");
            Fonts = Path.Combine(Base, "Fonts");
            Quarantine = Path.Combine(Base, "Quarantine");

            Application = Path.Combine(Base, $"{App.ProjectName}.exe");
            ApplicationOld = Path.Combine(Base, $"Bloxstrap.exe");
        }
    }
}
