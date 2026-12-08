using System.Windows;
using System.Windows.Threading;

namespace Seastrap.UI
{
    /// <summary>
    /// Tray-resident mode (item 97): a persistent notification-area icon
    /// with quick launch (Player / Studio / settings / notifications /
    /// help, plus enabled plugins' manual actions). Runs as its own
    /// process via -tray so closing the settings window does not kill
    /// it; a named lock keeps it single-instance. Double-click opens
    /// settings. The icon is the existing Tide icon; the menu is a flat
    /// system context menu.
    /// </summary>
    internal static class TrayResident
    {
        private const string LOG_IDENT = "TrayResident";
        private static System.Windows.Forms.NotifyIcon? _icon;
        private static DispatcherFrame? _frame;
        private static InterProcessLock? _lock;

        public static bool IsRunning => _icon is not null;

        /// <summary>Start the resident process if the setting is on and
        /// no tray process is already running. Safe to call repeatedly.</summary>
        public static void EnsureStartedFromSettings()
        {
            if (!App.Settings.Prop.TrayResidentEnabled)
                return;

            SpawnTrayProcess();
        }

        public static void SpawnTrayProcess()
        {
            try
            {
                var startInfo = new ProcessStartInfo { FileName = Paths.Process, UseShellExecute = false };
                if (PortableMode.IsActive)
                    startInfo.ArgumentList.Add("-portable");
                startInfo.ArgumentList.Add("-tray");
                using (Process.Start(startInfo)) { }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to start the tray process");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>Blocking resident loop for the -tray process.</summary>
        public static void Run()
        {
            _lock = new InterProcessLock("TrayResident");
            if (!_lock.IsAcquired)
            {
                App.Logger.WriteLine(LOG_IDENT, "Tray resident already running, exiting");
                App.Terminate();
                return;
            }

            _icon = new System.Windows.Forms.NotifyIcon
            {
                Icon = BootstrapperIcon.IconBloxstrap.GetIcon(),
                Text = App.ProjectName,
                Visible = true
            };

            _icon.DoubleClick += (_, _) => SpawnSelf("-menu");
            _icon.ContextMenuStrip = BuildMenu();
            _icon.MouseClick += (_, e) =>
            {
                // rebuild so unread count / plugin actions stay fresh
                if (e.Button == System.Windows.Forms.MouseButtons.Right && _icon is not null)
                {
                    var old = _icon.ContextMenuStrip;
                    _icon.ContextMenuStrip = BuildMenu();
                    old?.Dispose();
                }
            };

            NotificationCenter.Changed += UpdateTooltip;
            UpdateTooltip();

            App.Logger.WriteLine(LOG_IDENT, "Tray resident started");

            _frame = new DispatcherFrame();
            Dispatcher.PushFrame(_frame);

            NotificationCenter.Changed -= UpdateTooltip;
            _icon.Visible = false;
            _icon.Dispose();
            _icon = null;
            _lock.Dispose();
        }

        private static void UpdateTooltip()
        {
            if (_icon is null)
                return;

            int unread = NotificationCenter.UnreadCount;
            _icon.Text = unread > 0
                ? $"{App.ProjectName} ({unread})"
                : App.ProjectName;
        }

        private static System.Windows.Forms.ContextMenuStrip BuildMenu()
        {
            var menu = new System.Windows.Forms.ContextMenuStrip();

            menu.Items.Add(Strings.Tray_OpenSettings, null, (_, _) => SpawnSelf("-menu"));
            menu.Items.Add(Strings.Tray_LaunchPlayer, null, (_, _) => SpawnSelf("-player"));
            menu.Items.Add(Strings.Tray_LaunchStudio, null, (_, _) => SpawnSelf("-studio"));
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

            int unread = NotificationCenter.UnreadCount;
            string notificationsLabel = unread > 0
                ? String.Format(Strings.Platform_Notifications_UnreadFormat, unread)
                : Strings.Tray_Notifications;
            menu.Items.Add(notificationsLabel, null, (_, _) => SpawnSelf("-notifications"));
            menu.Items.Add(Strings.Tray_Help, null, (_, _) => SpawnSelf("-help-page"));

            // enabled plugins' manual actions (declarative only, see
            // PluginApi — these can never run arbitrary code)
            foreach (var plugin in PluginApi.LoadAll().Where(p => p.Enabled))
            {
                foreach (var action in plugin.Manifest.Actions.Where(a =>
                    a.Hook.Equals("manual", StringComparison.OrdinalIgnoreCase)))
                {
                    var capturedPlugin = plugin;
                    var capturedAction = action;
                    menu.Items.Add($"{plugin.Manifest.Name}: {action.Label}", null,
                        (_, _) => PluginApi.Execute(capturedPlugin, capturedAction));
                }
            }

            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(Strings.Tray_Exit, null, (_, _) =>
            {
                if (_frame is not null)
                    _frame.Continue = false;
            });

            return menu;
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
