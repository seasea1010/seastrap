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
            App.Logger.WriteLine("CliCommands", Strings.Cli_HelpText);
            Frontend.ShowMessageBox(Strings.Cli_HelpText, MessageBoxImage.Information);
        }

        public static void WriteDiagnostics()
        {
            try
            {
                Directory.CreateDirectory(Paths.Logs);
                string path = Path.Combine(Paths.Logs, $"diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

                var lines = new List<string>
                {
                    $"Tide {App.Version}",
                    $"OS: {Environment.OSVersion}",
                    $".NET: {Environment.Version}",
                    $"Process: {Paths.Process}",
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

                File.WriteAllLines(path, lines);
                Frontend.ShowMessageBox(String.Format(Strings.Cli_DiagnosticsDone, path), MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("CliCommands", "Failed to write diagnostics");
                App.Logger.WriteException("CliCommands", ex);
                Frontend.ShowMessageBox(ex.Message, MessageBoxImage.Error);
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

            if (rest.Length != 3 || !File.Exists(rest[0]) || !File.Exists(rest[1]))
            {
                Frontend.ShowMessageBox("Usage: Tide.exe -make-delta <base.exe> <target.exe> <out.delta>", MessageBoxImage.Warning);
                return;
            }

            try
            {
                byte[] patch = DeltaPatch.Create(File.ReadAllBytes(rest[0]), File.ReadAllBytes(rest[1]));
                File.WriteAllBytes(rest[2], patch);
                App.Logger.WriteLine("CliCommands", $"Wrote delta patch {rest[2]} ({patch.Length} bytes)");
                Frontend.ShowMessageBox($"Delta patch written: {rest[2]} ({patch.Length:N0} bytes)", MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("CliCommands", "Failed to create delta patch");
                App.Logger.WriteException("CliCommands", ex);
                Frontend.ShowMessageBox(ex.Message, MessageBoxImage.Error);
            }
        }
    }
}
