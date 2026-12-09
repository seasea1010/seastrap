using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using Microsoft.Win32;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>One row of a choice ComboBox: a stable id plus its display text.</summary>
    public class LaunchChoiceViewModel
    {
        public string Id { get; set; } = String.Empty;

        public string Display { get; set; } = String.Empty;
    }

    public class PlaceMappingEntryViewModel
    {
        public long PlaceId { get; set; }

        public string Display { get; set; } = String.Empty;
    }

    /// <summary>
    /// Manager section for instance launch extras: account
    /// pinning, export/import, duplicate diff, pre-launch
    /// checklist, per-game auto-select, launch history,
    /// crash auto-restart, argument presets, bulk launch and
    /// desktop shortcuts. Everything here acts on the instance
    /// selected in the instances section above it (bulk launch
    /// acts on the checked rows); the parent view model calls
    /// <see cref="Refresh"/> whenever that selection changes.
    /// </summary>
    public class ManagerInstanceLaunchViewModel : NotifyPropertyChangedViewModel
    {
        private const string LOG_IDENT = "ManagerInstanceLaunchViewModel";

        private readonly Action<string> _setStatus;
        private readonly Action _refreshInstances;

        private IReadOnlyList<InstanceEntryViewModel> _instances = new List<InstanceEntryViewModel>();
        private InstanceEntryViewModel? _selected;
        private bool _isBusy;
        private bool _refreshing;

        private LaunchChoiceViewModel? _selectedAccountChoice;
        private LaunchChoiceViewModel? _selectedPresetChoice;
        private LaunchChoiceViewModel? _selectedCompareChoice;
        private PlaceMappingEntryViewModel? _selectedMapping;
        private bool _autoRestartChecked;
        private bool _checklistEnabled;
        private string _newPresetName = String.Empty;
        private string _newPresetChannel = String.Empty;
        private bool _newPresetForce;
        private bool _newPresetVng;
        private bool _newPresetNoVng;
        private bool _newPresetQuiet;
        private string _mappingPlaceIdText = String.Empty;
        private string _mappingGameNameText = String.Empty;
        private string _diffText = String.Empty;
        private string _historySummaryText = String.Empty;

        public ObservableCollection<LaunchChoiceViewModel> AccountChoices { get; } = new();

        public ObservableCollection<LaunchChoiceViewModel> PresetChoices { get; } = new();

        public ObservableCollection<LaunchChoiceViewModel> CompareChoices { get; } = new();

        public ObservableCollection<PlaceMappingEntryViewModel> Mappings { get; } = new();

        public ObservableCollection<string> HistoryLines { get; } = new();

        public ManagerInstanceLaunchViewModel(Action<string> setStatus, Action refreshInstances)
        {
            _gateChangedHandler = () =>
            {
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(CanAct));
            };
            ManagerOperationGate.Subscribe(_gateChangedHandler);
            _setStatus = setStatus;
            _refreshInstances = refreshInstances;

            LaunchSelectedCommand = new AsyncRelayCommand(LaunchSelectedAsync);
            BulkLaunchCommand = new AsyncRelayCommand(BulkLaunchAsync);
            ExportCommand = new AsyncRelayCommand(ExportAsync);
            ImportCommand = new AsyncRelayCommand(ImportAsync);
            CreateShortcutCommand = new RelayCommand(CreateShortcut);
            ShowChecklistCommand = new RelayCommand(ShowChecklist);
            CreatePresetCommand = new RelayCommand(CreatePreset);
            DeletePresetCommand = new RelayCommand(DeletePreset);
            AddMappingCommand = new RelayCommand(AddMapping);
            RemoveMappingCommand = new RelayCommand(RemoveMapping);
            RunDiffCommand = new AsyncRelayCommand(RunDiffAsync);
            ClearHistoryCommand = new RelayCommand(ClearHistory);
        }

        public ICommand LaunchSelectedCommand { get; }

        public ICommand BulkLaunchCommand { get; }

        public ICommand ExportCommand { get; }

        public ICommand ImportCommand { get; }

        public ICommand CreateShortcutCommand { get; }

        public ICommand ShowChecklistCommand { get; }

        public ICommand CreatePresetCommand { get; }

        public ICommand DeletePresetCommand { get; }

        public ICommand AddMappingCommand { get; }

        public ICommand RemoveMappingCommand { get; }

        public ICommand RunDiffCommand { get; }

        public ICommand ClearHistoryCommand { get; }

        public bool CanAct => !IsBusy;

        /// <summary>Claim busy + the shared Manager gate; false
        /// when another section is already operating (checked
        /// again here because confirmation dialogs pump messages
        /// and another operation can start behind them).</summary>
        private bool TryAcquireBusy()
        {
            if (IsBusy)
                return false;

            IsBusy = true;
            return _isBusy;
        }

        private readonly Action _gateChangedHandler;

        // busy also while another Manager section holds the shared
        // operation gate, so deploys/cleanups cannot overlap
        private bool IsBusy
        {
            get => _isBusy || ManagerOperationGate.IsHeldByOther(this);
            set
            {
                if (value)
                {
                    if (!ManagerOperationGate.TryEnter(this))
                    {
                                OnPropertyChanged(nameof(CanAct));
                        return;
                    }

                    _isBusy = true;
                }
                else
                {
                    _isBusy = false;
                    ManagerOperationGate.Exit(this);
                }

                OnPropertyChanged(nameof(CanAct));
            }
        }

        public bool HasSelectedInstance => _selected is not null;

        public Visibility SelectedInstanceVisibility =>
            HasSelectedInstance ? Visibility.Visible : Visibility.Collapsed;

        public Visibility NoSelectedInstanceVisibility =>
            HasSelectedInstance ? Visibility.Collapsed : Visibility.Visible;

        public string SelectedInstanceText => _selected is null
            ? String.Empty
            : String.Format(Strings.Menu_Manager_Launch_SelectedInstance, _selected.Name);

        public LaunchChoiceViewModel? SelectedAccountChoice
        {
            get => _selectedAccountChoice;
            set
            {
                _selectedAccountChoice = value;
                OnPropertyChanged(nameof(SelectedAccountChoice));

                if (_refreshing || _selected is null || value is null)
                    return;

                long userId = long.TryParse(value.Id, out long parsed) ? parsed : 0;

                if (!InstanceLaunchService.SetPinnedAccount(_selected.Id, userId))
                {
                    ShowError();
                    Refresh(_instances, _selected);
                    return;
                }

                // pinning takes effect immediately: the pinned
                // account becomes the active one right away
                if (userId > 0)
                    InstanceLaunchService.ApplyPinnedAccount(_selected.Id);

                _setStatus(userId > 0
                    ? String.Format(Strings.Menu_Manager_Launch_AccountPinned, value.Display, _selected.Name)
                    : String.Format(Strings.Menu_Manager_Launch_AccountUnpinned, _selected.Name));
            }
        }

        public LaunchChoiceViewModel? SelectedPresetChoice
        {
            get => _selectedPresetChoice;
            set
            {
                _selectedPresetChoice = value;
                OnPropertyChanged(nameof(SelectedPresetChoice));

                if (_refreshing || _selected is null || value is null)
                    return;

                if (!InstanceLaunchService.AssignPreset(_selected.Id, value.Id))
                {
                    ShowError();
                    Refresh(_instances, _selected);
                    return;
                }

                _setStatus(String.IsNullOrEmpty(value.Id)
                    ? String.Format(Strings.Menu_Manager_Launch_PresetUnassigned, _selected.Name)
                    : String.Format(Strings.Menu_Manager_Launch_PresetAssigned, value.Display, _selected.Name));
            }
        }

        public LaunchChoiceViewModel? SelectedCompareChoice
        {
            get => _selectedCompareChoice;
            set
            {
                _selectedCompareChoice = value;
                OnPropertyChanged(nameof(SelectedCompareChoice));
            }
        }

        public PlaceMappingEntryViewModel? SelectedMapping
        {
            get => _selectedMapping;
            set
            {
                _selectedMapping = value;
                OnPropertyChanged(nameof(SelectedMapping));
            }
        }

        public bool AutoRestartChecked
        {
            get => _autoRestartChecked;
            set
            {
                _autoRestartChecked = value;
                OnPropertyChanged(nameof(AutoRestartChecked));

                if (_refreshing || _selected is null)
                    return;

                if (!InstanceLaunchService.SetAutoRestart(_selected.Id, value))
                {
                    ShowError();
                    Refresh(_instances, _selected);
                }
            }
        }

        public bool ChecklistEnabled
        {
            get => _checklistEnabled;
            set
            {
                _checklistEnabled = value;
                OnPropertyChanged(nameof(ChecklistEnabled));

                if (_refreshing)
                    return;

                if (!InstanceLaunchService.SetPreLaunchChecklistEnabled(value))
                {
                    ShowError();
                    Refresh(_instances, _selected);
                }
            }
        }

        public string NewPresetName
        {
            get => _newPresetName;
            set
            {
                _newPresetName = value ?? String.Empty;
                OnPropertyChanged(nameof(NewPresetName));
            }
        }

        public string NewPresetChannel
        {
            get => _newPresetChannel;
            set
            {
                _newPresetChannel = value ?? String.Empty;
                OnPropertyChanged(nameof(NewPresetChannel));
            }
        }

        public bool NewPresetForce
        {
            get => _newPresetForce;
            set
            {
                _newPresetForce = value;
                OnPropertyChanged(nameof(NewPresetForce));
            }
        }

        public bool NewPresetVng
        {
            get => _newPresetVng;
            set
            {
                _newPresetVng = value;
                OnPropertyChanged(nameof(NewPresetVng));

                // -vng and -novng contradict each other
                if (value && _newPresetNoVng)
                {
                    _newPresetNoVng = false;
                    OnPropertyChanged(nameof(NewPresetNoVng));
                }
            }
        }

        public bool NewPresetNoVng
        {
            get => _newPresetNoVng;
            set
            {
                _newPresetNoVng = value;
                OnPropertyChanged(nameof(NewPresetNoVng));

                if (value && _newPresetVng)
                {
                    _newPresetVng = false;
                    OnPropertyChanged(nameof(NewPresetVng));
                }
            }
        }

        public bool NewPresetQuiet
        {
            get => _newPresetQuiet;
            set
            {
                _newPresetQuiet = value;
                OnPropertyChanged(nameof(NewPresetQuiet));
            }
        }

        public string MappingPlaceIdText
        {
            get => _mappingPlaceIdText;
            set
            {
                _mappingPlaceIdText = value ?? String.Empty;
                OnPropertyChanged(nameof(MappingPlaceIdText));
            }
        }

        public string MappingGameNameText
        {
            get => _mappingGameNameText;
            set
            {
                _mappingGameNameText = value ?? String.Empty;
                OnPropertyChanged(nameof(MappingGameNameText));
            }
        }

        public string DiffText
        {
            get => _diffText;
            private set
            {
                _diffText = value ?? String.Empty;
                OnPropertyChanged(nameof(DiffText));
                OnPropertyChanged(nameof(DiffVisibility));
            }
        }

        public Visibility DiffVisibility =>
            String.IsNullOrEmpty(DiffText) ? Visibility.Collapsed : Visibility.Visible;

        public string HistorySummaryText
        {
            get => _historySummaryText;
            private set
            {
                _historySummaryText = value ?? String.Empty;
                OnPropertyChanged(nameof(HistorySummaryText));
            }
        }

        public Visibility HistoryVisibility =>
            HistoryLines.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        public Visibility NoHistoryVisibility =>
            HistoryLines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility MappingsVisibility =>
            Mappings.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        // ------------------------------------------------ refresh

        public void Refresh(IReadOnlyList<InstanceEntryViewModel> instances, InstanceEntryViewModel? selected)
        {
            _instances = instances;
            _selected = selected;
            _refreshing = true;

            try
            {
                var store = InstanceLaunchService.LoadSnapshot();
                var extras = selected is null
                    ? new InstanceLaunchExtras()
                    : InstanceLaunchService.GetExtras(selected.Id);

                AccountChoices.Clear();
                AccountChoices.Add(new LaunchChoiceViewModel
                {
                    Id = "0",
                    Display = Strings.Menu_Manager_Launch_AccountNone
                });

                foreach (var account in App.Accounts.RegisteredAccounts)
                {
                    string display = !String.IsNullOrEmpty(account.DisplayName)
                        ? $"{account.DisplayName} (@{account.Username})"
                        : $"@{account.Username}";

                    AccountChoices.Add(new LaunchChoiceViewModel
                    {
                        Id = account.UserId.ToString(CultureInfo.InvariantCulture),
                        Display = display
                    });
                }

                SelectedAccountChoice = AccountChoices.FirstOrDefault(
                    c => c.Id == extras.PinnedAccountUserId.ToString(CultureInfo.InvariantCulture))
                    ?? AccountChoices[0];

                PresetChoices.Clear();
                PresetChoices.Add(new LaunchChoiceViewModel
                {
                    Id = String.Empty,
                    Display = Strings.Menu_Manager_Launch_PresetNone
                });

                foreach (var preset in store.Presets)
                {
                    PresetChoices.Add(new LaunchChoiceViewModel
                    {
                        Id = preset.Id,
                        Display = $"{preset.Name} ({InstanceLaunchService.DescribePreset(preset)})"
                    });
                }

                SelectedPresetChoice = PresetChoices.FirstOrDefault(
                    c => String.Equals(c.Id, extras.LaunchPresetId, StringComparison.OrdinalIgnoreCase))
                    ?? PresetChoices[0];

                CompareChoices.Clear();
                CompareChoices.Add(new LaunchChoiceViewModel
                {
                    Id = String.Empty,
                    Display = Strings.Menu_Manager_Instance_DefaultName_Entry
                });

                foreach (var instance in instances)
                {
                    if (selected is not null && instance.Id == selected.Id)
                        continue;

                    CompareChoices.Add(new LaunchChoiceViewModel
                    {
                        Id = instance.Id,
                        Display = instance.Name
                    });
                }

                SelectedCompareChoice = CompareChoices[0];

                AutoRestartChecked = extras.AutoRestartOnCrash;
                ChecklistEnabled = store.PreLaunchChecklistEnabled;

                Mappings.Clear();

                foreach (var pair in store.PlaceInstanceMap.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (!long.TryParse(pair.Key, out long placeId))
                        continue;

                    string instanceName = instances
                        .FirstOrDefault(x => String.Equals(x.Id, pair.Value, StringComparison.OrdinalIgnoreCase))
                        ?.Name ?? pair.Value;
                    string gameName = store.PlaceNames.TryGetValue(pair.Key, out string? name) && !String.IsNullOrEmpty(name)
                        ? name
                        : String.Format(Strings.Menu_Manager_Launch_MappingPlaceFallback, placeId);

                    Mappings.Add(new PlaceMappingEntryViewModel
                    {
                        PlaceId = placeId,
                        Display = String.Format(Strings.Menu_Manager_Launch_MappingRow, gameName, placeId, instanceName)
                    });
                }

                SelectedMapping = null;
                RefreshHistory();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to refresh instance launch extras");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
            finally
            {
                _refreshing = false;
            }

            OnPropertyChanged(nameof(HasSelectedInstance));
            OnPropertyChanged(nameof(SelectedInstanceVisibility));
            OnPropertyChanged(nameof(NoSelectedInstanceVisibility));
            OnPropertyChanged(nameof(SelectedInstanceText));
            OnPropertyChanged(nameof(MappingsVisibility));
        }

        private void RefreshHistory()
        {
            var history = InstanceLaunchService.LoadHistory();

            HistoryLines.Clear();

            foreach (var entry in history.AsEnumerable().Reverse().Take(10))
                HistoryLines.Add(FormatHistoryEntry(entry));

            var measured = history.Where(e => e.AppearanceMs is not null).ToList();

            HistorySummaryText = measured.Count == 0
                ? Strings.Menu_Manager_Launch_HistoryNoMeasurements
                : String.Format(
                    Strings.Menu_Manager_Launch_HistorySummary,
                    measured.Count,
                    measured.Average(e => e.AppearanceMs!.Value) / 1000.0,
                    history.Count(e => e.Outcome == "Crashed"));

            OnPropertyChanged(nameof(HistoryVisibility));
            OnPropertyChanged(nameof(NoHistoryVisibility));
        }

        private static string FormatHistoryEntry(LaunchHistoryEntry entry)
        {
            string when = entry.StartedUtc.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.CurrentCulture);
            string instance = String.IsNullOrEmpty(entry.InstanceName)
                ? Strings.Menu_Manager_Instance_DefaultName_Entry
                : entry.InstanceName;
            string place = entry.PlaceId > 0
                ? String.Format(Strings.Menu_Manager_Launch_HistoryPlace, entry.PlaceId)
                : String.Empty;
            string appearance = entry.AppearanceMs is null
                ? Strings.Menu_Manager_Launch_HistoryNoAppearance
                : String.Format(Strings.Menu_Manager_Launch_HistoryAppearance, entry.AppearanceMs.Value / 1000.0);
            string outcome = entry.Outcome switch
            {
                "Running" => Strings.Menu_Manager_Launch_OutcomeRunning,
                "Exited" => Strings.Menu_Manager_Launch_OutcomeExited,
                "Crashed" => String.Format(Strings.Menu_Manager_Launch_OutcomeCrashed, entry.ExitCode?.ToString() ?? "?"),
                "ShortExit" => Strings.Menu_Manager_Launch_OutcomeShortExit,
                "Timeout" => Strings.Menu_Manager_Launch_OutcomeTimeout,
                _ => entry.Outcome
            };
            string restarted = entry.Restarted
                ? Strings.Menu_Manager_Launch_HistoryRestarted
                : String.Empty;

            return $"{when} · {instance}{place} · {appearance} · {outcome}{restarted}";
        }

        // ------------------------------------------------ actions

        private RobloxInstance? ResolveSelected()
        {
            if (_selected is null)
                return null;

            try
            {
                return InstanceManager.LoadAll()
                    .FirstOrDefault(x => String.Equals(x.Id, _selected.Id, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to resolve the selected instance");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private void ShowError()
            => Frontend.ShowMessageBox(
                String.Format(Strings.Menu_Manager_ActionFailed, String.Empty),
                MessageBoxImage.Error);

        private async Task LaunchSelectedAsync()
        {
            var instance = ResolveSelected();

            if (instance is null || IsBusy)
                return;

            if (!TryAcquireBusy())
                return;

            try
            {
                await InstanceLaunchService.LaunchInstanceAsync(instance);
                _setStatus(String.Format(Strings.Menu_Manager_Launch_Launched, instance.Name));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Instance launch failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_LaunchFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task BulkLaunchAsync()
        {
            if (IsBusy)
                return;

            var checkedIds = _instances.Where(x => x.IsBulkChecked).Select(x => x.Id).ToList();
            var all = InstanceManager.LoadAll();
            var targets = checkedIds.Count > 0
                ? all.Where(x => checkedIds.Contains(x.Id)).ToList()
                : all;

            if (targets.Count == 0)
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_BulkNone, MessageBoxImage.Warning);
                return;
            }

            string confirm = String.Format(Strings.Menu_Manager_Launch_BulkConfirm, targets.Count);

            if (!App.Settings.Prop.EnableMultiInstance)
                confirm += Environment.NewLine + Environment.NewLine
                    + Strings.Menu_Manager_Launch_BulkMultiInstanceOff;

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Question, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            if (!TryAcquireBusy())
                return;

            try
            {
                var (started, failed) = await InstanceLaunchService.LaunchInstancesAsync(targets);
                _setStatus(String.Format(Strings.Menu_Manager_Launch_BulkResult, started, failed));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Bulk launch failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_LaunchFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task ExportAsync()
        {
            var instance = ResolveSelected();

            if (instance is null || IsBusy)
                return;

            var dialog = new SaveFileDialog
            {
                FileName = $"{instance.Name}.zip",
                Filter = $"{Strings.FileTypes_ZipArchive}|*.zip"
            };

            if (dialog.ShowDialog() != true)
                return;

            if (!TryAcquireBusy())
                return;

            try
            {
                int written = await Task.Run(() => InstanceTransferService.Export(instance, dialog.FileName));

                if (written < 0)
                {
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_ExportFailed, MessageBoxImage.Error);
                    return;
                }

                _setStatus(String.Format(Strings.Menu_Manager_Launch_Exported, instance.Name, written));
                Utilities.OpenInExplorer(dialog.FileName, select: true);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Instance export failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_ExportFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private async Task ImportAsync()
        {
            if (IsBusy)
                return;

            var dialog = new OpenFileDialog
            {
                Filter = $"{Strings.FileTypes_ZipArchive}|*.zip"
            };

            if (dialog.ShowDialog() != true)
                return;

            if (!TryAcquireBusy())
                return;

            try
            {
                var imported = await Task.Run(() => InstanceTransferService.Import(dialog.FileName));

                if (imported is null)
                {
                    Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_ImportFailed, MessageBoxImage.Error);
                    return;
                }

                _refreshInstances();
                _setStatus(String.Format(Strings.Menu_Manager_Launch_Imported, imported.Name));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Instance import failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_ImportFailed, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void CreateShortcut()
        {
            var instance = ResolveSelected();

            if (instance is null || IsBusy)
                return;

            try
            {
                string path = InstanceLaunchService.CreateInstanceShortcut(instance);
                _setStatus(String.Format(Strings.Menu_Manager_Launch_ShortcutCreated, Path.GetFileName(path)));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to create the instance shortcut");
                App.Logger.WriteException(LOG_IDENT, ex);
                ShowError();
            }
        }

        private void ShowChecklist()
        {
            var instance = ResolveSelected();

            if (_selected is not null && instance is null)
            {
                ShowError();
                _refreshInstances();
                return;
            }

            Frontend.ShowMessageBox(
                InstanceLaunchService.BuildChecklist(instance),
                MessageBoxImage.Information);
        }

        private void CreatePreset()
        {
            if (!InstanceLaunchService.IsUsableChannel((NewPresetChannel ?? String.Empty).Trim()))
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_PresetChannelInvalid, MessageBoxImage.Warning);
                return;
            }

            var preset = InstanceLaunchService.CreatePreset(
                NewPresetName, NewPresetChannel, NewPresetForce, NewPresetVng, NewPresetNoVng, NewPresetQuiet);

            if (preset is null)
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_PresetCreateFailed, MessageBoxImage.Warning);
                return;
            }

            NewPresetName = String.Empty;
            NewPresetChannel = String.Empty;
            NewPresetForce = false;
            NewPresetVng = false;
            NewPresetNoVng = false;
            NewPresetQuiet = false;

            Refresh(_instances, _selected);

            // assign the new preset to the selected instance right
            // away; creating one here is almost always for it
            if (_selected is not null)
            {
                SelectedPresetChoice = PresetChoices.FirstOrDefault(
                    c => String.Equals(c.Id, preset.Id, StringComparison.OrdinalIgnoreCase));
            }

            _setStatus(String.Format(Strings.Menu_Manager_Launch_PresetCreated, preset.Name));
        }

        private void DeletePreset()
        {
            var choice = SelectedPresetChoice;

            if (choice is null || String.IsNullOrEmpty(choice.Id) || IsBusy)
                return;

            string confirm = String.Format(Strings.Menu_Manager_Launch_PresetDeleteConfirm, choice.Display);

            if (Frontend.ShowMessageBox(confirm, MessageBoxImage.Warning, MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            if (!InstanceLaunchService.DeletePreset(choice.Id))
            {
                ShowError();
                return;
            }

            Refresh(_instances, _selected);
            _setStatus(Strings.Menu_Manager_Launch_PresetDeleted);
        }

        private void AddMapping()
        {
            if (_selected is null)
                return;

            if (!long.TryParse((MappingPlaceIdText ?? String.Empty).Trim(), out long placeId) || placeId <= 0)
            {
                Frontend.ShowMessageBox(Strings.Menu_Manager_Launch_MappingPlaceIdInvalid, MessageBoxImage.Warning);
                return;
            }

            if (!InstanceLaunchService.SetPlaceMapping(placeId, _selected.Id, MappingGameNameText))
            {
                ShowError();
                return;
            }

            MappingPlaceIdText = String.Empty;
            MappingGameNameText = String.Empty;
            Refresh(_instances, _selected);
            _setStatus(String.Format(Strings.Menu_Manager_Launch_MappingAdded, placeId, _selected.Name));
        }

        private void RemoveMapping()
        {
            if (SelectedMapping is null)
                return;

            if (!InstanceLaunchService.RemovePlaceMapping(SelectedMapping.PlaceId))
            {
                ShowError();
                return;
            }

            Refresh(_instances, _selected);
            _setStatus(Strings.Menu_Manager_Launch_MappingRemoved);
        }

        private async Task RunDiffAsync()
        {
            var instance = ResolveSelected();

            if (instance is null || IsBusy)
                return;

            string compareId = SelectedCompareChoice?.Id ?? String.Empty;
            RobloxInstance? other = String.IsNullOrEmpty(compareId)
                ? null
                : InstanceManager.LoadAll()
                    .FirstOrDefault(x => String.Equals(x.Id, compareId, StringComparison.OrdinalIgnoreCase));

            if (!String.IsNullOrEmpty(compareId) && other is null)
            {
                ShowError();
                _refreshInstances();
                return;
            }

            if (!TryAcquireBusy())
                return;

            try
            {
                DiffText = await Task.Run(() => InstanceLaunchService.BuildDiff(instance, other));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Instance diff failed");
                App.Logger.WriteException(LOG_IDENT, ex);
                ShowError();
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ClearHistory()
        {
            if (IsBusy || HistoryLines.Count == 0)
                return;

            if (Frontend.ShowMessageBox(
                    Strings.Menu_Manager_Launch_HistoryClearConfirm,
                    MessageBoxImage.Warning, MessageBoxButton.YesNo, MessageBoxResult.No)
                != MessageBoxResult.Yes)
                return;

            if (!InstanceLaunchService.ClearHistory())
            {
                ShowError();
                return;
            }

            RefreshHistory();
            _setStatus(Strings.Menu_Manager_Launch_HistoryCleared);
        }
    }
}
