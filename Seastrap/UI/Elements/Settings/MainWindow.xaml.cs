using System.Collections;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

using Wpf.Ui.Controls;
using Wpf.Ui.Controls.Interfaces;
using Wpf.Ui.Controls.Navigation;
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

        #region Navigation organization (groups / search / pins)

        // Grouped layout, in display order. Tags are the stable
        // FrameworkElement.Tag values declared in MainWindow.xaml.
        private static readonly string[][] NavGroups =
        {
            new[] { "games", "gameexplorer", "media", "statistics" },
            new[] { "appearance", "mods", "fastflags", "shortcuts" },
            new[] { "accounts", "manager", "bootstrapper", "integrations", "pcspecs" },
        };

        // The exact flat order from before grouping existed; turning
        // grouping off in the Tide settings page restores this.
        private static readonly string[] NavLegacyOrder =
        {
            "integrations", "bootstrapper", "accounts", "games", "gameexplorer",
            "mods", "fastflags", "appearance", "shortcuts",
            "statistics", "manager", "media", "pcspecs",
        };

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
            ["games"] = new[] { "Menu.Games." },
            ["gameexplorer"] = new[] { "Menu.GameExplorer.", "Menu.PrivateServers." },
            ["mods"] = new[] { "Menu.Mods.", "Menu.GithubPackages." },
            ["fastflags"] = new[] { "Menu.FastFlags.", "Menu.PerGameFastFlags.", "Menu.FastFlagEditor." },
            ["appearance"] = new[] { "Menu.Appearance.", "Menu.GithubPackages." },
            ["shortcuts"] = new[] { "Menu.Shortcuts.", "Common.Shortcuts" },
            ["statistics"] = new[] { "Menu.Statistics." },
            ["manager"] = new[] { "Menu.Manager." },
            ["media"] = new[] { "Menu.Media." },
            ["pcspecs"] = new[] { "Menu.PcSpecs." },
            ["tide"] = new[] { "Menu.Bloxstrap." },
            ["about"] = new[] { "Menu.About." },
        };

        private readonly Dictionary<string, NavigationItem> _navItemsByTag = new();
        private readonly List<NavigationHeader> _navGroupHeaders = new();
        private readonly List<NavigationItem> _pinnedDuplicates = new();
        private NavigationItem? _navHiddenEditorItem;
        private Dictionary<string, string>? _navSearchIndex;

        #endregion Navigation organization (groups / search / pins)

        public MainWindow(bool showAlreadyRunningWarning)
        {
            var viewModel = new MainWindowViewModel();

            viewModel.RequestSaveNoticeEvent += (_, _) => SettingsSavedSnackbar.Show();
            viewModel.RequestCloseWindowEvent += (_, _) => Close();

            DataContext = viewModel;

            InitializeComponent();

            App.Logger.WriteLine("MainWindow", "Initializing settings window");

            InitializeNavigationOrganization();

            if (showAlreadyRunningWarning)
                ShowAlreadyRunningSnackbar();

            LoadState();
        }

        #region Navigation organization implementation

        private void InitializeNavigationOrganization()
        {
            foreach (var control in RootNavigation.Items)
            {
                if (control is NavigationHeader header)
                {
                    if (header != PinnedHeader)
                        _navGroupHeaders.Add(header);
                }
                else if (control is NavigationItem item && item.Tag is string tag)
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
            ApplyNavLayout();

            SettingsNavLayout.Changed += ApplyNavLayout;
            Closed += (_, _) => SettingsNavLayout.Changed -= ApplyNavLayout;

            // Land on the integrations page, as before grouping: with
            // SelectedPageIndex at -1 the navigation does not pick a
            // page itself, and index 0 is no longer integrations.
            Loaded += (_, _) => RootNavigation.Navigate(typeof(IntegrationsPage));
        }

        /// <summary>
        /// Reorder the navigation items for the current layout
        /// (grouped sections, or the previous flat list) and refresh
        /// header/search visibility. Pinned duplicates stay at the
        /// top in both layouts; in flat layout the group headers are
        /// parked collapsed at the end.
        /// </summary>
        private void ApplyNavLayout()
        {
            var items = RootNavigation.Items;
            var desired = new List<INavigationControl> { PinnedHeader };
            desired.AddRange(_pinnedDuplicates);

            if (App.Settings.Prop.GroupSettingsNavigation)
            {
                for (int group = 0; group < NavGroups.Length && group < _navGroupHeaders.Count; group++)
                {
                    desired.Add(_navGroupHeaders[group]);
                    foreach (string tag in NavGroups[group])
                    {
                        if (_navItemsByTag.TryGetValue(tag, out var item))
                            desired.Add(item);
                    }
                }
            }
            else
            {
                foreach (string tag in NavLegacyOrder)
                {
                    if (_navItemsByTag.TryGetValue(tag, out var item))
                        desired.Add(item);
                }

                desired.AddRange(_navGroupHeaders);
            }

            if (_navHiddenEditorItem is not null)
                desired.Add(_navHiddenEditorItem);

            int insertAt = 0;
            foreach (var control in desired)
            {
                int current = items.IndexOf(control);

                if (current < 0)
                    continue;

                if (current != insertAt)
                    items.Move(current, insertAt);

                insertAt++;
            }

            RefreshNavVisibility();
        }

        /// <summary>
        /// Apply the search filter and header visibility for the
        /// current layout. An empty query shows everything (group
        /// headers only in grouped layout, the pinned header only
        /// when something is pinned).
        /// </summary>
        private void RefreshNavVisibility()
        {
            string query = NormalizeSearchText(NavSearchBox.Text ?? String.Empty);
            bool searching = query.Length > 0;
            bool grouped = App.Settings.Prop.GroupSettingsNavigation;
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

            for (int group = 0; group < NavGroups.Length && group < _navGroupHeaders.Count; group++)
            {
                bool anyVisible = NavGroups[group].Any(tag =>
                    _navItemsByTag.TryGetValue(tag, out var item)
                    && item.Visibility == Visibility.Visible);

                _navGroupHeaders[group].Visibility =
                    grouped && anyVisible ? Visibility.Visible : Visibility.Collapsed;
            }

            NavSearchNoResults.Visibility =
                searching && visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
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
            ApplyNavLayout();
        }

        /// <summary>
        /// Pinned pages appear as duplicate items under the pinned
        /// header (the original stays in its group/flat position).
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
            if (_state.Left > SystemParameters.VirtualScreenWidth)
                _state.Left = 0;

            if (_state.Top > SystemParameters.VirtualScreenHeight)
                _state.Top = 0;

            if (_state.Width > 0)
                this.Width = _state.Width;

            if (_state.Height > 0)
                this.Height = _state.Height;

            if (_state.Left > 0 && _state.Top > 0)
            {
                this.WindowStartupLocation = WindowStartupLocation.Manual;
                this.Left = _state.Left;
                this.Top = _state.Top;
            }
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
                    e.Cancel = true;
            }

            _state.Width = this.Width;
            _state.Height = this.Height;

            _state.Top = this.Top;
            _state.Left = this.Left;

            App.State.Save();
        }

        private void WpfUiWindow_Closed(object sender, EventArgs e)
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

                App.SoftTerminate();
            }
            else if (App.LaunchSettings.TestModeFlag.Active)
                LaunchHandler.LaunchRoblox(LaunchMode.Player);
            else
                App.SoftTerminate();
        }
    }
}
