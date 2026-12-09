using System.Windows;

using Seastrap.UI.Elements.Bootstrapper;
using Seastrap.UI.Elements.Dialogs;

namespace Seastrap.UI
{
    static class Frontend
    {
        public static MessageBoxResult ShowMessageBox(string message, MessageBoxImage icon = MessageBoxImage.None, MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxResult defaultResult = MessageBoxResult.None)
        {
            App.Logger.WriteLine("Frontend::ShowMessageBox", message);

            if (App.LaunchSettings.QuietFlag.Active)
                return defaultResult;

            return ShowFluentMessageBox(message, icon, buttons, defaultResult);
        }

        /// <summary>
        /// Message box for text that must be shown exactly as-is and
        /// must not reach the log: untrusted content such as the
        /// executable paths and launch arguments of imported custom
        /// integrations. Unlike <see cref="ShowMessageBox"/> the body
        /// is not logged (arguments can carry secrets) and is not
        /// rendered as Markdown (a crafted name or argument could
        /// otherwise hide or restyle part of what the user is being
        /// asked to approve, or turn into a clickable link). In
        /// quiet mode the default result is returned, so callers
        /// must pass the safe choice as the default.
        /// </summary>
        public static MessageBoxResult ShowPlainMessageBoxWithoutLogging(string message, MessageBoxImage icon, MessageBoxButton buttons, MessageBoxResult defaultResult)
        {
            if (App.LaunchSettings.QuietFlag.Active)
                return defaultResult;

            return Application.Current.Dispatcher.Invoke(new Func<MessageBoxResult>(() =>
            {
                var messagebox = new FluentMessageBox(message, icon, buttons, defaultResult, plainText: true);
                messagebox.ShowDialog();
                return messagebox.Result;
            }));
        }

        public static void ShowPlayerErrorDialog(bool crash = false)
        {
            if (App.LaunchSettings.QuietFlag.Active)
                return;

            ShowMessageBox(Strings.Dialog_PlayerError_FailedLaunch, MessageBoxImage.Error);
        }

        public static void ShowExceptionDialog(Exception exception)
        {
            if (App.LaunchSettings.QuietFlag.Active)
                return;

            Application.Current.Dispatcher.Invoke(() =>
            {
                new ExceptionDialog(exception).ShowDialog();
            });
        }

        public static void ShowConnectivityDialog(string title, string description, MessageBoxImage image, Exception exception)
        {
            if (App.LaunchSettings.QuietFlag.Active)
                return;

            Application.Current.Dispatcher.Invoke(() =>
            {
                new ConnectivityDialog(title, description, image, exception).ShowDialog();
            });
        }

        private static IBootstrapperDialog GetCustomBootstrapper()
        {
            const string LOG_IDENT = "Frontend::GetCustomBootstrapper";

            Directory.CreateDirectory(Paths.CustomThemes);

            try
            {
                if (App.Settings.Prop.SelectedCustomTheme == null)
                    throw new CustomThemeException("CustomTheme.Errors.NoThemeSelected");

                CustomDialog dialog = new CustomDialog();
                dialog.ApplyCustomTheme(App.Settings.Prop.SelectedCustomTheme);
                return dialog;
            }
            catch (Exception ex)
            {
                App.Logger.WriteException(LOG_IDENT, ex);

                if (!App.LaunchSettings.QuietFlag.Active)
                    ShowMessageBox(string.Format(Strings.CustomTheme_Errors_SetupFailed, ex.Message, "Tide"), MessageBoxImage.Error); // NOTE: Tide is the theme name

                return GetBootstrapperDialog(BootstrapperStyle.FluentDialog);
            }
        }

        public static IBootstrapperDialog GetBootstrapperDialog(BootstrapperStyle style)
        {
            return style switch
            {
                BootstrapperStyle.VistaDialog => new VistaDialog(),
                BootstrapperStyle.LegacyDialog2008 => new LegacyDialog2008(),
                BootstrapperStyle.LegacyDialog2011 => new LegacyDialog2011(),
                BootstrapperStyle.ProgressDialog => new ProgressDialog(),
                BootstrapperStyle.ClassicFluentDialog => new ClassicFluentDialog(),
                BootstrapperStyle.ByfronDialog => new ByfronDialog(),
                BootstrapperStyle.FluentDialog => new FluentDialog(false),
                BootstrapperStyle.FluentAeroDialog => new FluentDialog(true),
                BootstrapperStyle.CustomDialog => GetCustomBootstrapper(),
                _ => new FluentDialog(false)
            };
        }

        private static MessageBoxResult ShowFluentMessageBox(string message, MessageBoxImage icon, MessageBoxButton buttons, MessageBoxResult defaultResult)
        {
            return Application.Current.Dispatcher.Invoke(new Func<MessageBoxResult>(() =>
            {
                var messagebox = new FluentMessageBox(message, icon, buttons, defaultResult);
                messagebox.ShowDialog();
                return messagebox.Result;
            }));
        }

        public static void ShowBalloonTip(string title, string message, System.Windows.Forms.ToolTipIcon icon = System.Windows.Forms.ToolTipIcon.None, int timeout = 5)
        {
            // every balloon also lands in the in-app notification
            // center (item 96), so a missed balloon is not lost
            NotificationCenter.Add("balloon", title, message);

            var trayIcon = BootstrapperIcon.IconBloxstrap.GetIcon();
            var notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = trayIcon,
                Text = App.ProjectName,
                Visible = true
            };

            // ShowBalloonTip takes milliseconds; timeout here is seconds.
            // The icon must also be disposed again: previously every call
            // leaked a visible tray icon for the rest of the process.
            notifyIcon.ShowBalloonTip(timeout * 1000, title, message, icon);

            _ = Task.Delay(TimeSpan.FromSeconds(timeout + 1)).ContinueWith(_ =>
            {
                try
                {
                    notifyIcon.Visible = false;
                    notifyIcon.Dispose();
                    trayIcon.Dispose();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException("Frontend::ShowBalloonTip", ex);
                }
            }, TaskScheduler.Default);
        }
    }
}
