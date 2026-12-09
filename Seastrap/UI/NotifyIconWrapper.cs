using Seastrap.Integrations;
using Seastrap.UI.Elements.About;
using Seastrap.UI.Elements.ContextMenu;

namespace Seastrap.UI
{
    public class NotifyIconWrapper : IDisposable
    {
        // lol who needs properly structured mvvm and xaml when you have the absolute catastrophe that this is

        private int _disposing = 0;

        private int _alertGeneration = 0;

        private readonly System.Drawing.Icon _trayIcon;

        private readonly System.Windows.Forms.NotifyIcon _notifyIcon;
        
        private readonly MenuContainer _menuContainer;
        
        private readonly Watcher _watcher;

        private ActivityWatcher? _activityWatcher => _watcher.ActivityWatcher;

        EventHandler? _alertClickHandler;

        public NotifyIconWrapper(Watcher watcher)
        {
            App.Logger.WriteLine("NotifyIconWrapper::NotifyIconWrapper", "Initializing notification area icon");

            _watcher = watcher;

            _trayIcon = BootstrapperIcon.IconBloxstrap.GetIcon();

            _notifyIcon = new(new System.ComponentModel.Container())
            {
                Icon = _trayIcon,
                Text = App.ProjectName,
                Visible = true
            };

            _notifyIcon.MouseClick += MouseClickEventHandler;

            if (_activityWatcher is not null && App.Settings.Prop.ShowServerDetails)
                _activityWatcher.OnGameJoin += OnGameJoin;

            _menuContainer = new(_watcher);
            _menuContainer.Show();
        }

        #region Context menu
        public void MouseClickEventHandler(object? sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (Volatile.Read(ref _disposing) != 0 || e.Button != System.Windows.Forms.MouseButtons.Right)
                return;

            _menuContainer.Activate();
            _menuContainer.ContextMenu.IsOpen = true;
        }
        #endregion

        #region Activity handlers
        public async void OnGameJoin(object? sender, EventArgs e)
        {
            // async void event handler: nothing may escape, or it takes
            // the watcher process down
            try
            {
                await OnGameJoinAsync();
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("NotifyIconWrapper::OnGameJoin", "Failed to show the server location alert");
                App.Logger.WriteException("NotifyIconWrapper::OnGameJoin", ex);
            }
        }

        private async Task OnGameJoinAsync()
        {
            if (_activityWatcher is null)
                return;

            string? serverLocation = await _activityWatcher.Data.QueryServerLocation();

            if (string.IsNullOrEmpty(serverLocation))
            {
                ShowAlert(
                    string.Format(Strings.Dialog_Connectivity_UnableToConnect, ServerLocationService.Provider == ServerLocationProvider.IpGeolocation ? "ipgeolocation.io" : "ipinfo.io"),
                    Strings.ActivityWatcher_LocationQueryFailed,
                    10,
                    null
                );

                return;
            }

            string title = _activityWatcher.Data.ServerType switch
            {
                ServerType.Public => Strings.ContextMenu_ServerInformation_Notification_Title_Public,
                ServerType.Private => Strings.ContextMenu_ServerInformation_Notification_Title_Private,
                ServerType.Reserved => Strings.ContextMenu_ServerInformation_Notification_Title_Reserved,
                _ => ""
            };

            ShowAlert(
                title,
                String.Format(Strings.ContextMenu_ServerInformation_Notification_Text, serverLocation),
                10,
                (_, _) => _menuContainer.ShowServerInformationWindow()
            );
        }
        #endregion

        // we may need to create our own handler for this, because this sorta sucks
        public void ShowAlert(string caption, string message, int duration, EventHandler? clickHandler)
        {
            if (Volatile.Read(ref _disposing) != 0)
                return;

            // WinForms controls are thread-affine; callers can be on
            // a background continuation (OnGameJoinAsync).
            var dispatcher = _menuContainer.Dispatcher;
            if (!dispatcher.CheckAccess())
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                    dispatcher.BeginInvoke(new Action(() => ShowAlert(caption, message, duration, clickHandler)));
                return;
            }

            duration = Math.Clamp(duration, 1, 30);

            string id = Guid.NewGuid().ToString()[..8];

            string LOG_IDENT = $"NotifyIconWrapper::ShowAlert.{id}";

            App.Logger.WriteLine(LOG_IDENT, $"Showing alert for {duration} seconds (clickHandler={clickHandler is not null})");
            App.Logger.WriteLine(LOG_IDENT, $"{caption}: {message.Replace("\n", "\\n")}");

            _notifyIcon.BalloonTipTitle = caption;
            _notifyIcon.BalloonTipText = message;

            if (_alertClickHandler is not null)
            {
                App.Logger.WriteLine(LOG_IDENT, "Previous alert still present, erasing click handler");
                _notifyIcon.BalloonTipClicked -= _alertClickHandler;
            }

            _alertClickHandler = clickHandler;
            _notifyIcon.BalloonTipClicked += clickHandler;

            // ShowBalloonTip takes milliseconds; duration here is seconds
            _notifyIcon.ShowBalloonTip(duration * 1000);

            int generation = Interlocked.Increment(ref _alertGeneration);

            _ = Task.Run(async () =>
            {
                await Task.Delay(duration * 1000);

                // Only the latest alert may clear the handler, and
                // never after Dispose: the previous version touched
                // the (possibly disposed) NotifyIcon from a
                // thread-pool thread and let a stale timer remove a
                // newer alert's handler when both shared one.
                if (Volatile.Read(ref _disposing) != 0
                    || Volatile.Read(ref _alertGeneration) != generation)
                    return;

                try
                {
                    if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                    {
                        await dispatcher.InvokeAsync(() =>
                        {
                            if (Volatile.Read(ref _disposing) != 0
                                || Volatile.Read(ref _alertGeneration) != generation)
                                return;

                            _notifyIcon.BalloonTipClicked -= clickHandler;

                            if (_alertClickHandler == clickHandler)
                                _alertClickHandler = null;
                        });
                    }
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            });
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposing, 1) != 0)
                return;

            Interlocked.Increment(ref _alertGeneration);

            App.Logger.WriteLine("NotifyIconWrapper::Dispose", "Disposing NotifyIcon");

            if (_activityWatcher is not null)
                _activityWatcher.OnGameJoin -= OnGameJoin;

            _notifyIcon.MouseClick -= MouseClickEventHandler;

            if (_alertClickHandler is not null)
            {
                _notifyIcon.BalloonTipClicked -= _alertClickHandler;
                _alertClickHandler = null;
            }

            try
            {
                var dispatcher = _menuContainer.Dispatcher;
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                    dispatcher.Invoke(_menuContainer.Close);
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("NotifyIconWrapper::Dispose", ex);
            }

            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _trayIcon.Dispose();

            GC.SuppressFinalize(this);
        }
    }
}
