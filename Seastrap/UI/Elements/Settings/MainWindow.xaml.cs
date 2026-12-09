using System.Collections;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

using Wpf.Ui.Controls;
using Wpf.Ui.Controls.Interfaces;
using Wpf.Ui.Mvvm.Contracts;

using Seastrap.UI.Elements.Settings.Pages;
using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : INavigationWindow
    {
        private Models.Persistable.WindowState _state => App.State.Prop.SettingsWindow;

        /// <summary>Page to land on instead of integrations (set by
        /// -notifications / tray quick launch before constructing).</summary>
        public static Type? InitialPageType { get; set; }

        #region Navigation organization (search / pins)

        // Which string-resource prefixes describe each page, so search
        // matches setting names/descriptions in Japanese and English,
        // not just page titles.
        private static readonly Dictionary<string, string[]> NavSearchPrefixes = new()
        {
            ["integrations"] = new[] { "Menu.Integrations." },
            ["bootstrapper"] = new[] { "Menu.Behaviour." },
            // The account page hosts management, profile and
            // Robux/inventory tabs, so all three string families
            // search-match the single accounts entry.
            ["accounts"] = new[] { "Menu.Accounts.", "Menu.Profile.", "Menu.AccountAssets." },
            // The games page hosts the game explorer, play
            // statistics and media tabs, so all four string
            // families search-match the single games entry.
            ["games"] = new[] { "Menu.Games.", "Menu.GameExplorer.", "Menu.PrivateServers.", "Menu.Statistics.", "Menu.Media." },
            ["mods"] = new[] { "Menu.Mods.", "Menu.GithubPackages." },
            ["fastflags"] = new[] { "Menu.FastFlags.", "Menu.PerGameFastFlags.", "Menu.FastFlagEditor." },
            ["appearance"] = new[] { "Menu.Appearance.", "Menu.GithubPackages." },
            ["shortcuts"] = new[] { "Menu.Shortcuts.", "Common.Shortcuts" },
            ["manager"] = new[] { "Menu.Manager." },
            ["pcspecs"] = new[] { "Menu.PcSpecs." },
            ["diagnostics"] = new[] { "Menu.Diagnostics." },
            ["tide"] = new[] { "Menu.Bloxstrap." },
            ["about"] = new[] { "Menu.About." },
            ["platform"] = new[] { "Platform.", "Cli.", "Tray.", "Help.", "Changelog." },
        };

        private readonly Dictionary<string, NavigationItem> _navItemsByTag = new();
        private readonly List<NavigationItem> _pinnedDuplicates = new();
        private NavigationItem? _navHiddenEditorItem;
        private Dictionary<string, string>? _navSearchIndex;

        #endregion Navigation organization (search / pins)

        public MainWindow(bool showAlreadyRunningWarning)
        {
            var viewModel = new MainWindowViewModel();

            viewModel.RequestSaveNoticeEvent += (_, _) => SettingsSavedSnackbar.Show();
            viewModel.RequestCloseWindowEvent += (_, _) => Close();

            DataContext = viewModel;

            InitializeComponent();

            App.Logger.WriteLine("MainWindow", "Initializing settings window");

            InitializeNavigationOrganization();
            InitializeSettingsPlus();

            if (showAlreadyRunningWarning)
                ShowAlreadyRunningSnackbar();

            LoadState();
        }

        #region Navigation organization implementation

        private void InitializeNavigationOrganization()
        {
            foreach (var control in RootNavigation.Items)
            {
                if (control is NavigationItem item && item.Tag is string tag)
                {
                    if (tag == "fastflageditor")
                        _navHiddenEditorItem = item;
                    else
                        _navItemsByTag[tag] = item;
                }
            }

            foreach (var control in RootNavigation.Footer)
            {
                if (control is NavigationItem item && item.Tag is string tag)
                    _navItemsByTag[tag] = item;
            }

            foreach (var item in _navItemsByTag.Values)
                AttachPinContextMenu(item);

            RebuildPinnedDuplicates();
            RefreshNavVisibility();

            // Land on the configured startup page (item 77): with
            // SelectedPageIndex at -1 the navigation does not pick a
            // page itself, and index 0 is the first flat/pinned item
            // instead. Defaults to the integrations page.
            Loaded += (_, _) => RootNavigation.Navigate(InitialPageType ?? StartupPageType());
        }

        /// <summary>
        /// Apply the search filter and pinned-header visibility.
        /// An empty query shows everything; the pinned header only
        /// appears when something pinned is visible.
        /// </summary>
        private void RefreshNavVisibility()
        {
            string query = NormalizeSearchText(NavSearchBox.Text ?? String.Empty);
            bool searching = query.Length > 0;
            int visibleCount = 0;

            bool Matches(string tag) =>
                !searching || SearchHaystack(tag).Contains(query);

            foreach (var pair in _navItemsByTag)
            {
                bool visible = Matches(pair.Key);
                pair.Value.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (visible)
                    visibleCount++;
            }

            foreach (var duplicate in _pinnedDuplicates)
            {
                bool visible = duplicate.Tag is string tag && Matches(tag);
                duplicate.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                if (visible)
                    visibleCount++;
            }

            if (_navHiddenEditorItem is not null)
                _navHiddenEditorItem.Visibility = Visibility.Collapsed;

            PinnedHeader.Visibility =
                _pinnedDuplicates.Any(x => x.Visibility == Visibility.Visible)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            NavSearchNoResults.Visibility =
                searching && visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;

            NavSearchHistoryPanel.Visibility =
                !searching && SettingsUiStateService.SearchHistory.Count > 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }

        private void NavSearchBox_TextChanged(object sender, TextChangedEventArgs e) =>
            RefreshNavVisibility();

        private void NavSearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                NavSearchBox.Text = String.Empty;
                e.Handled = true;
                return;
            }

            if (e.Key != Key.Enter)
                return;

            SettingsUiStateService.RecordSearch(NavSearchBox.Text);
            RefreshSearchHistoryChips();

            // Jump to the first visible page in display order.
            foreach (var control in RootNavigation.Items.Concat(RootNavigation.Footer))
            {
                if (control is NavigationItem item
                    && item.Visibility == Visibility.Visible
                    && item.PageType is not null
                    && item != _navHiddenEditorItem)
                {
                    RootNavigation.Navigate(item.PageType);
                    item.Focus();
                    e.Handled = true;
                    return;
                }
            }
        }

        private string SearchHaystack(string tag)
        {
            _navSearchIndex ??= BuildSearchIndex();
            return _navSearchIndex.TryGetValue(tag, out string? haystack) ? haystack : String.Empty;
        }

        private Dictionary<string, string> BuildSearchIndex()
        {
            var builders = NavSearchPrefixes.Keys.ToDictionary(
                tag => tag, _ => new StringBuilder());

            // Page titles in the current UI language, plus every
            // setting string under each page's prefixes in English
            // and Japanese, so either language finds the page.
            foreach (var pair in _navItemsByTag)
            {
                if (builders.TryGetValue(pair.Key, out var builder)
                    && pair.Value.Content is string title)
                {
                    builder.Append(title).Append(' ');
                }
            }

            foreach (var culture in new[] { CultureInfo.InvariantCulture, new CultureInfo("ja") })
            {
                var resourceSet = Strings.ResourceManager.GetResourceSet(culture, true, false);
                if (resourceSet is null)
                    continue;

                foreach (DictionaryEntry entry in resourceSet)
                {
                    if (entry.Key is not string key || entry.Value is not string value)
                        continue;

                    foreach (var pair in NavSearchPrefixes)
                    {
                        if (pair.Value.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal)))
                            builders[pair.Key].Append(value).Append(' ');
                    }
                }
            }

            return builders.ToDictionary(
                pair => pair.Key,
                pair => NormalizeSearchText(pair.Value.ToString()));
        }

        /// <summary>
        /// Lowercase, drop whitespace, and fold katakana to hiragana
        /// so 「テーマ」, 「てーま」 and "theme" style queries behave.
        /// </summary>
        private static string NormalizeSearchText(string text)
        {
            var builder = new StringBuilder(text.Length);

            foreach (char c in text)
            {
                if (Char.IsWhiteSpace(c))
                    continue;

                char folded = c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c;
                builder.Append(Char.ToLowerInvariant(folded));
            }

            return builder.ToString();
        }

        private void AttachPinContextMenu(NavigationItem item)
        {
            if (item.PageType is null || item.Tag is not string tag)
                return;

            var menuItem = new System.Windows.Controls.MenuItem();
            menuItem.Click += (_, _) => TogglePin(tag);

            var menu = new System.Windows.Controls.ContextMenu();
            menu.Items.Add(menuItem);
            menu.Opened += (_, _) =>
                menuItem.Header = App.Settings.Prop.PinnedSettingsPages.Contains(tag)
                    ? Strings.Menu_NavPin_Unpin
                    : Strings.Menu_NavPin_Pin;

            item.ContextMenu = menu;
        }

        private void TogglePin(string tag)
        {
            var pinned = App.Settings.Prop.PinnedSettingsPages;

            if (!pinned.Remove(tag))
                pinned.Add(tag);

            App.Settings.Save();

            RebuildPinnedDuplicates();
            RefreshNavVisibility();
        }

        /// <summary>
        /// Pinned pages appear as duplicate items under the pinned
        /// header (the original stays in its flat-list position).
        /// Duplicates share the page type and tag, so navigation and
        /// the active highlight behave the same from either copy.
        /// </summary>
        private void RebuildPinnedDuplicates()
        {
            var items = RootNavigation.Items;

            foreach (var duplicate in _pinnedDuplicates)
                items.Remove(duplicate);

            _pinnedDuplicates.Clear();

            int insertAt = items.IndexOf(PinnedHeader) + 1;

            foreach (string tag in App.Settings.Prop.PinnedSettingsPages)
            {
                if (!_navItemsByTag.TryGetValue(tag, out var original)
                    || original.PageType is null)
                {
                    // Unknown tags from a newer build are ignored.
                    continue;
                }

                var duplicate = new NavigationItem
                {
                    Content = original.Content,
                    Icon = original.Icon,
                    IconFilled = original.IconFilled,
                    PageType = original.PageType,
                    Tag = tag,
                };

                AttachPinContextMenu(duplicate);
                items.Insert(insertAt++, duplicate);
                _pinnedDuplicates.Add(duplicate);
            }
        }

        #endregion Navigation organization implementation

        public void LoadState()
        {
            // Placement memory (item 78): validated against the
            // monitors that exist now, negative-coordinate monitors
            // included, maximised state restored. With no usable
            // saved placement the XAML size/centre-screen defaults
            // stay in effect.
            WindowPlacementHelper.Restore(this, _state);
        }

        private async void ShowAlreadyRunningSnackbar()
        {
            try
            {
                await Task.Delay(500); // wait for everything to finish loading
                AlreadyRunningSnackbar.Show();
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("MainWindow::ShowAlreadyRunningSnackbar", ex);
            }
        }

        #region INavigationWindow methods

        public Frame GetFrame() => RootFrame;

        public INavigation GetNavigation() => RootNavigation;

        public bool Navigate(Type pageType) => RootNavigation.Navigate(pageType);

        public void SetPageService(IPageService pageService) => RootNavigation.PageService = pageService;

        public void ShowWindow() => Show();

        public void CloseWindow() => Close();

        #endregion INavigationWindow methods

        private void WpfUiWindow_Closing(object sender, CancelEventArgs e)
        {
            if (App.FastFlags.Changed || App.PendingSettingTasks.Any())
            {
                var result = Frontend.ShowMessageBox(Strings.Menu_UnsavedChanges, MessageBoxImage.Warning, MessageBoxButton.YesNo);

                if (result != MessageBoxResult.Yes)
                {
                    e.Cancel = true;

                    // the window stays open: the schedule timer must
                    // keep running and no close-time state is saved
                    return;
                }
            }

            _scheduleTimer?.Stop();
            WindowPlacementHelper.Capture(this, _state);

            App.State.Save();
        }

        private void WpfUiWindow_Closed(object sender, EventArgs e)
        {
            try
            {
            if (DataContext is MainWindowViewModel viewModel && viewModel.LaunchRobloxAfterClose)
            {
                // Save and Launch: don't run the bootstrapper inside this
                // settings process, which is already on its way out. Start
                // a fresh Tide process with the normal player launch flag
                // instead (which ProcessLaunchArgs routes to the exact same
                // bootstrapper a plain player launch gets), then terminate
                // as usual.
                App.Logger.WriteLine("MainWindow", "Save and Launch: starting a new process to launch Roblox");

                Process.Start(Paths.Process, "-player");
            }
            else if (App.LaunchSettings.TestModeFlag.Active)
            {
                LaunchHandler.LaunchRoblox(LaunchMode.Player);
                return;
            }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MainWindow", "Failed to launch Roblox after closing the settings window");
                App.Logger.WriteException("MainWindow", ex);

                try
                {
                    Frontend.ShowMessageBox(
                        Strings.Menu_Games_JoinFailed,
                        MessageBoxImage.Error);
                }
                catch
                {
                    // the window is already closed; termination below
                    // must still happen
                }
            }

            App.SoftTerminate();
        }

        #region Settings-plus (items 71-80)

        private DispatcherTimer? _scheduleTimer;

        private void InitializeSettingsPlus()
        {
            AccessibilityHelper.ApplyContrast();
            AccessibilityHelper.ApplyToWindow(this);

            // generational backup on open (item 71, change-deduped)
            SettingsBackupService.CreateAutoBackupIfEnabled();

            // profile schedule catch-up (item 73), then once a
            // minute while the window stays open
            ApplyDueProfileSchedule();
            _scheduleTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            _scheduleTimer.Tick += (_, _) => ApplyDueProfileSchedule();
            _scheduleTimer.Start();

            // last-page tracking for the "last page" startup option
            RootFrame.Navigated += (_, e) =>
            {
                if (e.Content is null)
                    return;

                foreach (var pair in _navItemsByTag)
                {
                    if (pair.Value.PageType == e.Content.GetType())
                    {
                        SettingsUiStateService.RecordLastPage(pair.Key);
                        break;
                    }
                }
            };

            // a search that ends in clicking a page also counts as
            // a search worth remembering (item 75)
            foreach (var item in _navItemsByTag.Values)
            {
                item.PreviewMouseLeftButtonDown += (_, _) =>
                {
                    if (!String.IsNullOrWhiteSpace(NavSearchBox.Text))
                    {
                        SettingsUiStateService.RecordSearch(NavSearchBox.Text);
                        RefreshSearchHistoryChips();
                    }
                };
            }

            RefreshSearchHistoryChips();
            RefreshNavVisibility();

            // keyboard shortcuts (item 76). KeyDown (bubbling), not
            // PreviewKeyDown: the shortcut-capture control handles
            // its presses in PreviewKeyDown first, and a handled
            // press never reaches this handler.
            KeyDown += SettingsWindow_KeyDown;

            // high-DPI / multi-monitor (item 79): keep the window
            // reachable when its scaling factor changes
            DpiChanged += (_, _) => WindowPlacementHelper.OnDpiChanged(this);
        }

        private void ApplyDueProfileSchedule()
        {
            try
            {
                string? applied = SettingsProfileService.ApplyDueSchedule();

                if (applied is not null)
                {
                    FontHelper.ApplyToAllWindows();
                    AccessibilityHelper.ApplyToAllWindows();
                    Frontend.ShowMessageBox(
                        string.Format(Strings.Menu_Bloxstrap_SettingsPlus_Schedule_AppliedNotice, applied),
                        MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("MainWindow", "Profile schedule check failed");
                App.Logger.WriteException("MainWindow", ex);
            }
        }

        private Type StartupPageType()
        {
            string tag = App.Settings.Prop.StartupSettingsPage;

            if (tag == "last")
                tag = SettingsUiStateService.LastPageTag;

            return _navItemsByTag.TryGetValue(tag, out var item) && item.PageType is not null
                ? item.PageType
                : typeof(IntegrationsPage);
        }

        private void RefreshSearchHistoryChips()
        {
            NavSearchHistoryChips.Children.Clear();

            foreach (string term in SettingsUiStateService.SearchHistory)
            {
                var chip = new System.Windows.Controls.Button
                {
                    Content = term,
                    Margin = new Thickness(0, 0, 6, 6),
                    Padding = new Thickness(8, 2, 8, 2),
                    FontSize = 12
                };
                string captured = term;
                chip.Click += (_, _) =>
                {
                    NavSearchBox.Text = captured;
                    NavSearchBox.Focus();
                    NavSearchBox.SelectAll();
                };
                NavSearchHistoryChips.Children.Add(chip);
            }
        }

        private void NavSearchHistoryClear_Click(object sender, RoutedEventArgs e)
        {
            SettingsUiStateService.ClearSearchHistory();
            RefreshSearchHistoryChips();
            RefreshNavVisibility();
        }

        private void SettingsWindow_KeyDown(object sender, KeyEventArgs e)
        {
            string? action = KeyboardShortcutService.Match(e);

            if (action is null || DataContext is not MainWindowViewModel viewModel)
                return;

            switch (action)
            {
                case KeyboardShortcutService.Save:
                    viewModel.SaveSettingsCommand.Execute(null);
                    break;
                case KeyboardShortcutService.SaveAndLaunch:
                    viewModel.SaveAndLaunchCommand.Execute(null);
                    break;
                case KeyboardShortcutService.CloseWindow:
                    viewModel.CloseWindowCommand.Execute(null);
                    break;
                case KeyboardShortcutService.FocusSearch:
                    NavSearchBox.Focus();
                    NavSearchBox.SelectAll();
                    break;
                case KeyboardShortcutService.NextPage:
                    NavigateRelativePage(1);
                    break;
                case KeyboardShortcutService.PreviousPage:
                    NavigateRelativePage(-1);
                    break;
                default:
                    return;
            }

            e.Handled = true;
        }

        private void NavigateRelativePage(int direction)
        {
            // visible pages in display order, pinned duplicates and
            // the hidden editor / command-only about entry excluded
            var tags = new List<string>();
            var seen = new HashSet<string>();

            foreach (var control in RootNavigation.Items.Concat(RootNavigation.Footer))
            {
                if (control is NavigationItem item
                    && item.Visibility == Visibility.Visible
                    && item.PageType is not null
                    && item.Tag is string tag
                    && seen.Add(tag))
                    tags.Add(tag);
            }

            if (tags.Count == 0)
                return;

            string? currentTag = null;
            Type? currentType = RootFrame.Content?.GetType();

            foreach (var pair in _navItemsByTag)
            {
                if (pair.Value.PageType == currentType)
                {
                    currentTag = pair.Key;
                    break;
                }
            }

            int index = currentTag is null ? -1 : tags.IndexOf(currentTag);
            int next = index < 0
                ? (direction > 0 ? 0 : tags.Count - 1)
                : (index + direction + tags.Count) % tags.Count;

            if (_navItemsByTag.TryGetValue(tags[next], out var target)
                && target.PageType is not null)
                RootNavigation.Navigate(target.PageType);
        }

        #endregion Settings-plus (items 71-80)

    }
}
