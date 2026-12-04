using System.Windows;
using System.Windows.Input;
using Seastrap.UI.Elements.About;
using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    public class MainWindowViewModel : NotifyPropertyChangedViewModel
    {
        public ICommand OpenAboutCommand => new RelayCommand(OpenAbout);
        
        public ICommand SaveSettingsCommand => new RelayCommand(SaveSettings);
        
        public ICommand SaveAndLaunchCommand => new RelayCommand(SaveAndLaunch);
        
        public ICommand CloseWindowCommand => new RelayCommand(CloseWindow);

        /// <summary>
        /// Set by Save and Launch: once the settings window has closed, the
        /// window's Closed handler starts a fresh Tide process to launch
        /// Roblox (instead of running the bootstrapper in this process)
        /// and this process terminates as usual.
        /// </summary>
        public bool LaunchRobloxAfterClose { get; private set; }

        public EventHandler? RequestSaveNoticeEvent;
        
        public EventHandler? RequestCloseWindowEvent;

        public bool TestModeEnabled
        {
            get => App.LaunchSettings.TestModeFlag.Active;
            set
            {
                if (value)
                {
                    var result = Frontend.ShowMessageBox(Strings.Menu_TestMode_Prompt, MessageBoxImage.Information, MessageBoxButton.YesNo);

                    if (result != MessageBoxResult.Yes)
                        return;
                }

                App.LaunchSettings.TestModeFlag.Active = value;
            }
        }

        private void OpenAbout() => new MainWindow().ShowDialog();

        private void CloseWindow() => RequestCloseWindowEvent?.Invoke(this, EventArgs.Empty);

        private void SaveAndLaunch()
        {
            // run the exact same save path as the Save button; only if it
            // completes do we flag the launch and close the window. the
            // launch itself happens in the window's Closed handler, which
            // starts a fresh Tide process for it (see MainWindow.xaml.cs),
            // so the bootstrapper never has to run inside this dying
            // settings process.
            SaveSettings();

            LaunchRobloxAfterClose = true;

            RequestCloseWindowEvent?.Invoke(this, EventArgs.Empty);
        }

        private void SaveSettings()
        {
            const string LOG_IDENT = "MainWindowViewModel::SaveSettings";

            App.Settings.Save();
            App.State.Save();
            App.FastFlags.Save();

            foreach (var pair in App.PendingSettingTasks)
            {
                var task = pair.Value;

                if (task.Changed)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Executing pending task '{task}'");
                    task.Execute();
                }
            }

            App.PendingSettingTasks.Clear();

            RequestSaveNoticeEvent?.Invoke(this, EventArgs.Empty);
        }
    }
}
