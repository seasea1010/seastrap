using System.Media;
using System.Web;
using System.Windows;
using System.Windows.Interop;

using Windows.Win32;
using Windows.Win32.Foundation;

namespace Seastrap.UI.Elements.Dialogs
{
    // hmm... do i use MVVM for this?
    // this is entirely static, so i think im fine without it, and this way is just so much more efficient

    /// <summary>
    /// Interaction logic for ExceptionDialog.xaml
    /// </summary>
    public partial class ExceptionDialog
    {
        const int MAX_GITHUB_URL_LENGTH = 8192;

        public ExceptionDialog(Exception exception)
        {
            InitializeComponent();
            AddException(exception);

            if (!App.Logger.Initialized)
                LocateLogFileButton.Content = Strings.Dialog_Exception_CopyLogContents;

            string repoUrl = $"https://github.com/{App.ProjectRepository}";

            // the issue URL and the clipboard leave this machine, so
            // both only ever carry redacted text (same scrubbing as
            // the diagnostics gist); the raw log stays in the local
            // file the locate button opens. The title is redacted
            // too: an exception message can embed a URL or path.
            string redactedLog = RedactForSharing(App.Logger.AsDocument);

            string title = HttpUtility.UrlEncode(RedactForSharing($"[BUG] {exception.GetType()}: {exception.Message}"));
            string log = HttpUtility.UrlEncode(redactedLog);

            string issueUrl = $"{repoUrl}/issues/new?template=bug_report.yaml&title={title}&log={log}";

            if (issueUrl.Length > MAX_GITHUB_URL_LENGTH)
            {
                // url is way too long for github. remove the log parameter.
                issueUrl = $"{repoUrl}/issues/new?template=bug_report.yaml&title={title}";

                if (issueUrl.Length > MAX_GITHUB_URL_LENGTH)
                    issueUrl = $"{repoUrl}/issues/new?template=bug_report.yaml"; // bruh
            }

            string helpMessage = String.Format(Strings.Dialog_Exception_Info_2, issueUrl);

            //if (!App.IsActionBuild && !App.BuildMetadata.Machine.Contains("pizzaboxer", StringComparison.Ordinal))
                //helpMessage = String.Format(Strings.Dialog_Exception_Info_2_Alt, wikiUrl);

            HelpMessageMDTextBlock.MarkdownText = helpMessage;
            VersionText.Text = String.Format(Strings.Dialog_Exception_Version, App.Version);

            ReportExceptionButton.Click += (_, _) => Utilities.ShellExecute(issueUrl);

            LocateLogFileButton.Click += delegate
            {
                if (App.Logger.Initialized && !String.IsNullOrEmpty(App.Logger.FileLocation))
                    Utilities.ShellExecute(App.Logger.FileLocation);
                else
                    Clipboard.SetDataObject(redactedLog);
            };

            CloseButton.Click += delegate
            {
                Close();
            };

            SystemSounds.Hand.Play();

            Loaded += delegate
            {
                IntPtr hWnd = new WindowInteropHelper(this).Handle;
                PInvoke.FlashWindow((HWND)hWnd, true);
            };
        }

        // Redact throws when scrubbing times out; sharing nothing is
        // the only safe fallback, and the dialog itself must not die
        // trying to report the original exception
        private static string RedactForSharing(string text)
        {
            try
            {
                return GistSync.Redact(text);
            }
            catch (Exception)
            {
                return "[omitted: log redaction failed]";
            }
        }

        private void AddException(Exception exception, bool inner = false)
        {
            if (!inner)
                // redacted: the dialog may be screenshotted for support and
                // exception messages can embed URLs or paths
                ErrorRichTextBox.Selection.Text = RedactForSharing($"{exception.GetType()}: {exception.Message}");

            if (exception.InnerException is null)
                return;

            ErrorRichTextBox.Selection.Text += RedactForSharing($"\n\n[Inner Exception]\n{exception.InnerException.GetType()}: {exception.InnerException.Message}");

            AddException(exception.InnerException, true);
        }
    }
}
