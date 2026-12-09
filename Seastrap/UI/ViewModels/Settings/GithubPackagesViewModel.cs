using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    /// <summary>
    /// One registered GitHub-installed package as shown in the list,
    /// with its update badge when a newer release is known.
    /// </summary>
    public class GithubPackageEntryViewModel : NotifyPropertyChangedViewModel
    {
        private readonly GithubPackageEntry _entry;

        private readonly Func<bool>? _canAct;

        public GithubPackageEntryViewModel(
            GithubPackageEntry entry,
            Func<GithubPackageEntry, Task> updateAsync,
            Action<GithubPackageEntry> forget,
            Func<bool>? canAct = null)
        {
            _entry = entry;
            _canAct = canAct;
            UpdateCommand = new AsyncRelayCommand(() => updateAsync(_entry), () => _canAct?.Invoke() ?? true);
            // forgetting mid-install would orphan the install flow
            ForgetCommand = new RelayCommand(() => forget(_entry), () => _canAct?.Invoke() ?? true);
        }

        public void RefreshCanAct()
        {
            UpdateCommand.NotifyCanExecuteChanged();
            ForgetCommand.NotifyCanExecuteChanged();
        }

        public string Name => _entry.Name;

        public string SourceText => $"{_entry.Source} @ {_entry.Tag}";

        public bool UpdateAvailable => _entry.UpdateAvailable;

        public string UpdateBadgeText => String.Format(
            Strings.Menu_GithubPackages_UpdateAvailableBadge, _entry.LatestKnownTag);

        public Visibility UpdateVisibility => UpdateAvailable ? Visibility.Visible : Visibility.Collapsed;

        public AsyncRelayCommand UpdateCommand { get; }
        public RelayCommand ForgetCommand { get; }
    }

    /// <summary>
    /// The "install from GitHub" card shared by the Mods page (mods) and
    /// the Appearance page (custom themes): paste a repository or
    /// release-asset URL, confirm what will be installed, and see
    /// update badges for everything installed this way. Update checks
    /// run when the page opens (throttled in the service) and on manual
    /// refresh only; they never pop a dialog.
    /// </summary>
    public class GithubPackagesViewModel : NotifyPropertyChangedViewModel
    {
        private const string LOG_IDENT = "GithubPackagesViewModel";

        private readonly GithubPackageKind _kind;
        private readonly Action<string>? _onThemeInstalled;
        private bool _isBusy;
        private bool _isChecking;
        private string _urlInput = String.Empty;
        private string _statusText = String.Empty;

        public GithubPackagesViewModel(GithubPackageKind kind, Action<string>? onThemeInstalled = null)
        {
            _kind = kind;
            _onThemeInstalled = onThemeInstalled;

            InstallCommand = new AsyncRelayCommand(InstallFromUrlAsync, () => !IsBusy && !String.IsNullOrWhiteSpace(UrlInput));
            RefreshCommand = new AsyncRelayCommand(() => CheckForUpdatesAsync(force: true), () => !IsBusy && !IsChecking);

            ReloadEntries();

            // check on settings open; the service throttles this per
            // repository and does nothing at all when nothing is
            // registered, so opening the page costs no API quota in the
            // common case
            _ = CheckForUpdatesAsync(force: false);
        }

        public string TitleText => _kind == GithubPackageKind.Theme
            ? Strings.Menu_GithubPackages_Theme_Title
            : Strings.Menu_GithubPackages_Mod_Title;

        public string DescriptionText => _kind == GithubPackageKind.Theme
            ? Strings.Menu_GithubPackages_Theme_Description
            : Strings.Menu_GithubPackages_Mod_Description;

        public string UrlInput
        {
            get => _urlInput;
            set
            {
                _urlInput = value ?? String.Empty;
                OnPropertyChanged(nameof(UrlInput));
                InstallCommand.NotifyCanExecuteChanged();
            }
        }

        public string StatusText
        {
            get => _statusText;
            private set
            {
                _statusText = value ?? String.Empty;
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(StatusVisibility));
            }
        }

        public Visibility StatusVisibility => String.IsNullOrEmpty(StatusText) ? Visibility.Collapsed : Visibility.Visible;

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                _isBusy = value;
                OnPropertyChanged(nameof(IsBusy));
                InstallCommand.NotifyCanExecuteChanged();
                RefreshCommand.NotifyCanExecuteChanged();

                foreach (var entry in Entries)
                    entry.RefreshCanAct();
            }
        }

        public bool IsChecking
        {
            get => _isChecking;
            private set
            {
                _isChecking = value;
                OnPropertyChanged(nameof(IsChecking));
                RefreshCommand.NotifyCanExecuteChanged();
            }
        }

        public ObservableCollection<GithubPackageEntryViewModel> Entries { get; } = new();

        public Visibility EntriesVisibility => Entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        public Visibility NoEntriesVisibility => Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        public AsyncRelayCommand InstallCommand { get; }
        public AsyncRelayCommand RefreshCommand { get; }

        public void ReloadEntries()
        {
            Entries.Clear();

            foreach (var entry in GithubPackageService.LoadEntries()
                         .Where(e => e.Kind == _kind)
                         .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                Entries.Add(new GithubPackageEntryViewModel(entry, UpdateEntryAsync, ForgetEntry, () => !IsBusy));
            }

            OnPropertyChanged(nameof(EntriesVisibility));
            OnPropertyChanged(nameof(NoEntriesVisibility));
        }

        private async Task InstallFromUrlAsync()
        {
            string input = (UrlInput ?? String.Empty).Trim();

            if (input.Length == 0)
                return;

            GithubPackageSource source;

            try
            {
                source = GithubPackageService.ParseInput(input);
            }
            catch (GithubPackageException ex)
            {
                StatusText = ex.Message;
                Frontend.ShowMessageBox(EscapeMarkdown(ex.Message), MessageBoxImage.Error);
                return;
            }

            var existing = GithubPackageService.FindEntry(_kind, source.Owner, source.Repo);

            if (await InstallFlowAsync(source, existing))
                UrlInput = String.Empty;
        }

        private async Task UpdateEntryAsync(GithubPackageEntry entry)
        {
            if (IsBusy)
                return;

            // one-click update: re-run the install flow against the
            // repository's latest release, replacing this entry
            var source = new GithubPackageSource { Owner = entry.Owner, Repo = entry.Repo };
            await InstallFlowAsync(source, entry);
        }

        /// <summary>
        /// Resolve -> download -> validate -> confirm -> install.
        /// Returns true when a package was installed.
        /// </summary>
        private async Task<bool> InstallFlowAsync(GithubPackageSource source, GithubPackageEntry? existingEntry)
        {
            if (IsBusy)
                return false;

            IsBusy = true;
            string? zipPath = null;

            // downloads are size-capped but can still be slow on a bad
            // connection; bound the whole flow so the card cannot wedge
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));

            try
            {
                StatusText = Strings.Menu_GithubPackages_Status_Resolving;
                var candidate = await GithubPackageService.ResolveAsync(source, _kind, timeout.Token);

                StatusText = Strings.Menu_GithubPackages_Status_Downloading;
                zipPath = await GithubPackageService.DownloadAsync(candidate, timeout.Token);

                var plan = GithubPackageService.InspectArchive(zipPath, candidate, existingEntry);

                string confirmMessage = BuildConfirmMessage(plan, existingEntry);

                var result = Frontend.ShowMessageBox(
                    confirmMessage, MessageBoxImage.Question, MessageBoxButton.YesNo, MessageBoxResult.No);

                if (result != MessageBoxResult.Yes)
                {
                    StatusText = Strings.Menu_GithubPackages_Status_Cancelled;
                    return false;
                }

                StatusText = Strings.Menu_GithubPackages_Status_Installing;
                var entry = await GithubPackageService.InstallAsync(plan, zipPath, existingEntry, timeout.Token);

                ReloadEntries();
                StatusText = String.Format(Strings.Menu_GithubPackages_Status_Installed, entry.Name, entry.Tag);

                if (_kind == GithubPackageKind.Theme)
                    _onThemeInstalled?.Invoke(entry.Name);

                return true;
            }
            catch (GithubPackageException ex)
            {
                StatusText = ex.Message;
                Frontend.ShowMessageBox(EscapeMarkdown(ex.Message), MessageBoxImage.Error);
                return false;
            }
            catch (OperationCanceledException)
            {
                StatusText = Strings.Menu_GithubPackages_Error_TimedOut;
                Frontend.ShowMessageBox(Strings.Menu_GithubPackages_Error_TimedOut, MessageBoxImage.Error);
                return false;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "GitHub package install failed");
                App.Logger.WriteException(LOG_IDENT, ex);

                string message = String.Format(Strings.Menu_GithubPackages_Error_InstallFailed, ex.Message);
                StatusText = message;
                Frontend.ShowMessageBox(EscapeMarkdown(message), MessageBoxImage.Error);
                return false;
            }
            finally
            {
                IsBusy = false;

                if (zipPath is not null)
                {
                    try
                    {
                        File.Delete(zipPath);
                    }
                    catch
                    {
                        // best effort cleanup only
                    }
                }
            }
        }

        private string BuildConfirmMessage(GithubPackagePlan plan, GithubPackageEntry? existingEntry)
        {
            var candidate = plan.Candidate;
            string displayName = _kind == GithubPackageKind.Theme
                ? plan.SuggestedInstallName ?? candidate.Repo
                : candidate.Repo;

            string format = _kind == GithubPackageKind.Theme
                ? Strings.Menu_GithubPackages_Confirm_Theme
                : Strings.Menu_GithubPackages_Confirm_Mod;

            var message = new StringBuilder(String.Format(format,
                EscapeMarkdown(displayName),
                EscapeMarkdown($"{candidate.Owner}/{candidate.Repo}"),
                EscapeMarkdown(candidate.Tag),
                EscapeMarkdown(candidate.AssetName),
                GithubPackageService.FormatBytes(candidate.AssetSize),
                plan.Files.Count));

            if (existingEntry is not null)
            {
                message.Append("\n\n").Append(String.Format(
                    Strings.Menu_GithubPackages_Confirm_UpdateLine,
                    EscapeMarkdown(existingEntry.Tag),
                    EscapeMarkdown(candidate.Tag)));
            }

            if (plan.OverwriteFiles.Count > 0)
            {
                string names = String.Join(", ", plan.OverwriteFiles.Take(5).Select(EscapeMarkdown));

                if (plan.OverwriteFiles.Count > 5)
                    names += ", ...";

                message.Append("\n\n").Append(String.Format(
                    Strings.Menu_GithubPackages_Confirm_OverwriteLine,
                    plan.OverwriteFiles.Count, names));
            }

            message.Append("\n\n").Append(Strings.Menu_GithubPackages_Confirm_TrustWarning);

            return message.ToString();
        }

        private void ForgetEntry(GithubPackageEntry entry)
        {
            if (IsBusy)
                return;

            var result = Frontend.ShowMessageBox(
                String.Format(Strings.Menu_GithubPackages_Confirm_Forget, EscapeMarkdown(entry.Name)),
                MessageBoxImage.Question, MessageBoxButton.YesNo, MessageBoxResult.No);

            if (result != MessageBoxResult.Yes)
                return;

            GithubPackageService.ForgetEntry(entry.Id);
            ReloadEntries();
            StatusText = String.Format(Strings.Menu_GithubPackages_Status_Forgotten, entry.Name);
        }

        private async Task CheckForUpdatesAsync(bool force)
        {
            if (IsChecking)
                return;

            if (Entries.Count == 0)
            {
                if (force)
                    StatusText = Strings.Menu_GithubPackages_NoPackages;

                return;
            }

            IsChecking = true;

            try
            {
                if (force)
                    StatusText = Strings.Menu_GithubPackages_Status_Checking;

                var result = await GithubPackageService.CheckForUpdatesAsync(_kind, force);

                ReloadEntries();

                // the automatic check stays quiet unless there is
                // something to act on; a manual refresh always reports
                if (result.RateLimited)
                    StatusText = Strings.Menu_GithubPackages_Error_RateLimited;
                else if (result.UpdatesAvailable > 0)
                    StatusText = String.Format(Strings.Menu_GithubPackages_Status_UpdatesAvailable, result.UpdatesAvailable);
                else if (force && result.FailedRepositories > 0)
                    StatusText = Strings.Menu_GithubPackages_Status_CheckFailed;
                else if (force)
                    StatusText = Strings.Menu_GithubPackages_Status_UpToDate;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "GitHub package update check failed");
                App.Logger.WriteException(LOG_IDENT, ex);

                if (force)
                    StatusText = Strings.Menu_GithubPackages_Status_CheckFailed;
            }
            finally
            {
                IsChecking = false;
            }
        }

        // the message box renders markdown, so names coming from GitHub
        // (underscores, brackets, ...) must not be read as formatting
        private static string EscapeMarkdown(string value)
            => value.Replace("\\", "\\\\")
                .Replace("_", "\\_")
                .Replace("*", "\\*")
                .Replace("[", "\\[")
                .Replace("]", "\\]")
                .Replace("`", "\\`");
    }
}
