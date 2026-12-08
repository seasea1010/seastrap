using System.Windows;
using System.Windows.Controls;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Platform page (items 93-97): notification center, tray resident,
    /// portable-mode status, declarative plugins and the CLI reference.
    /// Lists are built in code-behind from the live stores; every control
    /// here is wired to the real service behind it.
    /// </summary>
    public partial class PlatformPage
    {
        public PlatformPage()
        {
            InitializeComponent();

            TrayToggle.IsChecked = App.Settings.Prop.TrayResidentEnabled;
            PortableStatusText.Text = PortableMode.IsActive
                ? String.Format(Strings.Platform_Portable_Active, PortableMode.DataDirectory)
                : Strings.Platform_Portable_Inactive;

            RefreshNotifications();
            RefreshPlugins();
        }

        private void RefreshNotifications()
        {
            NotificationList.Children.Clear();

            var entries = NotificationCenter.List();

            if (entries.Count == 0)
            {
                NotificationList.Children.Add(new TextBlock
                {
                    Text = Strings.Platform_Notifications_Empty,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorTertiaryBrush")
                });
                return;
            }

            foreach (var entry in entries)
            {
                var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
                panel.Children.Add(new TextBlock
                {
                    Text = $"{entry.Time:yyyy-MM-dd HH:mm}  {entry.Title}",
                    FontWeight = entry.Read ? FontWeights.Normal : FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(new TextBlock
                {
                    Text = entry.Message,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorTertiaryBrush")
                });
                NotificationList.Children.Add(panel);
            }
        }

        private void RefreshPlugins()
        {
            PluginList.Children.Clear();

            var plugins = PluginApi.LoadAll();

            if (plugins.Count == 0)
            {
                PluginList.Children.Add(new TextBlock
                {
                    Text = Strings.Platform_Plugins_Empty,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorTertiaryBrush")
                });
                return;
            }

            foreach (var plugin in plugins)
            {
                var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };

                panel.Children.Add(new TextBlock
                {
                    Text = String.IsNullOrEmpty(plugin.Manifest.Version)
                        ? plugin.Manifest.Name
                        : $"{plugin.Manifest.Name} {plugin.Manifest.Version}",
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });

                if (!String.IsNullOrEmpty(plugin.Manifest.Description))
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = plugin.Manifest.Description,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorTertiaryBrush")
                    });
                }

                if (plugin.Error is not null)
                {
                    panel.Children.Add(new TextBlock
                    {
                        Text = String.Format(Strings.Platform_Plugins_InvalidFormat, plugin.Error),
                        TextWrapping = TextWrapping.Wrap
                    });
                    PluginList.Children.Add(panel);
                    continue;
                }

                var captured = plugin;
                var toggle = new Wpf.Ui.Controls.ToggleSwitch
                {
                    IsChecked = plugin.Enabled,
                    Margin = new Thickness(0, 6, 0, 6)
                };
                toggle.Click += (_, _) =>
                {
                    PluginApi.SetEnabled(captured.Manifest.Id, toggle.IsChecked == true);
                    RefreshPlugins();
                };
                panel.Children.Add(toggle);

                foreach (var action in plugin.Manifest.Actions.Where(a =>
                    a.Hook.Equals("manual", StringComparison.OrdinalIgnoreCase)))
                {
                    var capturedAction = action;
                    var button = new Wpf.Ui.Controls.Button
                    {
                        Content = action.Label,
                        Margin = new Thickness(0, 0, 0, 6),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        IsEnabled = plugin.Enabled
                    };
                    button.Click += (_, _) => PluginApi.Execute(captured, capturedAction);
                    panel.Children.Add(button);
                }

                PluginList.Children.Add(panel);
            }
        }

        private void MarkAllReadButton_Click(object sender, RoutedEventArgs e)
        {
            NotificationCenter.MarkAllRead();
            RefreshNotifications();
        }

        private void ClearNotificationsButton_Click(object sender, RoutedEventArgs e)
        {
            NotificationCenter.Clear();
            RefreshNotifications();
        }

        private void TrayToggle_Click(object sender, RoutedEventArgs e)
        {
            App.Settings.Prop.TrayResidentEnabled = TrayToggle.IsChecked == true;
            App.Settings.Save();

            if (App.Settings.Prop.TrayResidentEnabled)
                TrayResident.EnsureStartedFromSettings();
        }

        private void StartTrayButton_Click(object sender, RoutedEventArgs e)
            => TrayResident.SpawnTrayProcess();

        private void OpenPluginsFolderButton_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(PluginApi.PluginsFolder);
            Utilities.ShellExecute(PluginApi.PluginsFolder);
        }
    }
}
