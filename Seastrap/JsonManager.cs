namespace Seastrap
{
    public class JsonManager<T> where T : class, new()
    {
        protected T _prop = new();

        public virtual T Prop
        {
            get => _prop;
            set => _prop = value;
        }

        /// <summary>
        /// The file hash when last retrieved from disk
        /// </summary>
        public string? LastFileHash { get; private set; }

        public bool Loaded { get; protected set; } = false;

        /// <summary>
        /// True when the last Load() found a file on disk but could not read
        /// it, so the in-memory values are defaults rather than the user's
        /// data. Save() takes extra care in that case (see below).
        /// </summary>
        public bool LoadFailed { get; private set; } = false;

        /// <summary>
        /// Whether the most recent Save() actually reached disk. Save()
        /// reports IO failures with a message box instead of throwing (for
        /// the settings-style callers), so callers that must not pretend a
        /// mutation persisted check this immediately after Save().
        /// </summary>
        public bool LastSaveSucceeded { get; private set; } = true;

        /// <summary>
        /// Suppress the message box Save() shows on IO failure. For
        /// background writers (activity history) where a modal dialog in a
        /// watcher process would block recording; those callers log
        /// LastSaveSucceeded themselves.
        /// </summary>
        public bool SuppressSaveFailureAlert { get; set; } = false;

        // serialises Load/Save/Delete on this instance so two threads of
        // the same process cannot interleave a read with a replace
        private readonly object _ioLock = new();

        public virtual string ClassName { get; }

        public virtual string FileName => $"{ClassName}.json";

        public virtual string FileLocation => Path.Combine(Paths.Base, FileName);

        public bool IsSaved => File.Exists(FileLocation);

        public virtual string LOG_IDENT_CLASS => $"JsonManager<{ClassName}>";

        public JsonManager(string? className = null)
        {
            ClassName = string.IsNullOrEmpty(className) ? typeof(T).Name : className;
        }

        public virtual bool Load(bool alertFailure = true)
        {
            lock (_ioLock)
            {
                return LoadCore(alertFailure);
            }
        }

        private bool LoadCore(bool alertFailure)
        {
            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Load";

            App.Logger.WriteLine(LOG_IDENT, $"Loading from {FileLocation}...");

            try
            {
                if (File.Exists(FileLocation))
                {
                    byte[] bytes = File.ReadAllBytes(FileLocation);

                    // tolerate a BOM from a hand-edited file; hash the raw
                    // bytes so HasFileOnDiskChanged compares like with like
                    string contents = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');

                    T? settings = JsonSerializer.Deserialize<T>(contents);

                    if (settings is null)
                        throw new ArgumentNullException("Deserialization returned null");

                    _prop = settings;
                    Loaded = true;
                    LoadFailed = false;
                    LastFileHash = MD5Hash.FromBytes(bytes);

                    App.Logger.WriteLine(LOG_IDENT, "Loaded successfully!");

                    return true;
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not find {FileLocation}.");
                    // a missing file means defaults, not whatever a previous
                    // load (or a Delete) left in memory
                    _prop = new T();
                    Loaded = true;
                    LoadFailed = false;
                    LastFileHash = null;

                    return false;
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to load!");
                App.Logger.WriteException(LOG_IDENT, ex);

                if (alertFailure)
                {
                    string message = "";

                    if (ClassName == nameof(Settings))
                        message = Strings.JsonManager_SettingsLoadFailed;
                    else if (ClassName == nameof(FastFlagManager))
                        message = Strings.JsonManager_FastFlagsLoadFailed;
                    else if (ClassName == "Accounts")
                        message = Strings.JsonManager_AccountsLoadFailed;

                    if (!String.IsNullOrEmpty(message))
                        Frontend.ShowMessageBox($"{message}\n\n{ex.Message}", System.Windows.MessageBoxImage.Warning);
                }

                LoadFailed = true;

                // Always preserve the file that failed to load as a backup,
                // regardless of alertFailure. The original file is left
                // untouched and defaults are used in memory only: never
                // overwrite the original with an empty object here, as the
                // failure may just be a transient partial read while another
                // process was writing, and the on-disk data may still be
                // recoverable.
                BackupUnreadableFile(LOG_IDENT);

                Loaded = true;

                return false;
            }
        }

        public virtual void Save()
        {
            lock (_ioLock)
            {
                SaveCore();
            }
        }

        private void SaveCore()
        {
            LastSaveSucceeded = false;

            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Save";
            
            App.Logger.WriteLine(LOG_IDENT, $"Saving to {FileLocation}...");

            string directory = Path.GetDirectoryName(FileLocation)!;

            // When the on-disk file could not be loaded this session, the
            // in-memory values are defaults, so saving would silently
            // replace data we never managed to read. Refresh the backup of
            // whatever is on disk right now before overwriting it, so the
            // original stays recoverable from the .bak file.
            if (LoadFailed && File.Exists(FileLocation))
            {
                App.Logger.WriteLine(LOG_IDENT, "The file on disk could not be loaded this session; backing it up before overwriting");
                BackupUnreadableFile(LOG_IDENT);
            }

            // write to a temp file in the same directory first, then replace
            // the target, so a reader in another process never observes a
            // partially written file and a failed save never truncates the
            // existing one
            string tempFileLocation = Path.Combine(directory, $".{FileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                Directory.CreateDirectory(directory);

                if (_prop is null)
                    _prop = new T();

                string contents = JsonSerializer.Serialize(Prop, new JsonSerializerOptions { WriteIndented = true });

                File.WriteAllText(tempFileLocation, contents);

                if (File.Exists(FileLocation))
                    File.Replace(tempFileLocation, FileLocation, null);
                else
                    File.Move(tempFileLocation, FileLocation);

                LastFileHash = MD5Hash.FromString(contents);
                LastSaveSucceeded = true;

                // the in-memory values are now what is on disk, so later
                // saves must not keep refreshing the .bak backup over the
                // preserved original
                LoadFailed = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to save");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    if (File.Exists(tempFileLocation))
                        File.Delete(tempFileLocation);
                }
                catch
                {
                    // best effort cleanup only
                }

                if (!SuppressSaveFailureAlert)
                {
                    string errorMessage = string.Format(Resources.Strings.Bootstrapper_JsonManagerSaveFailed, ClassName, ex.Message);
                    Frontend.ShowMessageBox(errorMessage, System.Windows.MessageBoxImage.Warning);
                }

                return;
            }
            catch (Exception ex)
            {
                // Non-IO failures (serialization, File.Replace edge cases):
                // the existing file is still intact thanks to the temp-file
                // dance, but the temp file must not be left behind. Log and
                // clean up, then let the caller see the failure.
                App.Logger.WriteLine(LOG_IDENT, "Failed to save");
                App.Logger.WriteException(LOG_IDENT, ex);

                try
                {
                    if (File.Exists(tempFileLocation))
                        File.Delete(tempFileLocation);
                }
                catch
                {
                    // best effort cleanup only
                }

                throw;
            }

            App.Logger.WriteLine(LOG_IDENT, "Save complete!");
        }

        /// <summary>
        /// Preserve the current on-disk file as FileLocation + ".bak",
        /// unless that backup already holds a readable copy: overwriting a
        /// good backup with the unreadable file would destroy the very
        /// recovery path the backup exists for (e.g. repeated failed loads
        /// of a corrupt file).
        /// </summary>
        private void BackupUnreadableFile(string logIdent)
        {
            try
            {
                if (!File.Exists(FileLocation))
                    return;

                string backupLocation = FileLocation + ".bak";

                if (File.Exists(backupLocation))
                {
                    try
                    {
                        string backupContents = File.ReadAllText(backupLocation).TrimStart('\uFEFF');

                        if (JsonSerializer.Deserialize<T>(backupContents) is not null)
                        {
                            App.Logger.WriteLine(logIdent, "Keeping the existing readable .bak backup instead of overwriting it with the unreadable file");
                            return;
                        }
                    }
                    catch
                    {
                        // the existing backup is unreadable too; replacing
                        // it with the current file loses nothing
                    }
                }

                File.Copy(FileLocation, backupLocation, true);
            }
            catch (Exception copyEx)
            {
                App.Logger.WriteLine(logIdent, $"Failed to create backup file: {FileLocation}.bak");
                App.Logger.WriteException(logIdent, copyEx);
            }
        }

        public virtual void Delete()
        {
            lock (_ioLock)
            {
                DeleteCore();
            }
        }

        private void DeleteCore()
        {
            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Delete";

            try
            {
                if (File.Exists(FileLocation))
                {
                    File.Delete(FileLocation);

                    Loaded = false;
                    LoadFailed = false;
                    LastFileHash = null;
                    _prop = new T();
                    App.Logger.WriteLine(LOG_IDENT, "Delete complete!");
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, "File does not exist on disk");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to delete");
                App.Logger.WriteException(LOG_IDENT, ex);

                // should we notify?
            }
        }

        /// <summary>
        /// Is the file on disk different to the one deserialised during this session?
        /// </summary>
        public bool HasFileOnDiskChanged()
        {
            if (!File.Exists(FileLocation))
                return !string.IsNullOrEmpty(LastFileHash);

            // check if a file has been created since launch
            if (string.IsNullOrEmpty(LastFileHash))
                return true;

            try
            {
                return LastFileHash != MD5Hash.FromFile(FileLocation);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // deleted or locked between the check and the read; treat
                // as changed rather than crashing the caller
                return true;
            }
        }
    }

    /// <summary>
    /// <see cref="JsonManager{T}"/> that will automatically load in the JSON if it has not been already
    /// </summary>
    /// <typeparam name="T">Class</typeparam>
    public class LazyJsonManager<T> : JsonManager<T> where T : class, new()
    {
        public override T Prop
        {
            get
            {
                if (!Loaded)
                    Load();

                return _prop;
            }
            set
            {
                _prop = value;
                Loaded = true;
            }
        }

        public LazyJsonManager(string? className)
            : base(className)
        {
        }
    }
}
