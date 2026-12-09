using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Seastrap.Integrations
{
    /// <summary>
    /// Fluxer presence. Fluxer has no Rich Presence / local RPC IPC yet
    /// (unlike Discord's discord-ipc named pipes), so this mirrors what
    /// existing Fluxer presence tools do: it publishes the current game
    /// through the account's Custom Status via
    /// PATCH https://api.fluxer.app/v1/users/@me/settings with the user's
    /// own session token (flx_...). The status carries an expiry and is
    /// refreshed while playing, so a crash cannot leave it stuck forever.
    /// The token is CookieVault-protected at rest, is only ever sent to
    /// api.fluxer.app over HTTPS (redirects are not followed), and is
    /// never logged.
    /// </summary>
    public class FluxerPresence : IDisposable
    {
        private const string LOG_IDENT = "FluxerPresence";
        private const string SettingsUrl = "https://api.fluxer.app/v1/users/@me/settings";

        // status expiry / refresh cadence: expiry comfortably beyond the
        // refresh interval so a missed refresh does not flicker, short
        // enough that a killed watcher clears itself within minutes
        private static readonly TimeSpan StatusLifetime = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(4);

        private static readonly HttpClient _http = new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromSeconds(15)
        };

        private readonly ActivityWatcher _activityWatcher;
        private readonly Timer _refreshTimer;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private string? _currentText;
        private bool _disposed;

        public FluxerPresence(ActivityWatcher activityWatcher)
        {
            _activityWatcher = activityWatcher;
            _activityWatcher.OnGameJoin += OnGameJoinOrLeave;
            _activityWatcher.OnGameLeave += OnGameJoinOrLeave;
            _refreshTimer = new Timer(_ => _ = RefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);
            OnGameJoinOrLeave(this, EventArgs.Empty);
        }

        public static bool HasToken => !String.IsNullOrEmpty(App.Settings.Prop.FluxerToken);

        public static void SaveToken(string token)
        {
            token = token.Trim();

            if (String.IsNullOrEmpty(token) || token.Length > 512
                || token.Any(c => Char.IsWhiteSpace(c) || Char.IsControl(c)))
                throw new ArgumentException(Strings.Menu_Integrations_Fluxer_TokenInvalid, nameof(token));

            App.Settings.Prop.FluxerToken = CookieVault.Protect(token);
            App.Settings.Save();
        }

        public static void ClearToken()
        {
            App.Settings.Prop.FluxerToken = String.Empty;
            App.Settings.Save();
        }

        private static string? TryGetToken()
        {
            string stored = App.Settings.Prop.FluxerToken;

            if (String.IsNullOrEmpty(stored))
                return null;

            try
            {
                string token = CookieVault.Unprotect(stored).Trim();
                return String.IsNullOrEmpty(token) ? null : token;
            }
            catch (Exception ex)
            {
                // Never log the stored value or any part of it.
                App.Logger.WriteLine(LOG_IDENT, "The stored Fluxer token could not be read; Fluxer presence is disabled");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private void OnGameJoinOrLeave(object? sender, EventArgs e)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await UpdateAsync();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to update the Fluxer status");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            });
        }

        private async Task RefreshAsync()
        {
            try
            {
                if (_currentText is not null)
                    await SendStatusAsync(_currentText);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to refresh the Fluxer status");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        private async Task UpdateAsync()
        {
            if (!_activityWatcher.InGame)
            {
                _currentText = null;
                _refreshTimer.Change(Timeout.Infinite, Timeout.Infinite);
                await SendStatusAsync(null);
                return;
            }

            var activity = _activityWatcher.Data;

            if (activity.UniverseDetails is null)
            {
                try
                {
                    await UniverseDetails.FetchSingle(activity.UniverseId);
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException(LOG_IDENT, ex);
                }

                activity.UniverseDetails = UniverseDetails.LoadFromCache(activity.UniverseId);
            }

            string gameName = activity.UniverseDetails?.Data.Name ?? "Roblox";
            string text = $"🎮 {gameName}";

            // custom status text is capped at 128 characters
            if (text.Length > 128)
                text = text[..128];

            _currentText = text;
            _refreshTimer.Change(RefreshInterval, RefreshInterval);
            await SendStatusAsync(text);
        }

        private async Task SendStatusAsync(string? text)
        {
            string? token = TryGetToken();

            if (token is null)
            {
                App.Logger.WriteLine(LOG_IDENT, "No Fluxer token saved; skipping status update");
                return;
            }

            await _sendLock.WaitAsync();

            try
            {
                object payload = text is null
                    ? new { custom_status = (object?)null }
                    : new
                    {
                        custom_status = new
                        {
                            text,
                            emoji_name = "🎮",
                            expires_at = DateTimeOffset.UtcNow.Add(StatusLifetime).ToUnixTimeMilliseconds()
                        }
                    };

                using var request = new HttpRequestMessage(HttpMethod.Patch, SettingsUrl);
                // user session token, sent bare per Fluxer docs; only to
                // this fixed https URL, redirects are not followed
                request.Headers.Authorization = new AuthenticationHeaderValue(token);
                request.Content = new StringContent(
                    JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var response = await _http.SendAsync(request);

                if (response.IsSuccessStatusCode)
                {
                    App.Logger.WriteLine(LOG_IDENT, text is null
                        ? "Cleared the Fluxer custom status"
                        : "Updated the Fluxer custom status");
                }
                else
                {
                    // status code only: the body may echo account data
                    App.Logger.WriteLine(LOG_IDENT,
                        $"Fluxer status update failed with HTTP {(int)response.StatusCode}");
                }
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            _activityWatcher.OnGameJoin -= OnGameJoinOrLeave;
            _activityWatcher.OnGameLeave -= OnGameJoinOrLeave;
            _refreshTimer.Dispose();

            // best-effort clear so leaving the game does not leave a
            // stale status behind; the expiry is the backstop
            if (_currentText is not null)
            {
                _currentText = null;

                try
                {
                    SendStatusAsync(null).Wait(TimeSpan.FromSeconds(5));
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to clear the Fluxer status on shutdown");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }

            GC.SuppressFinalize(this);
        }
    }
}
