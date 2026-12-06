using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

using Seastrap.UI.Elements.About;
using System.Windows;

namespace Seastrap.UI.ViewModels.Installer
{
    internal class LaunchMenuViewModel : NotifyPropertyChangedViewModel
    {
        public int MaxNews => 2;

        public Visibility NewsPanelVisible { get; set; }

        public Visibility NewsVisible { get; set; } = Visibility.Hidden;

        public List<NewsItem> _newsfeed { get; set; } = new();

        public event EventHandler<NextAction>? CloseWindowRequest;

        public string Version => string.Format(Strings.Menu_About_Version, App.Version);

        public List<NewsItem> Newsfeed
        {
            get => _newsfeed;
            set => _newsfeed = value.Take(MaxNews).ToList();
        }

        private readonly ActivityData? _lastActivity;

        public Visibility RejoinVisibility => _lastActivity is null ? Visibility.Collapsed : Visibility.Visible;

        public string LastServerDescription { get; private set; } = string.Empty;

        public Visibility LastServerDescriptionVisibility => String.IsNullOrEmpty(LastServerDescription) ? Visibility.Collapsed : Visibility.Visible;

        public ICommand RejoinServerCommand => new RelayCommand(RejoinServer);

        public ObservableCollection<FavoriteGame> Favorites { get; } = new();

        public Visibility FavoritesVisibility => Favorites.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        public ICommand LaunchFavoriteCommand => new RelayCommand<FavoriteGame>(LaunchFavorite);

        public LaunchMenuViewModel(bool newsfeedVisible)
        {
            NewsPanelVisible = newsfeedVisible ? Visibility.Visible : Visibility.Collapsed;

            foreach (var favorite in App.Favorites.Favorites)
                Favorites.Add(favorite);

            var lastEntry = ActivityHistoryManager.GetEntries().FirstOrDefault();

            if (lastEntry is not null && lastEntry.PlaceId != 0 && !String.IsNullOrEmpty(lastEntry.JobId))
            {
                _lastActivity = lastEntry.ToActivityData();
                _ = LoadLastServerDescriptionAsync();
            }
        }

        private async Task LoadLastServerDescriptionAsync()
        {
            if (_lastActivity is null || _lastActivity.UniverseId == 0)
                return;

            try
            {
                await UniverseDetails.FetchSingle(_lastActivity.UniverseId);

                var details = UniverseDetails.LoadFromCache(_lastActivity.UniverseId);

                if (details?.Data?.Name is string name && !String.IsNullOrEmpty(name))
                {
                    LastServerDescription = name;
                    OnPropertyChanged(nameof(LastServerDescription));
                    OnPropertyChanged(nameof(LastServerDescriptionVisibility));
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("LaunchMenuViewModel::LoadLastServerDescriptionAsync", "Failed to fetch the last game's details");
                App.Logger.WriteException("LaunchMenuViewModel::LoadLastServerDescriptionAsync", ex);
            }
        }

        private bool _launchInProgress;

        private void RejoinServer()
        {
            if (_lastActivity is null || _launchInProgress)
                return;

            _launchInProgress = true;

            // same rejoin behaviour as the game history window: hand the invite
            // deeplink for the last server straight to the player. Only
            // close the menu when the player actually started.
            if (_lastActivity.TryRejoinServer())
                CloseWindowRequest?.Invoke(this, NextAction.Terminate);
            else
                _launchInProgress = false;
        }

        private async void LaunchFavorite(FavoriteGame? favorite)
        {
            if (favorite is null || _launchInProgress)
                return;

            _launchInProgress = true;

            try
            {
                await GameLauncher.LaunchGameAsync(favorite.PlaceId);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("LaunchMenuViewModel::LaunchFavorite", $"Failed to launch favorite place {favorite.PlaceId}");
                App.Logger.WriteException("LaunchMenuViewModel::LaunchFavorite", ex);

                _launchInProgress = false;
                return;
            }

            CloseWindowRequest?.Invoke(this, NextAction.Terminate);
        }

        public void RaiseNewsLoaded()
        {
            OnPropertyChanged(nameof(Newsfeed));
            ShowNews();
        }

        private async void ShowNews()
        {
            // this is pretty gross
            // essentially when WPF loads an image it likes to render
            // it supermassively for a split second so we have this brief
            // delay + fade in to try and mitigate that from visibly showing
            await Task.Delay(250);
            NewsVisible = Visibility.Visible;
            OnPropertyChanged(nameof(NewsVisible));
        }

        public ICommand LaunchSettingsCommand => new RelayCommand(() => CloseWindowRequest?.Invoke(this, NextAction.LaunchSettings));

        public ICommand LaunchRobloxCommand => new RelayCommand(() => CloseWindowRequest?.Invoke(this, NextAction.LaunchRoblox));

        public ICommand LaunchRobloxStudioCommand => new RelayCommand(() => CloseWindowRequest?.Invoke(this, NextAction.LaunchRobloxStudio));

        public ICommand LaunchAboutCommand => new RelayCommand(() => new MainWindow().ShowDialog());

        public ICommand LaunchGroupCommand => new RelayCommand(() => Utilities.ShellExecute(StaticContent.RobloxGroupURL));

        public ICommand LaunchNewsCommand => new RelayCommand(() => Utilities.ShellExecute(StaticContent.NewsURL));
    }
}
