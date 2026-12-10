using System.Windows;

namespace Seastrap.Utility
{
    /// <summary>
    /// Documented command-line surface (item 94). Tide is a WinExe with
    /// no console, so -help shows the reference in a dialog and also
    /// writes it to the log; -diagnostics writes a plain-text report
    /// (no cookies, tokens or passwords — paths and versions only) into
    /// the Logs folder and tells the user where it is.
    ///
    /// Commands:
    ///   -menu / -settings / -preferences   open settings
    ///   -player [roblox-player: URI]       launch Roblox Player
    ///   -studio [roblox-studio: URI|file]  launch Roblox Studio
    ///   -tray                              resident tray icon + quick launch
    ///   -portable                          data in TideData beside the exe
    ///   -notifications                     open settings at notifications
    ///   -help-page                         open the built-in help / FAQ
    ///   -help                              show this reference
    ///   -diagnostics                       write a diagnostics report
    ///   -check-update                      run one auto-update check now
    ///   -make-delta &lt;base&gt; &lt;target&gt; &lt;out&gt;  (release tooling)
    /// Existing internal flags (-watcher, -upgrade, -uninstall, ...)
    /// are unchanged. Dangerous flags are still stripped when combined
    /// with a player/studio launch (see LaunchSettings).
    /// </summary>
    internal static class CliCommands
    {
        public static void ShowHelp()
        {
            // ShowMessageBox already logs its message; logging it
            // here too wrote the whole reference twice.
            Frontend.ShowMessageBox(Strings.Cli_HelpText, MessageBoxImage.Information);
        }

        public static void WriteDiagnostics()
        {
            try
            {
                Directory.CreateDirectory(Paths.Logs);

                // unique name + CreateNew below: a predictable
                // timestamped name could be pre-planted as a link in
                // the Logs folder and the report would be written
                // through it onto an arbitrary file
                string path = Path.Combine(Paths.Logs, $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.txt");

                var lines = new List<string>
                {
                    $"Tide {App.Version}",
                    $"OS: {Environment.OSVersion}",
                    $".NET: {Environment.Version}",
                    $"Process: {Paths.Process}",
                    $"Launcher: {Paths.LauncherPath ?? "(none)"}",
                    $"Data folder: {Paths.Base}",
                    $"Portable mode: {PortableMode.IsActive}",
                    $"Locale: {App.Settings.Prop.Locale}",
                    $"Player installed: {App.IsPlayerInstalled}",
                    $"Studio installed: {App.IsStudioInstalled}",
                    $"Auto-update active: {UpdateManager.IsActive}",
                    $"Tray resident enabled: {App.Settings.Prop.TrayResidentEnabled}",
                    $"Plugins found: {PluginApi.LoadAll().Count}",
                    $"Unread notifications: {NotificationCenter.UnreadCount}"
                };

                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream))
                {
                    foreach (string line in lines)
                        writer.WriteLine(line);
                }

                // the path is shown in a Markdown-rendering dialog;
                // escape it so a crafted folder name cannot turn
                // into a clickable link
                Frontend.ShowMessageBox(String.Format(Strings.Cli_DiagnosticsDone, PluginApi.EscapeMarkdown(path)), MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("CliCommands", "Failed to write diagnostics");
                App.Logger.WriteException("CliCommands", ex);
                Frontend.ShowMessageBox(PluginApi.EscapeMarkdown(ex.Message), MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Release tooling: build a delta patch between two Tide builds.
        /// Arguments are local file paths supplied by whoever runs the
        /// command; this never runs from a protocol launch (the flag is
        /// stripped alongside -player/-studio) and writes only the
        /// output path named on the command line.
        /// </summary>
        public static void MakeDelta(string[] args)
        {
            int idx = Array.FindIndex(args, a => a.Equals("-make-delta", StringComparison.OrdinalIgnoreCase));
            string[] rest = idx >= 0 ? args.Skip(idx + 1).Take(3).ToArray() : Array.Empty<string>();

            // the three operands must be plain local paths, never
            // further flags or URIs: a launch URI (which can carry an
            // auth ticket) must not end up treated as a file path,
            // logged, or shown in a dialog
            bool operandsLookSafe = rest.Length == 3
                && rest.All(a => !String.IsNullOrWhiteSpace(a)
                    && !a.StartsWith('-')
                    && !a.Contains("://")
                    && a.IndexOfAny(new[] { '\0', '\r', '\n', '"' }) == -1);

            if (!operandsLookSafe || !File.Exists(rest[0]) || !File.Exists(rest[1]))
            {
                Frontend.ShowMessageBox("Usage: Tide.exe -make-delta <base.exe> <target.exe> <out.delta>", MessageBoxImage.Warning);
                return;
            }

            try
            {
                string basePath = Path.GetFullPath(rest[0]);
                string targetPath = Path.GetFullPath(rest[1]);
                string outputPath = Path.GetFullPath(rest[2]);

                // the output is a delta patch and nothing else: only
                // a .delta name may be written, never an executable,
                // script, shortcut, settings file or either input.
                // Without this, whoever can pass CLI arguments could
                // overwrite an arbitrary user-writable file with
                // patch bytes.
                if (!outputPath.EndsWith(".delta", StringComparison.OrdinalIgnoreCase)
                    || String.Equals(outputPath, basePath, StringComparison.OrdinalIgnoreCase)
                    || String.Equals(outputPath, targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    Frontend.ShowMessageBox("The delta output path must be a .delta file different from both inputs.", MessageBoxImage.Warning);
                    return;
                }

                string? outputDirectory = Path.GetDirectoryName(outputPath);
                if (String.IsNullOrEmpty(outputDirectory) || !Directory.Exists(outputDirectory))
                {
                    Frontend.ShowMessageBox("The delta output folder does not exist.", MessageBoxImage.Warning);
                    return;
                }

                // same ceiling the patch format enforces, checked
                // before reading either file into memory
                const long maxInputBytes = 64L * 1024 * 1024;
                if (new FileInfo(basePath).Length is <= 0 or > maxInputBytes
                    || new FileInfo(targetPath).Length is <= 0 or > maxInputBytes)
                {
                    Frontend.ShowMessageBox("Base and target must each be between 1 byte and 64 MiB.", MessageBoxImage.Warning);
                    return;
                }

                byte[] patch = DeltaPatch.Create(File.ReadAllBytes(basePath), File.ReadAllBytes(targetPath));

                // write via a unique temp file in the same folder and
                // move it into place, so a pre-planted link at the
                // output name is replaced rather than followed onto
                // its target
                string tempPath = Path.Combine(outputDirectory, $".tide-delta-{Guid.NewGuid():N}.tmp");
                try
                {
                    using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
                        stream.Write(patch, 0, patch.Length);
                    File.Move(tempPath, outputPath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                    catch (Exception deleteEx) { App.Logger.WriteLine("CliCommands", $"Could not delete the temporary delta file: {deleteEx.Message}"); }
                }

                App.Logger.WriteLine("CliCommands", $"Wrote delta patch ({patch.Length} bytes)");
                Frontend.ShowMessageBox($"Delta patch written: {PluginApi.EscapeMarkdown(outputPath)} ({patch.Length:N0} bytes)", MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("CliCommands", "Failed to create delta patch");
                App.Logger.WriteException("CliCommands", ex);
                Frontend.ShowMessageBox(PluginApi.EscapeMarkdown(ex.Message), MessageBoxImage.Error);
            }
        }
    }
}
