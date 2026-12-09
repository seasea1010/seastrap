using System.Net;
using System.Windows;

using Seastrap.UI.Elements.Dialogs;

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
            && App.Settings.Prop.DisabledPluginIds?.Contains(Manifest.Id, StringComparer.OrdinalIgnoreCase) != true;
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
    /// Automatic hooks only run show-message / open-page style commands,
    /// are capped per hook (a folder full of plugins must not be able to
    /// spawn a process or a dialog per action), and show-message on an
    /// automatic hook only records a notification, never a modal dialog:
    /// a manifest must not be able to put an unattributed, Tide-looking
    /// prompt in front of the user at startup. Launch and open-url
    /// actions always need a user click plus an explicit confirmation
    /// naming the plugin and the real operation, because the button /
    /// menu label itself is plugin-controlled and could lie about what
    /// the action does.
    /// Installing a plugin is a manual file copy by the user; there is no
    /// plugin store and nothing is downloaded.
    /// </summary>
    internal static class PluginApi
    {
        private const string LOG_IDENT = "PluginApi";
        private const long MaxManifestBytes = 64 * 1024;
        private const int MaxPlugins = 50;
        private const int MaxActionsPerPlugin = 20;
        // automatic hooks run without a click, so bound how much a set
        // of manifests can make Tide do on startup / settings-open
        private const int MaxAutomaticActionsPerHook = 5;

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

                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (string folder in Directory.GetDirectories(PluginsFolder).OrderBy(x => x).Take(MaxPlugins))
                {
                    string manifestPath = Path.Combine(folder, "plugin.json");
                    if (!File.Exists(manifestPath))
                        continue;

                    var plugin = LoadOne(folder, manifestPath);

                    // two folders claiming one id would share the
                    // enabled/disabled state and impersonate each
                    // other in the UI; only the first may run
                    if (plugin.Error is null && !seenIds.Add(plugin.Manifest.Id))
                    {
                        plugin = new LoadedPlugin
                        {
                            Manifest = plugin.Manifest,
                            Folder = folder,
                            Error = $"duplicate plugin id '{plugin.Manifest.Id}'"
                        };
                    }

                    result.Add(plugin);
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
                // a junction/symlink here could point the manifest
                // read at a file outside the Plugins folder; a plugin
                // is a plain folder with a plain plugin.json
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0
                    || (File.GetAttributes(manifestPath) & FileAttributes.ReparsePoint) != 0)
                    return new LoadedPlugin { Manifest = fallback, Folder = folder, Error = "plugin folder/manifest is a link" };

                // bounded read: checking the length and then reading
                // the whole file would race a file that grows (or is
                // swapped) between the two operations
                byte[] bytes;
                using (var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length > MaxManifestBytes)
                        return new LoadedPlugin { Manifest = fallback, Folder = folder, Error = "plugin.json is too large" };

                    using var buffer = new MemoryStream();
                    byte[] chunk = new byte[8192];
                    int read;
                    while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                    {
                        if (buffer.Length + read > MaxManifestBytes)
                            return new LoadedPlugin { Manifest = fallback, Folder = folder, Error = "plugin.json is too large" };
                        buffer.Write(chunk, 0, read);
                    }
                    bytes = buffer.ToArray();
                }

                var manifest = JsonSerializer.Deserialize<PluginManifest>(
                    bytes,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                if (manifest is null)
                    return new LoadedPlugin { Manifest = fallback, Folder = folder, Error = "plugin.json is empty" };

                string? error = Validate(manifest);
                return new LoadedPlugin { Manifest = manifest, Folder = folder, Error = error };
            }
            catch (Exception ex)
            {
                // do not surface the raw exception message in the UI:
                // it can carry local paths; the log keeps the detail
                App.Logger.WriteLine(LOG_IDENT, $"Failed to load plugin in '{Path.GetFileName(folder)}'");
                App.Logger.WriteException(LOG_IDENT, ex);
                return new LoadedPlugin { Manifest = fallback, Folder = folder, Error = "plugin.json could not be read" };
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

            if (manifest.Name.Length is 0 or > 80 || !IsSafeDisplayText(manifest.Name, allowNewlines: false))
                return "invalid plugin name";

            if (manifest.Description.Length > 300 || manifest.Version.Length > 32
                || !IsSafeDisplayText(manifest.Description, allowNewlines: true)
                || !IsSafeDisplayText(manifest.Version, allowNewlines: false))
                return "description/version too long or contains unsafe characters";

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

                if (action.Label.Length is 0 or > 80 || !IsSafeDisplayText(action.Label, allowNewlines: false))
                    return $"invalid label for action '{action.Id}'";

                if (!AllowedHooks.Contains(action.Hook))
                    return $"unknown hook '{action.Hook}'";

                if (!AllowedCommands.Contains(action.Command))
                    return $"command '{action.Command}' is not allowed";

                if (action.Argument.Length > 500)
                    return $"argument too long for action '{action.Id}'";

                if (!IsSafeDisplayText(action.Argument, allowNewlines: true))
                    return $"argument for action '{action.Id}' contains unsafe characters";

                if (action.Command.Equals("open-url", StringComparison.OrdinalIgnoreCase)
                    && !IsAllowedPluginUrl(action.Argument))
                    return $"action '{action.Id}' must use a plain public https URL";

                if (action.Command.Equals("show-message", StringComparison.OrdinalIgnoreCase)
                    && action.Argument.Length == 0)
                    return $"action '{action.Id}' needs a message";
            }

            return null;
        }

        /// <summary>
        /// Display text from a manifest must not carry control or
        /// bidi-override characters: a plugin name/label/message is
        /// shown in Tide dialogs and menus, and U+202E-style overrides
        /// or embedded newlines could make it impersonate Tide's own
        /// wording (e.g. in the open-url confirmation).
        /// </summary>
        private static bool IsSafeDisplayText(string value, bool allowNewlines)
        {
            foreach (char c in value)
            {
                if (c == '\n' || c == '\r')
                {
                    if (!allowNewlines)
                        return false;
                    continue;
                }

                if (Char.IsControl(c)
                    || c is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E'
                    or '\u2066' or '\u2067' or '\u2068' or '\u2069'
                    or '\u200E' or '\u200F' or '\uFEFF')
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Only a plain public https URL may be opened: no userinfo
        /// (host spoofing), and no loopback/private/link-local target,
        /// so a confirmed click cannot be turned into a GET against a
        /// local service. Hostnames are not resolved here; the exact
        /// URL is still shown for confirmation before opening.
        /// </summary>
        private static bool IsAllowedPluginUrl(string argument)
        {
            if (argument.Any(c => c <= ' ')
                || !Uri.TryCreate(argument, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !String.IsNullOrEmpty(uri.UserInfo)
                || String.IsNullOrEmpty(uri.Host))
                return false;

            string host = uri.Host.TrimEnd('.');

            if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
                return false;

            if (IPAddress.TryParse(host, out var ip))
            {
                if (ip.IsIPv4MappedToIPv6)
                    return IsAllowedPluginUrl($"https://{ip.MapToIPv4()}/");

                if (IPAddress.IsLoopback(ip))
                    return false;

                byte[] b = ip.GetAddressBytes();

                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    return !(b[0] == 0 || b[0] == 10 || b[0] == 127
                        || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                        || (b[0] == 169 && b[1] == 254)
                        || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                        || (b[0] == 192 && b[1] == 0)
                        || (b[0] == 192 && b[1] == 168)
                        || b[0] >= 224);
                }

                // IPv6: link-local fe80::/10, unique-local fc00::/7,
                // unspecified, and IPv4-mapped forms of the above
                if (ip.IsIPv6LinkLocal
                    || ip.Equals(IPAddress.IPv6Any)
                    || (b[0] & 0xFE) == 0xFC
                    || (b[0] == 0xFE && (b[1] & 0xC0) == 0xC0))
                    return false;

                return true;
            }

            return true;
        }

        /// <summary>
        /// Tide dialogs render Markdown, and a Markdown link in
        /// plugin-controlled text would become a clickable hyperlink
        /// that bypasses the open-url confirmation entirely. Escape
        /// the Markdown punctuation in anything a manifest supplies
        /// before it reaches a dialog.
        /// </summary>
        internal static string EscapeMarkdown(string value)
        {
            var builder = new StringBuilder(value.Length + 16);
            foreach (char c in value)
            {
                if (c is '\\' or '`' or '*' or '_' or '[' or ']' or '(' or ')'
                    or '<' or '>' or '#' or '|' or '~' or '=')
                    builder.Append('\\');
                builder.Append(c);
            }
            return builder.ToString();
        }

        /// <summary>
        /// Show a dialog without writing its text to the log (the
        /// shared message-box helper logs the whole message, which
        /// for a plugin URL/message would persist plugin-controlled
        /// text — possibly carrying a query token — in the log file).
        /// Quiet mode answers "no", exactly like the shared helper.
        /// </summary>
        private static MessageBoxResult ShowPluginDialog(string message, MessageBoxImage icon, MessageBoxButton buttons)
        {
            if (App.LaunchSettings.QuietFlag.Active)
                return MessageBoxResult.No;

            return Application.Current.Dispatcher.Invoke(new Func<MessageBoxResult>(() =>
            {
                var messageBox = new FluentMessageBox(message, icon, buttons);
                messageBox.ShowDialog();
                return messageBox.Result;
            }));
        }

        public static void SetEnabled(string pluginId, bool enabled)
        {
            // only ids a manifest could actually carry may be stored
            if (!Regex.IsMatch(pluginId ?? "", "^[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}$"))
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to store a disabled-plugin id that is not a valid plugin id");
                return;
            }

            var disabled = App.Settings.Prop.DisabledPluginIds ??= new List<string>();
            disabled.RemoveAll(id => String.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));
            if (!enabled)
                disabled.Add(pluginId);
            App.Settings.Save();
        }

        /// <summary>Run automatic-hook actions of enabled plugins.</summary>
        public static void RunHook(string hook)
        {
            int executed = 0;
            var spawnedPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var plugin in LoadAll().Where(p => p.Enabled))
            {
                foreach (var action in plugin.Manifest.Actions.Where(a =>
                    a.Hook.Equals(hook, StringComparison.OrdinalIgnoreCase)
                    && AutomaticCommands.Contains(a.Command)))
                {
                    if (executed >= MaxAutomaticActionsPerHook)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Automatic hook '{hook}' capped at {MaxAutomaticActionsPerHook} actions; remaining plugin actions were skipped");
                        return;
                    }

                    // opening the same Tide page repeatedly would
                    // only spawn a process per manifest
                    if (!action.Command.Equals("show-message", StringComparison.OrdinalIgnoreCase)
                        && !spawnedPages.Add(action.Command))
                        continue;

                    executed++;
                    Execute(plugin, action, userInitiated: false);
                }
            }
        }

        public static void Execute(LoadedPlugin plugin, PluginAction action, bool userInitiated = true)
        {
            if (!plugin.Enabled || !AllowedCommands.Contains(action.Command))
                return;

            // re-validate at execution time: the action object is
            // only trusted as far as the manifest rules allow, even
            // if it was captured earlier (tray menu) or constructed
            // by a caller
            string? validationError = Validate(plugin.Manifest);
            if (validationError is not null
                || !plugin.Manifest.Actions.Contains(action))
            {
                App.Logger.WriteLine(LOG_IDENT, $"Refusing to run plugin '{plugin.Manifest.Id}' action '{action.Id}': manifest no longer validates");
                return;
            }

            if (!userInitiated && !AutomaticCommands.Contains(action.Command))
                return;

            App.Logger.WriteLine(LOG_IDENT, $"Plugin '{plugin.Manifest.Id}' action '{action.Id}' ({action.Command})");

            switch (action.Command.ToLowerInvariant())
            {
                case "show-message":
                    NotificationCenter.Add("plugin", plugin.Manifest.Name, action.Argument);
                    // automatic hooks never pop a modal: only the
                    // notification above. A clicked action shows the
                    // message attributed to its plugin, with Markdown
                    // escaped so it cannot smuggle in a hyperlink.
                    if (userInitiated)
                    {
                        ShowPluginDialog(
                            $"{EscapeMarkdown(plugin.Manifest.Name)}:\n\n{EscapeMarkdown(action.Argument)}",
                            MessageBoxImage.Information, MessageBoxButton.OK);
                    }
                    break;
                case "open-url":
                    // exact URL + plugin name, explicit confirmation:
                    // a manifest must never silently send the user
                    // (or their browser session) anywhere. Both are
                    // Markdown-escaped: an unescaped "[text](url)" in
                    // either would render as a different, clickable
                    // link inside the confirmation itself.
                    var answer = ShowPluginDialog(
                        String.Format(Strings.Plugin_ConfirmOpenUrl,
                            EscapeMarkdown(plugin.Manifest.Name),
                            EscapeMarkdown(action.Argument)),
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
                case "launch-studio":
                    // the button/menu label is plugin-controlled and
                    // could claim to do something else; confirm the
                    // real operation (which signs in with the active
                    // account) under the plugin's name
                    string launchLabel = action.Command.Equals("launch-player", StringComparison.OrdinalIgnoreCase)
                        ? Strings.Tray_LaunchPlayer
                        : Strings.Tray_LaunchStudio;
                    var launchAnswer = ShowPluginDialog(
                        $"{EscapeMarkdown(plugin.Manifest.Name)}: {launchLabel}?",
                        MessageBoxImage.Question, MessageBoxButton.YesNo);
                    if (launchAnswer == MessageBoxResult.Yes)
                        SpawnSelf(action.Command.Equals("launch-player", StringComparison.OrdinalIgnoreCase) ? "-player" : "-studio");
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
                // Escaped like every other plugin-adjacent dialog:
                // the raw message can contain a local path, and
                // Markdown in it would render as a link.
                Frontend.ShowMessageBox(EscapeMarkdown(ex.Message), MessageBoxImage.Error);
            }
        }
    }
}
