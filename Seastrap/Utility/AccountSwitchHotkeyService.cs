using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Seastrap.Utility
{
    /// <summary>
    /// Global hotkey that cycles the active Tide account (item 25).
    /// Registered with RegisterHotKey on a message-only window in the
    /// interactive (settings/menu) process, so it works while Roblox or
    /// another app has focus, and stops when that process exits.
    /// Cycling follows the grouped account order and only changes which
    /// account is "active" in Tide; it never launches or signs anything
    /// in by itself.
    /// </summary>
    internal static class AccountSwitchHotkeyService
    {
        private const string LOG_IDENT = "AccountSwitchHotkeyService";
        private const int HotkeyId = 0x7A01;
        private const int WmHotkey = 0x0312;
        private const uint ModAlt = 0x0001;
        private const uint ModControl = 0x0002;
        private const uint ModShift = 0x0004;
        private const uint ModWin = 0x0008;
        private const uint ModNoRepeat = 0x4000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        private static readonly object Lock = new();
        private static HwndSource? _source;
        private static string _registeredSpec = string.Empty;
        private static DateTime _lastSwitchUtc = DateTime.MinValue;

        /// <summary>True when the configured hotkey is currently registered.</summary>
        public static bool IsRegistered { get; private set; }

        /// <summary>Why registration last failed, for the settings UI.
        /// Empty when registered or disabled.</summary>
        public static string LastError { get; private set; } = string.Empty;

        /// <summary>Apply the settings snapshot. Safe to call repeatedly;
        /// must end up on the UI thread because the message window lives
        /// there, so off-thread calls are marshalled.</summary>
        public static void Configure()
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null)
                return;

            if (!dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(new Action(Configure));
                return;
            }

            lock (Lock)
            {
                try
                {
                    ConfigureLocked();
                }
                catch (Exception ex)
                {
                    IsRegistered = false;
                    LastError = ex.Message;
                    App.Logger.WriteLine(LOG_IDENT, "Failed to configure the account switch hotkey");
                    App.Logger.WriteException(LOG_IDENT, ex);
                }
            }
        }

        private static void ConfigureLocked()
        {
            var settings = App.Settings.Prop;
            string spec = (settings.AccountSwitchHotkey ?? string.Empty).Trim();

            if (!settings.AccountSwitchHotkeyEnabled)
            {
                UnregisterLocked();
                LastError = string.Empty;
                return;
            }

            if (IsRegistered && String.Equals(_registeredSpec, spec, StringComparison.OrdinalIgnoreCase))
                return;

            UnregisterLocked();

            if (!TryParse(spec, out uint modifiers, out uint virtualKey))
            {
                LastError = Strings.Menu_Accounts_Extras_HotkeyInvalid;
                App.Logger.WriteLine(LOG_IDENT, "Account switch hotkey spec could not be parsed");
                return;
            }

            _source ??= CreateMessageWindow();

            if (!RegisterHotKey(_source.Handle, HotkeyId, modifiers | ModNoRepeat, virtualKey))
            {
                int error = Marshal.GetLastWin32Error();
                LastError = Strings.Menu_Accounts_Extras_HotkeyInUse;
                App.Logger.WriteLine(LOG_IDENT, $"RegisterHotKey failed with Win32 error {error} (another app may already use this combination)");
                return;
            }

            IsRegistered = true;
            _registeredSpec = spec;
            LastError = string.Empty;
            App.Logger.WriteLine(LOG_IDENT, $"Account switch hotkey registered: {spec}");
        }

        private static void UnregisterLocked()
        {
            if (_source is not null && IsRegistered)
                UnregisterHotKey(_source.Handle, HotkeyId);

            IsRegistered = false;
            _registeredSpec = string.Empty;
        }

        private static HwndSource CreateMessageWindow()
        {
            // HWND_MESSAGE parent: a window that exists only to receive
            // WM_HOTKEY, never shown
            var parameters = new HwndSourceParameters("TideAccountSwitchHotkey")
            {
                ParentWindow = new IntPtr(-3),
                WindowStyle = 0
            };

            var source = new HwndSource(parameters);
            source.AddHook(WndProc);
            return source;
        }

        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
            {
                handled = true;
                CycleActiveAccount();
            }

            return IntPtr.Zero;
        }

        private static void CycleActiveAccount()
        {
            // RegisterHotKey with MOD_NOREPEAT already stops a held
            // key from repeating; this additionally bounds deliberate
            // mashing, since every switch writes settings and shows
            // a balloon
            if (DateTime.UtcNow - _lastSwitchUtc < TimeSpan.FromMilliseconds(750))
                return;

            _lastSwitchUtc = DateTime.UtcNow;

            try
            {
                var accounts = AccountExtrasManager.Shared.OrderAccounts(App.Accounts.RegisteredAccounts);
                if (accounts.Count < 2)
                    return;

                long activeId = App.Accounts.ActiveAccount?.UserId ?? 0;
                int index = accounts.FindIndex(a => a.UserId == activeId);
                var next = accounts[(index + 1) % accounts.Count];

                App.Accounts.SetActiveAccount(next.UserId);

                string rawName = !String.IsNullOrEmpty(next.DisplayName) ? next.DisplayName : next.Username;
                // account names are user-controlled text; strip
                // control/bidi characters before they reach a
                // balloon tip and the persistent notification center
                string name = new string(rawName
                    .Where(c => !Char.IsControl(c)
                        && c is not ('\u200B' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF')
                        && !(c is >= '\u202A' and <= '\u202E')
                        && !(c is >= '\u2066' and <= '\u2069'))
                    .Take(60).ToArray());
                Frontend.ShowBalloonTip(
                    Strings.Menu_Accounts_Extras_HotkeySwitchedTitle,
                    String.Format(Strings.Menu_Accounts_Extras_HotkeySwitchedMessage, name),
                    System.Windows.Forms.ToolTipIcon.Info);

                App.Logger.WriteLine(LOG_IDENT, $"Active account switched by hotkey to user id {next.UserId}");
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Hotkey account switch failed");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        /// <summary>
        /// Parse "Ctrl+Alt+A" style specs. Ctrl or Alt is required:
        /// a bare letter, Shift+letter (a capital letter) or a Win
        /// combination must never swallow normal typing or OS
        /// shortcuts system-wide. This matters beyond the settings
        /// UI, because the spec also arrives via settings
        /// import/backup/profile. Keys: A-Z, 0-9, F1-F12.
        /// </summary>
        public static bool TryParse(string spec, out uint modifiers, out uint virtualKey)
        {
            modifiers = 0;
            virtualKey = 0;

            if (String.IsNullOrWhiteSpace(spec))
                return false;

            string[] parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 2)
                return false;

            for (int i = 0; i < parts.Length - 1; i++)
            {
                switch (parts[i].ToLowerInvariant())
                {
                    case "ctrl":
                    case "control":
                        modifiers |= ModControl;
                        break;
                    case "alt":
                        modifiers |= ModAlt;
                        break;
                    case "shift":
                        modifiers |= ModShift;
                        break;
                    case "win":
                    case "windows":
                        modifiers |= ModWin;
                        break;
                    default:
                        return false;
                }
            }

            if ((modifiers & (ModControl | ModAlt)) == 0)
                return false;

            string key = parts[^1].ToUpperInvariant();

            if (key.Length == 1 && key[0] is >= 'A' and <= 'Z')
                virtualKey = key[0];
            else if (key.Length == 1 && key[0] is >= '0' and <= '9')
                virtualKey = key[0];
            else if (key.Length >= 2 && key[0] == 'F'
                && int.TryParse(key[1..], out int functionKey)
                && functionKey is >= 1 and <= 12)
                virtualKey = (uint)(0x70 + functionKey - 1); // VK_F1..VK_F12
            else
                return false;

            return true;
        }
    }
}
