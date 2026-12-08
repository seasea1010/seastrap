using System.Windows;

namespace Seastrap.Utility
{
    /// <summary>One declarative action a plugin manifest may declare.</summary>
    internal sealed class PluginAction
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public string Hook { get; set; } = "manual";
        public string Command { get; set; } = "";
        public string Argument { get; set; } = "";
    }

    internal sealed class PluginManifest
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Version { get; set; } = "";
        public string Description { get; set; } = "";
        public List<PluginAction> Actions { get; set; } = new();
    }

    internal sealed class LoadedPlugin
    {
        public required PluginManifest Manifest { get; init; }
        public required string Folder { get; init; }
        public string? Error { get; init; }
        public bool Enabled => Error is null
            && !App.Settings.Prop.DisabledPluginIds.Contains(Manifest.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Plugin API (item 95) — deliberately declarative, not code.
    ///
    /// A plugin is a folder under Paths.Base\\Plugins containing only a
    /// plugin.json manifest. Tide never loads a DLL, script or executable
    /// from a plugin folder, and a manifest cannot name a program to run:
    /// every action's command must be one of the allowlisted built-ins
    /// below (open a Tide page, launch Roblox through the normal path,
    /// show a message, or — after an explicit confirmation showing the
    /// exact URL — open an https page). This keeps the 1.5.18 hardening
    /// intact: dropping a folder into Plugins cannot become arbitrary
    /// code execution, credential access, or a shell.
    ///
    /// Hooks: "manual" (button / tray menu), "onStartup", "onSettingsOpen".
    /// Automatic hooks only run show-message / open-page style commands;
    /// launch and open-url actions always need a user click.
    /// Installing a plugin is a manual file copy by the user; there is no
    /// plugin store and nothing is downloaded.
    /// </summary>
    internal static class PluginApi
    {
        private const string LOG_IDENT = "PluginApi";
        private const long MaxManifestBytes = 64 * 1024;
        private const int MaxPlugins = 50;
        private const int MaxActionsPerPlugin = 20;

        private static readonly HashSet<string> AllowedCommands = new(StringComparer.OrdinalIgnoreCase)
        {
            "open-settings", "open-notifications", "open-help",
            "launch-player", "launch-studio", "show-message", "open-url"
        };

        private static readonly HashSet<string> AllowedHooks = new(StringComparer.OrdinalIgnoreCase)
        {
            "manual", "onStartup", "onSettingsOpen"
        };

        // commands an automatic hook may run without a click
        private static readonly HashSet<string> AutomaticCommands = new(StringComparer.OrdinalIgnoreCase)
        {
            "show-message", "open-notifications", "open-help"
        };

        public static string PluginsFolder => Path.Combine(Paths.Base, "Plugins");

        public static IReadOnlyList<LoadedPlugin> LoadAll()
        {
            var result = new List<LoadedPlugin>();

            try
            {
                if (!Paths.Initialized || !Directory.Exists(PluginsFolder))
                    return result;

                foreach (string folder in Directory.GetDirectories(PluginsFolder).OrderBy(x => x).Take(MaxPlugins))
                {
                    string manifestPath = Path.Combine(folder, "plugin.json");
                    if (!File.Exists(manifestPath))
                        continue;

                    result.Add(LoadOne(folder, manifestPath));
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to enumerate plugins");
                App.Logger.WriteException(LOG_IDENT, ex);
            }

            return result;
        }

        private static LoadedPlugin LoadOne(string folder, string manifestPath)
        {
            var fallback = new PluginManifest { Id = Path.GetFileName(folder), Name = Path.GetFileName(folder) };

            try
            {
                if (new FileInfo(manifestPath).Length > MaxManifestBytes)
                    return new LoadedPlugin { Manifest = fallback, Folder = folder, Error = "plugin.json is too large" };

                var manifest = JsonSerializer.Deserialize<PluginManifest>(
                    File.ReadAllText(manifestPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                if (manifest is null)
                    return new LoadedPlugin { Manifest = fallback, Folder = folder, Error = "plugin.json is empty" };

                string? error = Validate(manifest);
                return new LoadedPlugin { Manifest = manifest, Folder = folder, Error = error };
            }
            catch (Exception ex)
            {
                return new LoadedPlugin { Manifest = fallback, Folder = folder, Error = ex.Message };
            }
        }

        private static string? Validate(PluginManifest manifest)
        {
            manifest.Id = (manifest.Id ?? "").Trim();
            manifest.Name = (manifest.Name ?? "").Trim();
            manifest.Version = (manifest.Version ?? "").Trim();
            manifest.Description = (manifest.Description ?? "").Trim();
            manifest.Actions ??= new List<PluginAction>();

            if (!Regex.IsMatch(manifest.Id, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$"))
                return "invalid plugin id";

            if (manifest.Name.Length is 0 or > 80)
                return "invalid plugin name";

            if (manifest.Description.Length > 300 || manifest.Version.Length > 32)
                return "description/version too long";

            if (manifest.Actions.Count > MaxActionsPerPlugin)
                return "too many actions";

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var action in manifest.Actions)
            {
                action.Id = (action.Id ?? "").Trim();
                action.Label = (action.Label ?? "").Trim();
                action.Hook = (action.Hook ?? "manual").Trim();
                action.Command = (action.Command ?? "").Trim();
                action.Argument = (action.Argument ?? "").Trim();

                if (!Regex.IsMatch(action.Id, "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$") || !seen.Add(action.Id))
                    return $"invalid or duplicate action id '{action.Id}'";

                if (action.Label.Length is 0 or > 80)
                    return $"invalid label for action '{action.Id}'";

                if (!AllowedHooks.Contains(action.Hook))
                    return $"unknown hook '{action.Hook}'";

                if (!AllowedCommands.Contains(action.Command))
                    return $"command '{action.Command}' is not allowed";

                if (action.Argument.Length > 500)
                    return $"argument too long for action '{action.Id}'";

                if (action.Command.Equals("open-url", StringComparison.OrdinalIgnoreCase)
                    && (!Uri.TryCreate(action.Argument, UriKind.Absolute, out var uri)
                        || uri.Scheme != Uri.UriSchemeHttps
                        || !String.IsNullOrEmpty(uri.UserInfo)))
                    return $"action '{action.Id}' must use a plain https URL";

                if (action.Command.Equals("show-message", StringComparison.OrdinalIgnoreCase)
                    && action.Argument.Length == 0)
                    return $"action '{action.Id}' needs a message";
            }

            return null;
        }

        public static void SetEnabled(string pluginId, bool enabled)
        {
            var disabled = App.Settings.Prop.DisabledPluginIds;
            disabled.RemoveAll(id => String.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));
            if (!enabled)
                disabled.Add(pluginId);
            App.Settings.Save();
        }

        /// <summary>Run automatic-hook actions of enabled plugins.</summary>
        public static void RunHook(string hook)
        {
            foreach (var plugin in LoadAll().Where(p => p.Enabled))
            {
                foreach (var action in plugin.Manifest.Actions.Where(a =>
                    a.Hook.Equals(hook, StringComparison.OrdinalIgnoreCase)
                    && AutomaticCommands.Contains(a.Command)))
                {
                    Execute(plugin, action, userInitiated: false);
                }
            }
        }

        public static void Execute(LoadedPlugin plugin, PluginAction action, bool userInitiated = true)
        {
            if (!plugin.Enabled || !AllowedCommands.Contains(action.Command))
                return;

            if (!userInitiated && !AutomaticCommands.Contains(action.Command))
                return;

            App.Logger.WriteLine(LOG_IDENT, $"Plugin '{plugin.Manifest.Id}' action '{action.Id}' ({action.Command})");

            switch (action.Command.ToLowerInvariant())
            {
                case "show-message":
                    NotificationCenter.Add("plugin", plugin.Manifest.Name, action.Argument);
                    Frontend.ShowMessageBox(action.Argument, MessageBoxImage.Information);
                    break;
                case "open-url":
                    // exact URL + plugin name, explicit confirmation:
                    // a manifest must never silently send the user
                    // (or their browser session) anywhere
                    var answer = Frontend.ShowMessageBox(
                        String.Format(Strings.Plugin_ConfirmOpenUrl, plugin.Manifest.Name, action.Argument),
                        MessageBoxImage.Question, MessageBoxButton.YesNo);
                    if (answer == MessageBoxResult.Yes)
                        Utilities.ShellExecute(action.Argument);
                    break;
                case "open-settings":
                    SpawnSelf("-menu");
                    break;
                case "open-notifications":
                    SpawnSelf("-notifications");
                    break;
                case "open-help":
                    SpawnSelf("-help-page");
                    break;
                case "launch-player":
                    SpawnSelf("-player");
                    break;
                case "launch-studio":
                    SpawnSelf("-studio");
                    break;
            }
        }

        private static void SpawnSelf(string flag)
        {
            try
            {
                var startInfo = new ProcessStartInfo { FileName = Paths.Process, UseShellExecute = false };
                if (PortableMode.IsActive)
                    startInfo.ArgumentList.Add("-portable");
                startInfo.ArgumentList.Add(flag);
                using (Process.Start(startInfo)) { }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to spawn Tide with {flag}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }
    }
}
