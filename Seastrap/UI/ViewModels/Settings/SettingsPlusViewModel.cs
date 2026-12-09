using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>One row of the keyboard-shortcut list (item 76).</summary>
    public class ShortcutRowViewModel : NotifyPropertyChangedViewModel
    {
        public string ActionId { get; }
        public string ActionName { get; }

        private bool _capturing;
        public bool Capturing
        {
            get => _capturing;
            set
            {
                _capturing = value;
                OnPropertyChanged(nameof(Capturing));
                OnPropertyChanged(nameof(GestureText));
            }
        }

        public string GestureText => _capturing
            ? Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_PressKeys
            : KeyboardShortcutService.GestureFor(ActionId);

        public ICommand ChangeCommand { get; }
        public ICommand ResetCommand { get; }

        public ShortcutRowViewModel(string actionId, string actionName,
            Action<ShortcutRowViewModel> onChange, Action<ShortcutRowViewModel> onReset)
        {
            ActionId = actionId;
            ActionName = actionName;
            ChangeCommand = new RelayCommand(() => onChange(this));
            ResetCommand = new RelayCommand(() => onReset(this));
        }

        public void Refresh() => OnPropertyChanged(nameof(GestureText));
    }

    /// <summary>One weekday toggle of the profile schedule editor.</summary>
    public class ScheduleDayViewModel : NotifyPropertyChangedViewModel
    {
        public int Bit { get; }
        public string Label { get; }

        private bool _isChecked;
        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                _isChecked = value;
                OnPropertyChanged(nameof(IsChecked));
            }
        }

        public ScheduleDayViewModel(int bit, string label)
        {
            Bit = bit;
            Label = label;
        }
    }

    /// <summary>Startup-page choice (item 77): a navigation tag + label.</summary>
    public class StartupPageOption
    {
        public string Tag { get; }
        public string Label { get; }

        public StartupPageOption(string tag, string label)
        {
            Tag = tag;
            Label = label;
        }
    }

    /// <summary>Detected sync-folder choice (item 74).</summary>
    public class SyncFolderOption
    {
        public string Label { get; }
        public string Path { get; }
        public string Display => $"{Label}: {Path}";

        public SyncFolderOption(string label, string path)
        {
            Label = label;
            Path = path;
        }
    }

    /// <summary>
    /// View model for the settings-plus control on the Tide page:
    /// generational backups (71), settings diff (72), profiles and
    /// schedule switching (73), extra backup destinations (74),
    /// search history (75), keyboard shortcuts (76), startup page
    /// (77), window placement / DPI (78, 79) and accessibility (80).
    /// All settings writes go through SettingsTransfer /
    /// SettingsBackupService, so secrets never enter a backup,
    /// profile or folder copy and are never overwritten by one.
    /// </summary>
    public class SettingsPlusViewModel : NotifyPropertyChangedViewModel
    {
        public SettingsPlusViewModel()
        {
            RefreshBackups();
            RefreshProfiles();
            RefreshSearchHistory();
            RefreshSyncFolders();
            BuildShortcutRows();
            BuildScheduleDays();
        }

        /// <summary>Re-read lists that may have changed while the
        /// page was not shown (searches run, backups taken).</summary>
        public void Refresh()
        {
            RefreshBackups();
            RefreshProfiles();
            RefreshSearchHistory();
            RefreshSyncFolders();
            OnPropertyChanged(nameof(DisplayInfoText));
            OnPropertyChanged(nameof(HighContrastNote));
        }

        private string _status = String.Empty;
        public string Status
        {
            get => _status;
            private set
            {
                _status = value ?? String.Empty;
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusVisibility));
            }
        }

        public Visibility StatusVisibility =>
            String.IsNullOrEmpty(_status) ? Visibility.Collapsed : Visibility.Visible;

        private void RefreshAfterSettingsApplied()
        {
            OnPropertyChanged(String.Empty);
            RefreshBackups();
            RefreshProfiles();

            try
            {
                FontHelper.ApplyToAllWindows();
                AccessibilityHelper.ApplyToAllWindows();
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("SettingsPlusViewModel::RefreshAfterSettingsApplied", ex);
            }
        }

        private bool Confirm(string message) =>
            Frontend.ShowMessageBox(message, MessageBoxImage.Question,
                MessageBoxButton.YesNo, MessageBoxResult.No) == MessageBoxResult.Yes;

        // ---- 71: generational backups

        public bool BackupAutoEnabled
        {
            get => App.Settings.Prop.SettingsBackupAutoEnabled;
            set
            {
                App.Settings.Prop.SettingsBackupAutoEnabled = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(BackupAutoEnabled));
            }
        }

        public int[] BackupKeepChoices { get; } = { 3, 5, 10, 20, 50 };

        public int BackupKeepCount
        {
            get => App.Settings.Prop.SettingsBackupKeepCount;
            set
            {
                App.Settings.Prop.SettingsBackupKeepCount = Math.Clamp(value, 1, 50);
                App.Settings.Save();
                OnPropertyChanged(nameof(BackupKeepCount));
            }
        }

        public ObservableCollection<SettingsBackupService.BackupEntry> Backups { get; } = new();

        private SettingsBackupService.BackupEntry? _selectedBackup;
        public SettingsBackupService.BackupEntry? SelectedBackup
        {
            get => _selectedBackup;
            set
            {
                _selectedBackup = value;
                OnPropertyChanged(nameof(SelectedBackup));
                OnPropertyChanged(nameof(BackupActionsEnabled));
            }
        }

        public bool BackupActionsEnabled => _selectedBackup is not null;

        public string BackupDirectoryText => SettingsBackupService.BackupDirectory;

        private void RefreshBackups()
        {
            string? selectedPath = _selectedBackup?.Path;
            Backups.Clear();

            foreach (var entry in SettingsBackupService.ListBackups())
                Backups.Add(entry);

            SelectedBackup = Backups.FirstOrDefault(b => b.Path == selectedPath)
                ?? Backups.FirstOrDefault();
            OnPropertyChanged(nameof(BackupDirectoryText));
        }

        public ICommand CreateBackupCommand => new RelayCommand(() =>
        {
            string? path = SettingsBackupService.CreateBackup("manual", force: true);
            RefreshBackups();
            Status = path is not null
                ? string.Format(Strings.Menu_Bloxstrap_SettingsPlus_Backup_Created,
                    Path.GetFileName(path))
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
        });

        public ICommand RestoreBackupCommand => new RelayCommand(() =>
        {
            if (_selectedBackup is null)
                return;

            ShowDiffForBackup(_selectedBackup);

            if (!Confirm(string.Format(
                    Strings.Menu_Bloxstrap_SettingsPlus_Backup_RestoreConfirm,
                    _selectedBackup.FileName)))
                return;

            bool ok = SettingsBackupService.RestoreBackup(_selectedBackup.Path,
                out int imported, out int skipped);
            RefreshAfterSettingsApplied();
            Status = ok
                ? string.Format(Strings.Menu_Bloxstrap_SettingsPlus_Applied, imported, skipped)
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
        });

        public ICommand DeleteBackupCommand => new RelayCommand(() =>
        {
            if (_selectedBackup is null)
                return;

            if (!Confirm(string.Format(
                    Strings.Menu_Bloxstrap_SettingsPlus_Backup_DeleteConfirm,
                    _selectedBackup.FileName)))
                return;

            Status = SettingsBackupService.DeleteBackup(_selectedBackup.Path)
                ? Strings.Menu_Bloxstrap_SettingsPlus_Backup_Deleted
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
            RefreshBackups();
        });

        public ICommand OpenBackupFolderCommand => new RelayCommand(() =>
        {
            try
            {
                Directory.CreateDirectory(SettingsBackupService.BackupDirectory);
                Utilities.OpenInExplorer(SettingsBackupService.BackupDirectory);
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("SettingsPlusViewModel::OpenBackupFolder", ex);
                Status = Strings.Menu_Bloxstrap_SettingsPlus_Failed;
            }
        });

        // ---- 72: diff view

        public ObservableCollection<string> DiffLines { get; } = new();

        private string _diffTitle = String.Empty;
        public string DiffTitle
        {
            get => _diffTitle;
            private set
            {
                _diffTitle = value ?? String.Empty;
                OnPropertyChanged(nameof(DiffTitle));
                OnPropertyChanged(nameof(DiffVisibility));
            }
        }

        public Visibility DiffVisibility =>
            DiffLines.Count > 0 || !String.IsNullOrEmpty(_diffTitle)
                ? Visibility.Visible
                : Visibility.Collapsed;

        private void ShowDiff(string title, System.Text.Json.Nodes.JsonObject other)
        {
            DiffLines.Clear();

            foreach (var entry in SettingsBackupService.DiffAgainst(other))
                DiffLines.Add(entry.Display);

            if (DiffLines.Count == 0)
                DiffLines.Add(Strings.Menu_Bloxstrap_SettingsPlus_Diff_None);

            DiffTitle = string.Format(
                Strings.Menu_Bloxstrap_SettingsPlus_Diff_Title, title);
            OnPropertyChanged(nameof(DiffVisibility));
        }

        private void ShowDiffForBackup(SettingsBackupService.BackupEntry entry)
        {
            if (SettingsBackupService.TryReadBackup(entry.Path, out var node))
                ShowDiff(entry.FileName, node!);
            else
                Status = Strings.Menu_Bloxstrap_SettingsPlus_Failed;
        }

        public ICommand DiffBackupCommand => new RelayCommand(() =>
        {
            if (_selectedBackup is not null)
                ShowDiffForBackup(_selectedBackup);
        });

        // ---- 74: extra destinations

        public string BackupFolder
        {
            get => App.Settings.Prop.SettingsBackupFolder;
            private set
            {
                App.Settings.Prop.SettingsBackupFolder = value ?? String.Empty;
                App.Settings.Save();
                OnPropertyChanged(nameof(BackupFolder));
                OnPropertyChanged(nameof(FolderActionsEnabled));
            }
        }

        public bool FolderActionsEnabled => !String.IsNullOrWhiteSpace(BackupFolder);

        public ObservableCollection<SyncFolderOption> SyncFolders { get; } = new();

        public Visibility SyncFoldersVisibility =>
            SyncFolders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        private void RefreshSyncFolders()
        {
            SyncFolders.Clear();

            foreach (var (label, path) in SettingsBackupService.DetectSyncFolders())
                SyncFolders.Add(new SyncFolderOption(label, path));

            OnPropertyChanged(nameof(SyncFoldersVisibility));
        }

        public ICommand ChooseBackupFolderCommand => new RelayCommand(() =>
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog();

            if (!String.IsNullOrWhiteSpace(BackupFolder) && Directory.Exists(BackupFolder))
                dialog.SelectedPath = BackupFolder;

            if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                BackupFolder = dialog.SelectedPath;
        });

        public ICommand UseSyncFolderCommand => new RelayCommand<string>(path =>
        {
            if (!String.IsNullOrWhiteSpace(path))
                BackupFolder = path;
        });

        public ICommand BackupToFolderCommand => new RelayCommand(() =>
        {
            string? path = SettingsBackupService.BackupToFolder(BackupFolder);
            Status = path is not null
                ? string.Format(Strings.Menu_Bloxstrap_SettingsPlus_Folder_BackupDone,
                    Path.GetFileName(path))
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
        });

        public ICommand RestoreFromFolderCommand => new RelayCommand(() =>
        {
            var latest = SettingsBackupService.ListBackups(BackupFolder).FirstOrDefault();

            if (latest is null)
            {
                Status = Strings.Menu_Bloxstrap_SettingsPlus_Folder_None;
                return;
            }

            ShowDiffForBackup(latest);

            if (!Confirm(string.Format(
                    Strings.Menu_Bloxstrap_SettingsPlus_Backup_RestoreConfirm,
                    latest.FileName)))
                return;

            bool ok = SettingsBackupService.RestoreBackup(latest.Path,
                out int imported, out int skipped);
            RefreshAfterSettingsApplied();
            Status = ok
                ? string.Format(Strings.Menu_Bloxstrap_SettingsPlus_Applied, imported, skipped)
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
        });

        // ---- 73: profiles + schedule

        public ObservableCollection<SettingsProfile> Profiles { get; } = new();
        public ObservableCollection<SettingsProfileSchedule> Schedules { get; } = new();
        public ObservableCollection<ScheduleDayViewModel> ScheduleDays { get; } = new();

        private SettingsProfile? _selectedProfile;
        public SettingsProfile? SelectedProfile
        {
            get => _selectedProfile;
            set
            {
                _selectedProfile = value;
                OnPropertyChanged(nameof(SelectedProfile));
                OnPropertyChanged(nameof(ProfileActionsEnabled));
            }
        }

        public bool ProfileActionsEnabled => _selectedProfile is not null;

        public string ActiveProfileText =>
            String.IsNullOrEmpty(SettingsProfileService.ActiveProfileName)
                ? Strings.Menu_Bloxstrap_SettingsPlus_Profile_NoneActive
                : string.Format(Strings.Menu_Bloxstrap_SettingsPlus_Profile_Active,
                    SettingsProfileService.ActiveProfileName);

        private string _newProfileName = String.Empty;
        public string NewProfileName
        {
            get => _newProfileName;
            set
            {
                _newProfileName = value ?? String.Empty;
                OnPropertyChanged(nameof(NewProfileName));
            }
        }

        private string _scheduleTime = "09:00";
        public string ScheduleTime
        {
            get => _scheduleTime;
            set
            {
                _scheduleTime = value ?? String.Empty;
                OnPropertyChanged(nameof(ScheduleTime));
            }
        }

        private SettingsProfileSchedule? _selectedSchedule;
        public SettingsProfileSchedule? SelectedSchedule
        {
            get => _selectedSchedule;
            set
            {
                _selectedSchedule = value;
                OnPropertyChanged(nameof(SelectedSchedule));
            }
        }

        private void RefreshProfiles()
        {
            string? selectedName = _selectedProfile?.Name;
            Profiles.Clear();

            foreach (var profile in SettingsProfileService.Profiles)
                Profiles.Add(profile);

            SelectedProfile = Profiles.FirstOrDefault(p => p.Name == selectedName)
                ?? Profiles.FirstOrDefault();

            var selectedSchedule = _selectedSchedule;
            Schedules.Clear();

            foreach (var schedule in SettingsProfileService.Schedules)
                Schedules.Add(schedule);

            // keep the selection across reloads (add/delete/refresh
            // rebuild the list with fresh objects)
            SelectedSchedule = selectedSchedule is null
                ? null
                : Schedules.FirstOrDefault(s =>
                    s.ProfileName == selectedSchedule.ProfileName
                    && s.DaysMask == selectedSchedule.DaysMask
                    && s.StartMinutes == selectedSchedule.StartMinutes);

            OnPropertyChanged(nameof(ActiveProfileText));
        }

        private void BuildScheduleDays()
        {
            // Monday-first labels from the current culture
            var format = CultureInfo.CurrentCulture.DateTimeFormat;
            var days = new[]
            {
                DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday,
                DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday,
                DayOfWeek.Sunday
            };

            foreach (var day in days)
            {
                ScheduleDays.Add(new ScheduleDayViewModel(
                    SettingsProfileService.DayBit(day),
                    format.GetShortestDayName(day)));
            }
        }

        public ICommand CreateProfileCommand => new RelayCommand(() =>
        {
            if (!SettingsProfileService.IsValidName(NewProfileName))
            {
                Status = Strings.Menu_Bloxstrap_SettingsPlus_Profile_InvalidName;
                return;
            }

            bool ok = SettingsProfileService.CreateProfileFromCurrent(NewProfileName.Trim());
            Status = ok
                ? string.Format(Strings.Menu_Bloxstrap_SettingsPlus_Profile_Created,
                    NewProfileName.Trim())
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;

            if (ok)
                NewProfileName = String.Empty;

            RefreshProfiles();
        });

        public ICommand ApplyProfileCommand => new RelayCommand(() =>
        {
            if (_selectedProfile is null)
                return;

            if (SettingsProfileService.TryGetProfileObject(_selectedProfile.Name, out var node))
                ShowDiff(_selectedProfile.Name, node!);

            if (!Confirm(string.Format(
                    Strings.Menu_Bloxstrap_SettingsPlus_Profile_ApplyConfirm,
                    _selectedProfile.Name)))
                return;

            bool ok = SettingsProfileService.ApplyProfile(_selectedProfile.Name,
                out int imported, out int skipped);
            RefreshAfterSettingsApplied();
            Status = ok
                ? string.Format(Strings.Menu_Bloxstrap_SettingsPlus_Applied, imported, skipped)
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
        });

        public ICommand DeleteProfileCommand => new RelayCommand(() =>
        {
            if (_selectedProfile is null)
                return;

            if (!Confirm(string.Format(
                    Strings.Menu_Bloxstrap_SettingsPlus_Profile_DeleteConfirm,
                    _selectedProfile.Name)))
                return;

            Status = SettingsProfileService.DeleteProfile(_selectedProfile.Name)
                ? Strings.Menu_Bloxstrap_SettingsPlus_Profile_Deleted
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
            RefreshProfiles();
        });

        public ICommand AddScheduleCommand => new RelayCommand(() =>
        {
            if (_selectedProfile is null)
            {
                Status = Strings.Menu_Bloxstrap_SettingsPlus_Profile_InvalidName;
                return;
            }

            int daysMask = ScheduleDays.Where(d => d.IsChecked).Sum(d => d.Bit);

            if (daysMask == 0
                || !TimeSpan.TryParseExact(ScheduleTime.Trim(), @"hh\:mm",
                    CultureInfo.InvariantCulture, out var time)
                || time < TimeSpan.Zero || time >= TimeSpan.FromDays(1))
            {
                Status = Strings.Menu_Bloxstrap_SettingsPlus_Schedule_Invalid;
                return;
            }

            bool ok = SettingsProfileService.AddSchedule(
                _selectedProfile.Name, daysMask, (int)time.TotalMinutes);
            Status = ok
                ? Strings.Menu_Bloxstrap_SettingsPlus_Schedule_Added
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
            RefreshProfiles();
        });

        public ICommand DeleteScheduleCommand => new RelayCommand(() =>
        {
            if (_selectedSchedule is null)
                return;

            Status = SettingsProfileService.RemoveSchedule(_selectedSchedule)
                ? Strings.Menu_Bloxstrap_SettingsPlus_Schedule_Deleted
                : Strings.Menu_Bloxstrap_SettingsPlus_Failed;
            RefreshProfiles();
        });

        // ---- 75: search history

        public ObservableCollection<string> SearchHistory { get; } = new();

        public Visibility SearchHistoryVisibility =>
            SearchHistory.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        private void RefreshSearchHistory()
        {
            SearchHistory.Clear();

            foreach (string term in SettingsUiStateService.SearchHistory)
                SearchHistory.Add(term);

            OnPropertyChanged(nameof(SearchHistoryVisibility));
        }

        public ICommand ClearSearchHistoryCommand => new RelayCommand(() =>
        {
            SettingsUiStateService.ClearSearchHistory();
            RefreshSearchHistory();
            Status = Strings.Menu_Bloxstrap_SettingsPlus_SearchHistory_Cleared;
        });

        // ---- 76: keyboard shortcuts

        public ObservableCollection<ShortcutRowViewModel> ShortcutRows { get; } = new();

        private ShortcutRowViewModel? _capturingRow;

        public bool IsCapturingShortcut => _capturingRow is not null;

        private string ActionName(string actionId) => actionId switch
        {
            KeyboardShortcutService.Save => Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_Save,
            KeyboardShortcutService.SaveAndLaunch => Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_SaveAndLaunch,
            KeyboardShortcutService.CloseWindow => Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_Close,
            KeyboardShortcutService.FocusSearch => Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_FocusSearch,
            KeyboardShortcutService.NextPage => Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_NextPage,
            KeyboardShortcutService.PreviousPage => Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_PreviousPage,
            _ => actionId
        };

        private void BuildShortcutRows()
        {
            ShortcutRows.Clear();

            foreach (var action in KeyboardShortcutService.Actions)
            {
                ShortcutRows.Add(new ShortcutRowViewModel(
                    action.Id, ActionName(action.Id),
                    row =>
                    {
                        CancelCapture();
                        _capturingRow = row;
                        row.Capturing = true;
                        Status = Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_CaptureHint;
                    },
                    row =>
                    {
                        SettingsUiStateService.SetShortcutBinding(row.ActionId, null);
                        row.Refresh();
                    }));
            }
        }

        public void CancelCapture()
        {
            if (_capturingRow is not null)
                _capturingRow.Capturing = false;

            _capturingRow = null;
        }

        /// <summary>
        /// Feed a key press to shortcut capture. Returns true when
        /// the press was consumed (assigned, rejected or cancelled).
        /// </summary>
        public bool HandleCaptureKey(KeyEventArgs e)
        {
            if (_capturingRow is null)
                return false;

            Key key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (KeyboardShortcutService.IsModifierKey(key))
                return true; // wait for the actual key

            var row = _capturingRow;

            if (key == Key.Escape)
            {
                CancelCapture();
                return true;
            }

            string gesture = KeyboardShortcutService.Format(
                e.KeyboardDevice.Modifiers, key);

            if (!KeyboardShortcutService.IsAssignable(gesture))
            {
                Status = Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_Invalid;
                return true;
            }

            if (!KeyboardShortcutService.TryAssign(row.ActionId, gesture, out string? conflict))
            {
                Status = string.Format(
                    Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_Conflict,
                    ActionName(conflict ?? ""));
                return true;
            }

            CancelCapture();
            row.Refresh();
            Status = string.Format(
                Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_Assigned,
                row.ActionName, gesture);
            return true;
        }

        public ICommand ResetShortcutsCommand => new RelayCommand(() =>
        {
            CancelCapture();
            SettingsUiStateService.ResetShortcutBindings();

            foreach (var row in ShortcutRows)
                row.Refresh();

            Status = Strings.Menu_Bloxstrap_SettingsPlus_Shortcuts_ResetDone;
        });

        // ---- 77: startup page

        public IReadOnlyList<StartupPageOption> StartupPages { get; } = new[]
        {
            new StartupPageOption("integrations", Strings.Menu_Integrations_Title),
            new StartupPageOption("games", Strings.Menu_Games_Title),
            new StartupPageOption("appearance", Strings.Menu_Appearance_Title),
            new StartupPageOption("mods", Strings.Menu_Mods_Title),
            new StartupPageOption("fastflags", Strings.Menu_FastFlags_Title),
            new StartupPageOption("shortcuts", Strings.Common_Shortcuts),
            new StartupPageOption("accounts", Strings.Menu_Accounts_Title),
            new StartupPageOption("manager", Strings.Menu_Manager_Title),
            new StartupPageOption("bootstrapper", Strings.Menu_Behaviour_Title),
            new StartupPageOption("pcspecs", Strings.Menu_PcSpecs_Title),
            new StartupPageOption("diagnostics", Strings.Menu_Diagnostics_Title),
            new StartupPageOption("platform", Strings.Platform_Title),
            new StartupPageOption("tide", "Tide"),
            new StartupPageOption("last",
                Strings.Menu_Bloxstrap_SettingsPlus_Startup_LastPage)
        };

        public string StartupPageTag
        {
            get => App.Settings.Prop.StartupSettingsPage;
            set
            {
                if (String.IsNullOrWhiteSpace(value))
                    return;

                App.Settings.Prop.StartupSettingsPage = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(StartupPageTag));
            }
        }

        // ---- 78/79: window placement + DPI

        private static Window? SettingsWindow =>
            Application.Current?.Windows.OfType<Window>()
                .FirstOrDefault(w => w is UI.Elements.Settings.MainWindow)
            ?? Application.Current?.MainWindow;

        public string DisplayInfoText
        {
            get
            {
                var window = SettingsWindow;
                int dpi = window is not null
                    ? WindowPlacementHelper.CurrentDpiPercent(window)
                    : 100;

                return string.Format(
                    Strings.Menu_Bloxstrap_SettingsPlus_Display_Info,
                    dpi,
                    WindowPlacementHelper.MonitorCount,
                    WindowPlacementHelper.MonitorSummary);
            }
        }

        public ICommand FitWindowCommand => new RelayCommand(() =>
        {
            var window = SettingsWindow;

            if (window is null)
                return;

            WindowPlacementHelper.FitToCurrentMonitor(window);
            OnPropertyChanged(nameof(DisplayInfoText));
            Status = Strings.Menu_Bloxstrap_SettingsPlus_Display_Fitted;
        });

        public ICommand ResetWindowPlacementCommand => new RelayCommand(() =>
        {
            var window = SettingsWindow;

            if (window is null)
                return;

            App.State.Prop.SettingsWindow = new Models.Persistable.WindowState();
            App.State.Save();

            window.WindowState = System.Windows.WindowState.Normal;
            window.Width = 1000;
            window.Height = 580;

            var work = SystemParameters.WorkArea;
            window.Left = work.Left + Math.Max(0, (work.Width - window.Width) / 2);
            window.Top = work.Top + Math.Max(0, (work.Height - window.Height) / 2);

            Status = Strings.Menu_Bloxstrap_SettingsPlus_Display_ResetDone;
        });

        // ---- 80: accessibility

        public int[] FontScaleChoices => AccessibilityHelper.FontScaleChoices;

        public int FontScalePercent
        {
            get => App.Settings.Prop.UiFontScalePercent;
            set
            {
                App.Settings.Prop.UiFontScalePercent = Math.Clamp(value, 80, 150);
                App.Settings.Save();
                OnPropertyChanged(nameof(FontScalePercent));
                AccessibilityHelper.ApplyToAllWindows();
            }
        }

        public bool HighContrast
        {
            get => App.Settings.Prop.UiHighContrast;
            set
            {
                App.Settings.Prop.UiHighContrast = value;
                App.Settings.Save();
                OnPropertyChanged(nameof(HighContrast));
                AccessibilityHelper.ApplyContrast();
            }
        }

        public string HighContrastNote => SystemParameters.HighContrast
            ? Strings.Menu_Bloxstrap_SettingsPlus_Accessibility_WindowsHighContrastOn
            : String.Empty;
    }
}
