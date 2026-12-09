namespace Seastrap.Utility
{
    /// <summary>
    /// Small UI-only state that must not travel with a settings
    /// export: settings-search history (item 75), the last opened
    /// settings page (for the "last page" startup option, item 77)
    /// and customised keyboard shortcuts (item 76). Kept in its own
    /// file instead of Settings.json precisely so exports, backups,
    /// profiles and Gist sync never carry search terms or machine-
    /// local UI choices to another machine.
    /// </summary>
    public sealed class SettingsUiState
    {
        public List<string> SearchHistory { get; set; } = new();
        public string LastPageTag { get; set; } = "";

        /// <summary>Action id -> gesture text, e.g. "Save" -> "Ctrl+S".</summary>
        public Dictionary<string, string> ShortcutBindings { get; set; } = new();
    }

    internal static class SettingsUiStateService
    {
        private const string LOG_IDENT = "SettingsUiStateService";

        public const int MaxSearchHistory = 10;
        public const int MaxSearchTermLength = 64;

        private static readonly object IoLock = new();
        private static JsonManager<SettingsUiState>? _manager;

        private static JsonManager<SettingsUiState> Manager
        {
            get
            {
                if (_manager is null)
                {
                    _manager = new JsonManager<SettingsUiState>("SettingsUiState")
                    {
                        // search terms are private: a cleared history
                        // must not resurrect from a .bak copy
                        SuppressBackupRotation = true,
                        SuppressSaveFailureAlert = true
                    };
                    _manager.Load(alertFailure: false);
                    Normalize(_manager.Prop);
                }

                return _manager;
            }
        }

        private static void Normalize(SettingsUiState state)
        {
            state.SearchHistory ??= new();
            state.LastPageTag ??= "";
            state.ShortcutBindings ??= new();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            state.SearchHistory = state.SearchHistory
                .Where(term => !String.IsNullOrWhiteSpace(term))
                .Select(term => term.Trim())
                .Where(term => term.Length <= MaxSearchTermLength && seen.Add(term))
                .Take(MaxSearchHistory)
                .ToList();

            foreach (string key in state.ShortcutBindings.Keys.ToList())
            {
                if (String.IsNullOrWhiteSpace(key) || key.Length > 64
                    || String.IsNullOrWhiteSpace(state.ShortcutBindings[key])
                    || state.ShortcutBindings[key].Length > 64)
                    state.ShortcutBindings.Remove(key);
            }

            if (state.LastPageTag.Length > 64
                || state.LastPageTag.Any(Char.IsControl))
                state.LastPageTag = "";
        }

        private static void Save()
        {
            Manager.Save();

            if (!Manager.LastSaveSucceeded)
                App.Logger.WriteLine(LOG_IDENT, "Failed to save the settings UI state");
        }

        // ---- item 75: search history

        public static IReadOnlyList<string> SearchHistory
        {
            get { lock (IoLock) { return Manager.Prop.SearchHistory.ToList(); } }
        }

        public static void RecordSearch(string? term)
        {
            term = (term ?? "").Trim();

            if (term.Length is < 2 or > MaxSearchTermLength)
                return;

            lock (IoLock)
            {
                var history = Manager.Prop.SearchHistory;
                history.RemoveAll(x => String.Equals(x, term, StringComparison.OrdinalIgnoreCase));
                history.Insert(0, term);

                if (history.Count > MaxSearchHistory)
                    history.RemoveRange(MaxSearchHistory, history.Count - MaxSearchHistory);

                Save();
            }
        }

        public static void ClearSearchHistory()
        {
            lock (IoLock)
            {
                Manager.Prop.SearchHistory.Clear();
                Save();
            }
        }

        // ---- item 77: last opened page

        public static string LastPageTag
        {
            get { lock (IoLock) { return Manager.Prop.LastPageTag; } }
        }

        public static void RecordLastPage(string tag)
        {
            if (String.IsNullOrWhiteSpace(tag) || tag.Length > 64)
                return;

            lock (IoLock)
            {
                if (Manager.Prop.LastPageTag == tag)
                    return;

                Manager.Prop.LastPageTag = tag;
                Save();
            }
        }

        // ---- item 76: shortcut bindings (gesture text only; parsing
        // and validation live in KeyboardShortcutService)

        public static IReadOnlyDictionary<string, string> ShortcutBindings
        {
            get
            {
                lock (IoLock)
                {
                    return new Dictionary<string, string>(Manager.Prop.ShortcutBindings);
                }
            }
        }

        public static void SetShortcutBinding(string actionId, string? gesture)
        {
            if (String.IsNullOrWhiteSpace(actionId) || actionId.Length > 64)
                return;

            lock (IoLock)
            {
                if (String.IsNullOrWhiteSpace(gesture) || gesture.Trim().Length > 64)
                    Manager.Prop.ShortcutBindings.Remove(actionId);
                else
                    Manager.Prop.ShortcutBindings[actionId] = gesture.Trim();

                Save();
            }
        }

        public static void ResetShortcutBindings()
        {
            lock (IoLock)
            {
                Manager.Prop.ShortcutBindings.Clear();
                Save();
            }
        }
    }
}
