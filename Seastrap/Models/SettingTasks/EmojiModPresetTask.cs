using System.Windows;

using Seastrap.Models.SettingTasks.Base;

namespace Seastrap.Models.SettingTasks
{
    public class EmojiModPresetTask : EnumBaseTask<EmojiType>
    {
        private string _filePath => Path.Combine(Paths.Modifications, @"content\fonts\TwemojiMozilla.ttf");

        private IEnumerable<KeyValuePair<EmojiType, string>>? QueryCurrentValue()
        {
            if (!File.Exists(_filePath))
                return null;

            using var fileStream = File.OpenRead(_filePath);
            string hash = MD5Hash.Stringify(App.MD5Provider.ComputeHash(fileStream));

            return EmojiTypeEx.Hashes.Where(x => x.Value == hash);
        }

        public EmojiModPresetTask() : base("ModPreset", "EmojiFont")
        {
            var query = QueryCurrentValue();

            if (query is not null)
                OriginalState = query.FirstOrDefault().Key;
        }

        public override async void Execute()
        {
            const string LOG_IDENT = "EmojiModPresetTask::Execute";

            var query = QueryCurrentValue();

            if (NewState != EmojiType.Default && (query is null || query.FirstOrDefault().Key != NewState))
            {
                // download to a temp file and only replace the installed
                // font after the integrity check passes: writing straight
                // to _filePath would leave a truncated or unverified file
                // behind whenever the download fails midway
                string tempPath = _filePath + ".tmp";

                try
                {
                    using var response = await App.HttpClient.GetAsync(NewState.GetUrl());

                    response.EnsureSuccessStatusCode();

                    Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);

                    await using (var fileStream = new FileStream(tempPath, FileMode.Create))
                    {
                        await response.Content.CopyToAsync(fileStream);
                    }

                    // verify the downloaded font against the expected MD5 for this
                    // emoji type before keeping it; a mismatch means the download
                    // cannot be trusted, so delete it and fail instead of installing
                    string expectedHash = NewState.GetHash();
                    string downloadedHash = MD5Hash.FromFile(tempPath);

                    if (!String.Equals(downloadedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(tempPath);

                        throw new InvalidDataException($"Downloaded emoji font for {NewState} failed its integrity check (expected MD5 {expectedHash}, got {downloadedHash})");
                    }

                    Filesystem.AssertReadOnly(_filePath);
                    File.Move(tempPath, _filePath, true);

                    App.Logger.WriteLine(LOG_IDENT, $"Downloaded emoji font for {NewState} passed its integrity check");

                    OriginalState = NewState;
                }
                catch (Exception ex)
                {
                    App.Logger.WriteException(LOG_IDENT, ex);

                    try { File.Delete(tempPath); } catch { }

                    Frontend.ShowConnectivityDialog(
                        String.Format(Strings.Dialog_Connectivity_UnableToConnect, "GitHub"),
                        $"{Strings.Menu_Mods_Presets_EmojiType_Error}\n\n{Strings.Dialog_Connectivity_TryAgainLater}",
                        MessageBoxImage.Warning,
                        ex
                    );
                }
            }
            else if (query is not null && query.Any())
            {
                Filesystem.AssertReadOnly(_filePath);
                File.Delete(_filePath);

                OriginalState = NewState;
            }
        }
    }
}
