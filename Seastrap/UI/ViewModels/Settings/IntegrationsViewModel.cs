using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;

using Microsoft.Win32;

using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.Settings
{
    public class IntegrationsViewModel : NotifyPropertyChangedViewModel
    {
        public ICommand AddIntegrationCommand => new RelayCommand(AddIntegration);

        public ICommand DeleteIntegrationCommand => new RelayCommand(DeleteIntegration);

        public ICommand BrowseIntegrationLocationCommand => new RelayCommand(BrowseIntegrationLocation);

        private void AddIntegration()
        {
            CustomIntegrations.Add(new CustomIntegration()
            {
                Name = Strings.Menu_Integrations_Custom_NewIntegration
            });

            SelectedCustomIntegrationIndex = CustomIntegrations.Count - 1;
        }

        private void DeleteIntegration()
        {
            if (SelectedCustomIntegration is null)
                return;

            CustomIntegrations.Remove(SelectedCustomIntegration);

            // -1 when the list is now empty, so the editor/delete
            // button disable instead of pointing at a stale row
            SelectedCustomIntegrationIndex = CustomIntegrations.Count - 1;
        }

        private void BrowseIntegrationLocation()
        {
            if (SelectedCustomIntegration is null)
                return;

            var dialog = new OpenFileDialog
            {
                Filter = $"{Strings.Menu_AllFiles}|*.*"
            };

            if (dialog.ShowDialog() != true)
                return;

            // only replace the placeholder name; a name the user
            // typed themselves must survive picking a location
            if (String.IsNullOrWhiteSpace(SelectedCustomIntegration.Name)
                || SelectedCustomIntegration.Name == Strings.Menu_Integrations_Custom_NewIntegration)
                SelectedCustomIntegration.Name = dialog.SafeFileName;

            SelectedCustomIntegration.Location = dialog.FileName;
            OnPropertyChanged(nameof(SelectedCustomIntegration));
        }

        public bool ActivityTrackingEnabled
        {
            get => App.Settings.Prop.EnableActivityTracking;
            set
            {
                App.Settings.Prop.EnableActivityTracking = value;

                if (!value)
                {
                    ShowServerDetailsEnabled = value;
                    DisableAppPatchEnabled = value;
                    DiscordActivityEnabled = value;
                    DiscordActivityJoinEnabled = value;

                    OnPropertyChanged(nameof(ShowServerDetailsEnabled));
                    OnPropertyChanged(nameof(DisableAppPatchEnabled));
                    OnPropertyChanged(nameof(DiscordActivityEnabled));
                    OnPropertyChanged(nameof(DiscordActivityJoinEnabled));
                }
            }
        }

        public bool ShowServerDetailsEnabled
        {
            get => App.Settings.Prop.ShowServerDetails;
            set => App.Settings.Prop.ShowServerDetails = value;
        }

        // 0 = ipinfo.io (default), 1 = ipgeolocation.io
        public int ServerLocationProviderIndex
        {
            get => App.Settings.Prop.ServerLocationProvider == ServerLocationProvider.IpGeolocation ? 1 : 0;
            set
            {
                App.Settings.Prop.ServerLocationProvider = value == 1
                    ? ServerLocationProvider.IpGeolocation
                    : ServerLocationProvider.IpInfo;

                OnPropertyChanged(nameof(ServerLocationProviderIndex));
                OnPropertyChanged(nameof(IpGeolocationKeyVisibility));
                OnPropertyChanged(nameof(IpGeolocationKeyStatusText));
            }
        }

        public Visibility IpGeolocationKeyVisibility =>
            App.Settings.Prop.ServerLocationProvider == ServerLocationProvider.IpGeolocation
                ? Visibility.Visible
                : Visibility.Collapsed;

        public bool HasIpGeolocationKey => ServerLocationService.HasIpGeolocationKey;

        public Visibility ClearIpGeolocationKeyVisibility =>
            HasIpGeolocationKey ? Visibility.Visible : Visibility.Collapsed;

        public string IpGeolocationKeyStatusText => HasIpGeolocationKey
            ? Strings.Menu_Integrations_ServerLocationKey_Saved
            : Strings.Menu_Integrations_ServerLocationKey_Missing;

        public void SaveIpGeolocationKey(string key)
        {
            ServerLocationService.SaveIpGeolocationKey(key);
            NotifyIpGeolocationKeyChanged();
        }

        public ICommand ClearIpGeolocationKeyCommand => new RelayCommand(() =>
        {
            ServerLocationService.ClearIpGeolocationKey();
            NotifyIpGeolocationKeyChanged();
        });

        private void NotifyIpGeolocationKeyChanged()
        {
            OnPropertyChanged(nameof(HasIpGeolocationKey));
            OnPropertyChanged(nameof(ClearIpGeolocationKeyVisibility));
            OnPropertyChanged(nameof(IpGeolocationKeyStatusText));
        }

        public bool DiscordActivityEnabled
        {
            get => App.Settings.Prop.UseDiscordRichPresence;
            set
            {
                App.Settings.Prop.UseDiscordRichPresence = value;

                if (!value)
                {
                    DiscordActivityJoinEnabled = value;
                    DiscordAccountOnProfile = value;
                    OnPropertyChanged(nameof(DiscordActivityJoinEnabled));
                    OnPropertyChanged(nameof(DiscordAccountOnProfile));
                }
            }
        }

        public bool DiscordActivityJoinEnabled
        {
            get => !App.Settings.Prop.HideRPCButtons;
            set => App.Settings.Prop.HideRPCButtons = !value;
        }

        public bool DiscordAccountOnProfile
        {
            get => App.Settings.Prop.ShowAccountOnRichPresence;
            set => App.Settings.Prop.ShowAccountOnRichPresence = value;
        }

        public bool FluxerPresenceEnabled
        {
            get => App.Settings.Prop.UseFluxerPresence;
            set => App.Settings.Prop.UseFluxerPresence = value;
        }

        public bool HasFluxerToken => Seastrap.Integrations.FluxerPresence.HasToken;

        public Visibility ClearFluxerTokenVisibility =>
            HasFluxerToken ? Visibility.Visible : Visibility.Collapsed;

        public string FluxerTokenStatusText => HasFluxerToken
            ? Strings.Menu_Integrations_Fluxer_TokenSaved
            : Strings.Menu_Integrations_Fluxer_TokenMissing;

        public void SaveFluxerToken(string token)
        {
            Seastrap.Integrations.FluxerPresence.SaveToken(token);
            NotifyFluxerTokenChanged();
        }

        public ICommand ClearFluxerTokenCommand => new RelayCommand(() =>
        {
            Seastrap.Integrations.FluxerPresence.ClearToken();
            NotifyFluxerTokenChanged();
        });

        private void NotifyFluxerTokenChanged()
        {
            OnPropertyChanged(nameof(HasFluxerToken));
            OnPropertyChanged(nameof(ClearFluxerTokenVisibility));
            OnPropertyChanged(nameof(FluxerTokenStatusText));
        }

        public bool DisableAppPatchEnabled
        {
            get => App.Settings.Prop.UseDisableAppPatch;
            set => App.Settings.Prop.UseDisableAppPatch = value;
        }
        public bool FriendNotificationsEnabled
        {
            get => App.Settings.Prop.FriendStartedPlayingNotificationsEnabled;
            set
            {
                App.Settings.Prop.FriendStartedPlayingNotificationsEnabled = value;
                FeatureIntegration.ConfigureNotifications();
            }
        }

        public bool FriendGameChangeNotificationsEnabled
        {
            get => App.Settings.Prop.FriendGameChangeNotificationsEnabled;
            set
            {
                App.Settings.Prop.FriendGameChangeNotificationsEnabled = value;
                FeatureIntegration.ConfigureNotifications();
            }
        }

        public bool FriendProfileChangeNotificationsEnabled
        {
            get => App.Settings.Prop.FriendProfileChangeNotificationsEnabled;
            set
            {
                App.Settings.Prop.FriendProfileChangeNotificationsEnabled = value;
                FeatureIntegration.ConfigureNotifications();
            }
        }

        public bool GroupNewsNotificationsEnabled
        {
            get => App.Settings.Prop.GroupNewsNotificationsEnabled;
            set
            {
                App.Settings.Prop.GroupNewsNotificationsEnabled = value;
                FeatureIntegration.ConfigureNotifications();
            }
        }

        public bool FavoriteGameNotificationsEnabled
        {
            get => App.Settings.Prop.FavoriteGameNotificationsEnabled;
            set
            {
                App.Settings.Prop.FavoriteGameNotificationsEnabled = value;
                FeatureIntegration.ConfigureNotifications();
            }
        }

        public bool FavoriteGameEventNotificationsEnabled
        {
            get => App.Settings.Prop.FavoriteGameEventNotificationsEnabled;
            set
            {
                App.Settings.Prop.FavoriteGameEventNotificationsEnabled = value;
                FeatureIntegration.ConfigureNotifications();
            }
        }

        public ObservableCollection<CustomIntegration> CustomIntegrations
        {
            get => App.Settings.Prop.CustomIntegrations;
            set => App.Settings.Prop.CustomIntegrations = value ?? new ObservableCollection<CustomIntegration>();
        }

        private CustomIntegration? _selectedCustomIntegration;
        private int _selectedCustomIntegrationIndex = -1;

        public CustomIntegration? SelectedCustomIntegration
        {
            get => _selectedCustomIntegration;
            set
            {
                _selectedCustomIntegration = value;
                OnPropertyChanged(nameof(SelectedCustomIntegration));
                OnPropertyChanged(nameof(IsCustomIntegrationSelected));
            }
        }

        public int SelectedCustomIntegrationIndex
        {
            get => _selectedCustomIntegrationIndex;
            set
            {
                _selectedCustomIntegrationIndex = value;
                OnPropertyChanged(nameof(SelectedCustomIntegrationIndex));

                // keep the selected item in step with the index so
                // add/delete (which only move the index) also enable
                // or disable the editor and delete button
                SelectedCustomIntegration = value >= 0 && value < CustomIntegrations.Count
                    ? CustomIntegrations[value]
                    : null;
            }
        }

        public bool IsCustomIntegrationSelected => SelectedCustomIntegration is not null;
    }
}
