using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// Interaction logic for FastFlagPresetImportDialog.xaml
    ///
    /// Paste a GitHub URL, fetch the preset, preview exactly what
    /// would be applied (valid flags, skipped entries, overwrites),
    /// and only apply on an explicit confirmation click. Applying
    /// goes through FastFlagManager.SetValue, the same pending-change
    /// path as manual editing, so the settings window's save flow
    /// persists it.
    /// </summary>
    public partial class FastFlagPresetImportDialog
    {
        public MessageBoxResult Result = MessageBoxResult.Cancel;

        /// <summary>Flags applied, when <see cref="Result"/> is OK.</summary>
        public int AppliedCount { get; private set; }

        /// <summary>Entries skipped by validation, when applied.</summary>
        public int SkippedCount { get; private set; }

        private FastFlagPresetPreview? _preview;
        private CancellationTokenSource? _fetchCancellation;
        private bool _fetching;

        public FastFlagPresetImportDialog()
        {
            InitializeComponent();

            Loaded += (_, _) => UrlTextBox.Focus();
            Closed += (_, _) => _fetchCancellation?.Cancel();
        }

        private void UrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            // the preview must always match the URL in the box: editing
            // the URL invalidates a fetched preview so Apply can never
            // apply something other than what was previewed
            if (_preview is not null)
            {
                _preview = null;
                PreviewPanel.Visibility = Visibility.Collapsed;
                ApplyButton.IsEnabled = false;
            }

            ErrorText.Visibility = Visibility.Collapsed;
        }

        private void UrlTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && !_fetching)
            {
                e.Handled = true;
                _ = FetchAsync();
            }
        }

        private void FetchButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_fetching)
                _ = FetchAsync();
        }

        private async Task FetchAsync()
        {
            const string LOG_IDENT = "FastFlagPresetImportDialog::FetchAsync";

            _fetching = true;
            _preview = null;
            PreviewPanel.Visibility = Visibility.Collapsed;
            ApplyButton.IsEnabled = false;
            ErrorText.Visibility = Visibility.Collapsed;
            FetchingPanel.Visibility = Visibility.Visible;
            FetchButton.IsEnabled = false;
            UrlTextBox.IsEnabled = false;

            _fetchCancellation?.Dispose();
            _fetchCancellation = new CancellationTokenSource();

            try
            {
                FastFlagPresetPreview preview = await FastFlagPresetFetcher.FetchAsync(
                    UrlTextBox.Text, _fetchCancellation.Token);

                _preview = preview;
                ShowPreview(preview);
            }
            catch (OperationCanceledException)
            {
                // dialog closed while fetching; nothing to report
            }
            catch (FastFlagPresetException ex)
            {
                ShowError(DescribeError(ex));
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Unexpected failure fetching FastFlag preset");
                App.Logger.WriteException(LOG_IDENT, ex);
                ShowError(Strings.Dialog_FastFlagPresetImport_Error_FetchFailed);
            }
            finally
            {
                _fetching = false;
                FetchingPanel.Visibility = Visibility.Collapsed;
                FetchButton.IsEnabled = true;
                UrlTextBox.IsEnabled = true;
            }
        }

        private void ShowPreview(FastFlagPresetPreview preview)
        {
            int overwriteCount = preview.Flags.Keys.Count(
                name => App.FastFlags.GetValue(name) is not null);

            PreviewSummaryText.Text = String.Format(
                Strings.Dialog_FastFlagPresetImport_PreviewSummary,
                preview.SourceDescription,
                preview.Flags.Count,
                preview.SkippedNames.Count,
                overwriteCount);

            // same threshold as the editor's large-config warning
            LargeWarningText.Visibility = preview.Flags.Count > 16
                ? Visibility.Visible
                : Visibility.Collapsed;

            PreviewListBox.Items.Clear();

            foreach (var pair in preview.Flags.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                string line = $"{pair.Key} = {pair.Value}";

                if (App.FastFlags.GetValue(pair.Key) is not null)
                    line += " " + Strings.Dialog_FastFlagPresetImport_OverwriteMarker;

                PreviewListBox.Items.Add(line);
            }

            if (preview.SkippedNames.Count > 0)
            {
                SkippedText.Text = String.Format(
                    Strings.Dialog_FastFlagPresetImport_SkippedList,
                    String.Join(", ", preview.SkippedNames.Take(25))
                        + (preview.SkippedNames.Count > 25 ? "..." : ""));
                SkippedText.Visibility = Visibility.Visible;
            }
            else
            {
                SkippedText.Visibility = Visibility.Collapsed;
            }

            PreviewPanel.Visibility = Visibility.Visible;
            ApplyButton.Content = String.Format(
                Strings.Dialog_FastFlagPresetImport_ApplyButtonWithCount, preview.Flags.Count);
            ApplyButton.IsEnabled = true;
        }

        private void ShowError(string message)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = Visibility.Visible;
        }

        private static string DescribeError(FastFlagPresetException ex) => ex.Kind switch
        {
            FastFlagPresetErrorKind.InvalidUrl =>
                Strings.Dialog_FastFlagPresetImport_Error_InvalidUrl,
            FastFlagPresetErrorKind.NotFound =>
                Strings.Dialog_FastFlagPresetImport_Error_NotFound,
            FastFlagPresetErrorKind.RateLimited =>
                Strings.Dialog_FastFlagPresetImport_Error_RateLimited,
            FastFlagPresetErrorKind.AccessDenied =>
                Strings.Dialog_FastFlagPresetImport_Error_AccessDenied,
            FastFlagPresetErrorKind.TooLarge =>
                Strings.Dialog_FastFlagPresetImport_Error_TooLarge,
            FastFlagPresetErrorKind.AmbiguousGistFile => String.Format(
                Strings.Dialog_FastFlagPresetImport_Error_AmbiguousGist,
                String.Join(", ", ex.FileNames)),
            FastFlagPresetErrorKind.NotJson =>
                Strings.Dialog_FastFlagPresetImport_Error_NotJson,
            FastFlagPresetErrorKind.NoValidFlags => String.Format(
                Strings.Dialog_FastFlagPresetImport_Error_NoValidFlags, ex.SkippedCount),
            _ => ex.StatusCode is int status
                ? String.Format(Strings.Dialog_FastFlagPresetImport_Error_FetchFailedStatus, status)
                : Strings.Dialog_FastFlagPresetImport_Error_FetchFailed
        };

        private void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            if (_preview is null)
                return;

            foreach (var pair in _preview.Flags)
                App.FastFlags.SetValue(pair.Key, pair.Value);

            AppliedCount = _preview.Flags.Count;
            SkippedCount = _preview.SkippedNames.Count;
            Result = MessageBoxResult.OK;
            Close();
        }
    }
}
