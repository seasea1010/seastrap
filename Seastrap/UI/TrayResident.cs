using System.Windows;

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
        private static System.Windows.Forms.ApplicationContext? _context;
        private static System.Windows.Forms.Control? _marshal;
        private static InterProcessLock? _lock;
        private static System.Drawing.Icon? _trayIcon;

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

            _trayIcon = BootstrapperIcon.IconBloxstrap.GetIcon();

            // NotifyIcon/ContextMenuStrip are WinForms components:
            // they only receive clicks under a WinForms message
            // loop. The WPF Dispatcher.PushFrame loop used before
            // showed the icon but never delivered left/right
            // clicks, so the tray looked dead. Run a real WinForms
            // loop for this process instead.
            _marshal = new System.Windows.Forms.Control();
            _marshal.CreateControl();

            try
            {
                _icon = new System.Windows.Forms.NotifyIcon
                {
                    Icon = _trayIcon,
                    Text = App.ProjectName,
                    Visible = true
                };

                _icon.DoubleClick += (_, _) => SpawnSelf("-menu");
                _icon.MouseClick += (_, e) =>
                {
                    if (e.Button == System.Windows.Forms.MouseButtons.Left)
                        SpawnSelf("-menu");
                };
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

                _context = new System.Windows.Forms.ApplicationContext();
                System.Windows.Forms.Application.Run(_context);
            }
            finally
            {
                NotificationCenter.Changed -= UpdateTooltip;

                if (_icon is not null)
                {
                    _icon.Visible = false;
                    _icon.ContextMenuStrip?.Dispose();
                    _icon.ContextMenuStrip = null;
                    _icon.Dispose();
                    _icon = null;
                }

                _trayIcon?.Dispose();
                _trayIcon = null;
                _context?.Dispose();
                _context = null;
                _marshal?.Dispose();
                _marshal = null;
                _lock.Dispose();
                _lock = null;
            }
        }

        private static void UpdateTooltip()
        {
            // NotificationCenter.Changed can be raised from a
            // background poller; the NotifyIcon is thread-affine.
            var marshal = _marshal;
            if (marshal is not null && marshal.InvokeRequired)
            {
                try { marshal.BeginInvoke(new Action(UpdateTooltip)); }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
                return;
            }

            if (_icon is null)
                return;

            int unread = NotificationCenter.UnreadCount;
            string text = unread > 0
                ? $"{App.ProjectName} ({unread})"
                : App.ProjectName;

            // NotifyIcon.Text throws past 63 characters on some
            // Windows versions; the count is capped by the store,
            // but never let a tooltip update take the tray down.
            _icon.Text = text.Length <= 63 ? text : text[..63];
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
            // PluginApi — these can never run arbitrary code). The
            // count is capped so a Plugins folder full of manifests
            // cannot build an unusable thousand-item menu, and "&"
            // is escaped: in a WinForms menu it marks a mnemonic, so
            // a plugin label could otherwise steal another item's
            // access key or hide characters from its own label.
            const int maxPluginMenuItems = 30;
            int pluginMenuItems = 0;

            foreach (var plugin in PluginApi.LoadAll().Where(p => p.Enabled))
            {
                foreach (var action in plugin.Manifest.Actions.Where(a =>
                    a.Hook.Equals("manual", StringComparison.OrdinalIgnoreCase)))
                {
                    if (pluginMenuItems >= maxPluginMenuItems)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Tray menu plugin actions capped at {maxPluginMenuItems}; remaining actions are available on the Platform page");
                        goto PluginMenuDone;
                    }

                    pluginMenuItems++;
                    var capturedPlugin = plugin;
                    var capturedAction = action;
                    string label = $"{plugin.Manifest.Name}: {action.Label}".Replace("&", "&&");
                    menu.Items.Add(label, null,
                        (_, _) => PluginApi.Execute(capturedPlugin, capturedAction));
                }
            }

        PluginMenuDone:

            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(Strings.Tray_Exit, null, (_, _) =>
            {
                _context?.ExitThread();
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
                Frontend.ShowMessageBox(PluginApi.EscapeMarkdown(ex.Message), MessageBoxImage.Error);
            }
        }
    }
}
