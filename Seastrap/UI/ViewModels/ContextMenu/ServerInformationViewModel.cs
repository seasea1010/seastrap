using System.Windows;
using System.Windows.Input;
using Seastrap.Integrations;
using CommunityToolkit.Mvvm.Input;

namespace Seastrap.UI.ViewModels.ContextMenu
{
    internal class ServerInformationViewModel : NotifyPropertyChangedViewModel
    {
        private readonly ActivityWatcher _activityWatcher;

        public string InstanceId => _activityWatcher.Data.JobId;

        public string ServerType => _activityWatcher.Data.ServerType.ToTranslatedString();

        public string ServerLocation { get; private set; } = Strings.Common_Loading;

        public Visibility ServerLocationVisibility => App.Settings.Prop.ShowServerDetails ? Visibility.Visible : Visibility.Collapsed;

        public ICommand CopyInstanceIdCommand => new RelayCommand(CopyInstanceId);

        public ServerInformationViewModel(Watcher watcher)
        {
            _activityWatcher = watcher.ActivityWatcher!;

            if (ServerLocationVisibility == Visibility.Visible)
                QueryServerLocation();
        }

        public async void QueryServerLocation()
        {
            // async void: a failure must show as "not available", not
            // crash the watcher process
            try
            {
                string? location = await _activityWatcher.Data.QueryServerLocation();

                ServerLocation = String.IsNullOrEmpty(location)
                    ? Strings.Common_NotAvailable
                    : location;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("ServerInformationViewModel::QueryServerLocation", "Failed to query the server location");
                App.Logger.WriteException("ServerInformationViewModel::QueryServerLocation", ex);

                ServerLocation = Strings.Common_NotAvailable;
            }

            OnPropertyChanged(nameof(ServerLocation));
        }

        private void CopyInstanceId() => Clipboard.SetDataObject(InstanceId);
    }
}
