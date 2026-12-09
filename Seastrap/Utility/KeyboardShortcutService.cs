using System.Windows.Input;

namespace Seastrap.Utility
{
    /// <summary>
    /// Keyboard shortcuts for the settings window (item 76): the
    /// action list, defaults, gesture parsing/formatting, validation
    /// and matching. Bindings are stored as gesture text in
    /// SettingsUiState (machine-local UI state, never exported).
    ///
    /// A custom gesture must include Ctrl or Alt, or be a
    /// function key: a bare letter/digit binding would fire while the
    /// user is typing in a text box, and Win combinations belong to
    /// the OS. Escape alone is refused for the same reason (it
    /// already clears the search box). These are in-window bindings
    /// only -- no global hook, no key recording; a press is matched
    /// against the action list and otherwise ignored.
    /// </summary>
    internal static class KeyboardShortcutService
    {
        public sealed class ShortcutAction
        {
            public string Id { get; }
            public string DefaultGesture { get; }

            public ShortcutAction(string id, string defaultGesture)
            {
                Id = id;
                DefaultGesture = defaultGesture;
            }
        }

        public const string Save = "Save";
        public const string SaveAndLaunch = "SaveAndLaunch";
        public const string CloseWindow = "CloseWindow";
        public const string FocusSearch = "FocusSearch";
        public const string NextPage = "NextPage";
        public const string PreviousPage = "PreviousPage";

        public static readonly IReadOnlyList<ShortcutAction> Actions = new[]
        {
            new ShortcutAction(Save, "Ctrl+S"),
            new ShortcutAction(SaveAndLaunch, "Ctrl+Shift+S"),
            new ShortcutAction(CloseWindow, "Ctrl+W"),
            new ShortcutAction(FocusSearch, "Ctrl+F"),
            new ShortcutAction(NextPage, "Ctrl+Tab"),
            new ShortcutAction(PreviousPage, "Ctrl+Shift+Tab")
        };

        public static string GestureFor(string actionId)
            => GestureFor(actionId, SettingsUiStateService.ShortcutBindings);

        private static string GestureFor(string actionId, IReadOnlyDictionary<string, string> bindings)
        {

            // a stored binding is only honoured when it could have
            // been assigned through TryAssign: a hand-edited state
            // file must not turn a bare letter into a shortcut that
            // fires while typing
            if (bindings.TryGetValue(actionId, out string? gesture)
                && IsAssignable(gesture))
                return Format(gesture);

            return Actions.FirstOrDefault(a => a.Id == actionId)?.DefaultGesture ?? "";
        }

        public static bool IsCustomised(string actionId) =>
            SettingsUiStateService.ShortcutBindings.ContainsKey(actionId);

        /// <summary>
        /// The action a key press triggers, or null. Modifier-only
        /// presses never match.
        /// </summary>
        public static string? Match(KeyEventArgs e)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;

            if (IsModifierKey(key))
                return null;

            string pressed = Format(e.KeyboardDevice.Modifiers, key);

            // One snapshot for the whole match: GestureFor copies
            // the bindings dictionary on every call, and Match runs
            // on every key press in the settings window.
            var bindings = SettingsUiStateService.ShortcutBindings;

            foreach (var action in Actions)
            {
                if (String.Equals(GestureFor(action.Id, bindings), pressed, StringComparison.OrdinalIgnoreCase))
                    return action.Id;
            }

            return null;
        }

        public static bool IsModifierKey(Key key) => key is
            Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin
            or Key.System;

        public static string Format(ModifierKeys modifiers, Key key)
        {
            var parts = new List<string>();

            if ((modifiers & ModifierKeys.Control) != 0)
                parts.Add("Ctrl");
            if ((modifiers & ModifierKeys.Alt) != 0)
                parts.Add("Alt");
            if ((modifiers & ModifierKeys.Shift) != 0)
                parts.Add("Shift");
            if ((modifiers & ModifierKeys.Windows) != 0)
                parts.Add("Win");

            parts.Add(KeyName(key));
            return String.Join("+", parts);
        }

        private static string KeyName(Key key) => key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(CultureInfo.InvariantCulture),
            >= Key.NumPad0 and <= Key.NumPad9 => "Num" + ((int)key - (int)Key.NumPad0),
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemMinus => "-",
            Key.OemPlus => "=",
            Key.OemQuestion => "/",
            Key.OemSemicolon => ";",
            Key.OemQuotes => "'",
            Key.OemOpenBrackets => "[",
            Key.OemCloseBrackets => "]",
            Key.OemBackslash or Key.OemPipe => "\\",
            Key.OemTilde => "`",
            _ => key.ToString()
        };

        public static string Format(string gesture) =>
            TryParse(gesture, out var modifiers, out var key)
                ? Format(modifiers, key)
                : gesture;

        public static bool TryParse(string? gesture, out ModifierKeys modifiers, out Key key)
        {
            modifiers = ModifierKeys.None;
            key = Key.None;

            if (String.IsNullOrWhiteSpace(gesture))
                return false;

            string[] parts = gesture.Split('+',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (parts.Length == 0)
                return false;

            for (int i = 0; i < parts.Length - 1; i++)
            {
                switch (parts[i].ToLowerInvariant())
                {
                    case "ctrl" or "control":
                        modifiers |= ModifierKeys.Control;
                        break;
                    case "alt":
                        modifiers |= ModifierKeys.Alt;
                        break;
                    case "shift":
                        modifiers |= ModifierKeys.Shift;
                        break;
                    case "win" or "windows":
                        modifiers |= ModifierKeys.Windows;
                        break;
                    default:
                        return false;
                }
            }

            string last = parts[^1];

            // Enum.TryParse also accepts numeric text ("44" would
            // become whatever Key has that value); a gesture is a
            // key name, never a number
            if (last.All(Char.IsDigit) && last.Length > 1)
                return false;

            if (last.Length == 1 && Char.IsDigit(last[0]))
            {
                key = Key.D0 + (last[0] - '0');
                return true;
            }

            if (last.StartsWith("Num", StringComparison.OrdinalIgnoreCase)
                && last.Length == 4 && Char.IsDigit(last[3]))
            {
                key = Key.NumPad0 + (last[3] - '0');
                return true;
            }

            key = last switch
            {
                "," => Key.OemComma,
                "." => Key.OemPeriod,
                "-" => Key.OemMinus,
                "=" => Key.OemPlus,
                "/" => Key.OemQuestion,
                ";" => Key.OemSemicolon,
                "'" => Key.OemQuotes,
                "[" => Key.OemOpenBrackets,
                "]" => Key.OemCloseBrackets,
                "\\" => Key.OemBackslash,
                "`" => Key.OemTilde,
                _ => Key.None
            };

            if (key != Key.None)
                return true;

            return Enum.TryParse(last, ignoreCase: true, out key)
                && Enum.IsDefined(key)
                && key != Key.None
                && !IsModifierKey(key);
        }

        /// <summary>
        /// Whether a gesture may be assigned: parseable, and either
        /// modified (Ctrl/Alt) or a function key, so it cannot
        /// fire while typing. Shift alone is not enough (Shift+A is
        /// just typing a capital letter), and Win combinations are
        /// reserved by the OS.
        /// </summary>
        public static bool IsAssignable(string? gesture)
        {
            if (!TryParse(gesture, out var modifiers, out var key))
                return false;

            // Win combinations belong to the OS even when Ctrl/Alt
            // is also present (Ctrl+Win+... is still a shell
            // shortcut family); the previous check let them through
            // as long as Ctrl or Alt was included.
            if ((modifiers & ModifierKeys.Windows) != 0)
                return false;

            bool modified = (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0;
            bool functionKey = key is >= Key.F1 and <= Key.F24;

            return modified || functionKey;
        }

        /// <summary>
        /// The other action already using this gesture, if any.
        /// </summary>
        public static string? ConflictFor(string actionId, string gesture)
        {
            string formatted = Format(gesture);

            foreach (var action in Actions)
            {
                if (action.Id == actionId)
                    continue;

                if (String.Equals(GestureFor(action.Id), formatted, StringComparison.OrdinalIgnoreCase))
                    return action.Id;
            }

            return null;
        }

        public static bool TryAssign(string actionId, string gesture, out string? conflictActionId)
        {
            conflictActionId = null;

            if (!IsAssignable(gesture))
                return false;

            conflictActionId = ConflictFor(actionId, gesture);

            if (conflictActionId is not null)
                return false;

            SettingsUiStateService.SetShortcutBinding(actionId, Format(gesture));
            return true;
        }
    }
}
