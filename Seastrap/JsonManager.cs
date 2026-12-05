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
            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Load";

            App.Logger.WriteLine(LOG_IDENT, $"Loading from {FileLocation}...");

            try
            {
                if (File.Exists(FileLocation))
                {
                    string contents = File.ReadAllText(FileLocation);

                    T? settings = JsonSerializer.Deserialize<T>(contents);

                    if (settings is null)
                        throw new ArgumentNullException("Deserialization returned null");

                    _prop = settings;
                    Loaded = true;
                    LastFileHash = MD5Hash.FromString(contents);

                    App.Logger.WriteLine(LOG_IDENT, "Loaded successfully!");

                    return true;
                }
                else
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Could not find {FileLocation}.");
                    Loaded = true;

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
                try
                {
                    if (File.Exists(FileLocation))
                        File.Copy(FileLocation, FileLocation + ".bak", true);
                }
                catch (Exception copyEx)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"Failed to create backup file: {FileLocation}.bak");
                    App.Logger.WriteException(LOG_IDENT, copyEx);
                }

                Loaded = true;

                return false;
            }
        }

        public virtual void Save()
        {
            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Save";
            
            App.Logger.WriteLine(LOG_IDENT, $"Saving to {FileLocation}...");

            string directory = Path.GetDirectoryName(FileLocation)!;

            Directory.CreateDirectory(directory);

            // When the on-disk file could not be loaded this session, the
            // in-memory values are defaults, so saving would silently
            // replace data we never managed to read. Refresh the backup of
            // whatever is on disk right now before overwriting it, so the
            // original stays recoverable from the .bak file.
            if (LoadFailed && File.Exists(FileLocation))
            {
                try
                {
                    File.Copy(FileLocation, FileLocation + ".bak", true);
                    App.Logger.WriteLine(LOG_IDENT, "The file on disk could not be loaded this session; refreshed its .bak backup before overwriting");
                }
                catch (Exception backupEx)
                {
                    App.Logger.WriteLine(LOG_IDENT, "Failed to refresh the backup before overwriting an unreadable file");
                    App.Logger.WriteException(LOG_IDENT, backupEx);
                }
            }

            // write to a temp file in the same directory first, then replace
            // the target, so a reader in another process never observes a
            // partially written file and a failed save never truncates the
            // existing one
            string tempFileLocation = Path.Combine(directory, $".{FileName}.{Guid.NewGuid():N}.tmp");

            try
            {
                string contents = JsonSerializer.Serialize(Prop, new JsonSerializerOptions { WriteIndented = true });

                File.WriteAllText(tempFileLocation, contents);

                if (File.Exists(FileLocation))
                    File.Replace(tempFileLocation, FileLocation, null);
                else
                    File.Move(tempFileLocation, FileLocation);

                LastFileHash = MD5Hash.FromString(contents);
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

                string errorMessage = string.Format(Resources.Strings.Bootstrapper_JsonManagerSaveFailed, ClassName, ex.Message);
                Frontend.ShowMessageBox(errorMessage, System.Windows.MessageBoxImage.Warning);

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

        public virtual void Delete()
        {
            string LOG_IDENT = $"{LOG_IDENT_CLASS}::Delete";

            try
            {
                if (File.Exists(FileLocation))
                {
                    File.Delete(FileLocation);

                    Loaded = false;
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
            // check if a file has been created since launch
            if (string.IsNullOrEmpty(LastFileHash) && File.Exists(FileLocation))
                return true;

            return LastFileHash != MD5Hash.FromFile(FileLocation);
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
