using System.Windows;
using System.Windows.Input;
using Seastrap.UI.Elements.About;
using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    public class MainWindowViewModel : NotifyPropertyChangedViewModel
    {
        public ICommand OpenAboutCommand => new RelayCommand(OpenAbout);
        
        public ICommand SaveSettingsCommand => new RelayCommand(() => SaveSettings());
        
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
                    {
                        // re-raise so the toggle snaps back to off
                        OnPropertyChanged(nameof(TestModeEnabled));
                        return;
                    }
                }

                App.LaunchSettings.TestModeFlag.Active = value;
                OnPropertyChanged(nameof(TestModeEnabled));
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
            // settings process. a failed save must not launch with the
            // old on-disk settings as if the new ones had applied.
            if (!SaveSettings())
                return;

            LaunchRobloxAfterClose = true;

            RequestCloseWindowEvent?.Invoke(this, EventArgs.Empty);
        }

        /// <returns>
        /// True only when every settings file reached disk and every
        /// pending task completed. On failure the error has already
        /// been shown (JsonManager's message box for IO failures, a
        /// message box here for task failures) and the "saved" notice
        /// is not raised.
        /// </returns>
        private bool SaveSettings()
        {
            const string LOG_IDENT = "MainWindowViewModel::SaveSettings";

            try
            {
                App.Settings.Save();
                if (!App.Settings.LastSaveSucceeded)
                    return false;

                App.State.Save();
                if (!App.State.LastSaveSucceeded)
                    return false;

                App.FastFlags.Save();
                if (!App.FastFlags.LastSaveSucceeded)
                    return false;
            }
            catch (Exception ex)
            {
                // non-IO save failures throw out of JsonManager.Save
                // instead of showing its message box
                App.Logger.WriteLine(LOG_IDENT, "Failed to save settings");
                App.Logger.WriteException(LOG_IDENT, ex);

                Frontend.ShowMessageBox(
                    String.Format(Strings.Bootstrapper_JsonManagerSaveFailed, nameof(Settings), ex.Message),
                    MessageBoxImage.Warning);

                return false;
            }

            // one failing task must not skip the remaining tasks, lose
            // the pending list, or crash the settings window: log it,
            // tell the user, and keep it pending so a later save retries
            var completedTasks = new List<string>();
            bool allTasksSucceeded = true;

            foreach (var pair in App.PendingSettingTasks.ToList())
            {
                var task = pair.Value;

                try
                {
                    if (task.Changed)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Executing pending task '{task}'");
                        task.Execute();
                    }

                    completedTasks.Add(pair.Key);
                }
                catch (Exception ex)
                {
                    allTasksSucceeded = false;

                    App.Logger.WriteLine(LOG_IDENT, $"Pending task '{task}' failed");
                    App.Logger.WriteException(LOG_IDENT, ex);

                    Frontend.ShowMessageBox(
                        String.Format(Strings.Bootstrapper_JsonManagerSaveFailed, task, ex.Message),
                        MessageBoxImage.Warning);
                }
            }

            foreach (string key in completedTasks)
                App.PendingSettingTasks.Remove(key);

            if (!allTasksSucceeded)
                return false;

            RequestSaveNoticeEvent?.Invoke(this, EventArgs.Empty);

            return true;
        }
    }
}
