using System.Windows;
using System.Windows.Controls;

namespace Seastrap.UI.Elements.About.Pages
{
    /// <summary>Embedded changelog (item 100): shipped in the binary so
    /// it works offline and matches the build it describes. Entries are
    /// summaries, newest first; the update feed's notes remain the
    /// per-release detail for automatic updates.</summary>
    public partial class ChangelogPage
    {
        public ChangelogPage()
        {
            InitializeComponent();

            AddEntry(Strings.Changelog_Next_Title, Strings.Changelog_Next_Body);
            AddEntry(Strings.Changelog_V1518_Title, Strings.Changelog_V1518_Body);
            AddEntry(Strings.Changelog_V1517_Title, Strings.Changelog_V1517_Body);
            AddEntry(Strings.Changelog_V150_Title, Strings.Changelog_V150_Body);
            AddEntry(Strings.Changelog_V130_Title, Strings.Changelog_V130_Body);
        }

        private void AddEntry(string title, string body)
        {
            ContentList.Children.Add(new TextBlock
            {
                Text = title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 15,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            });
            ContentList.Children.Add(new TextBlock
            {
                Text = body,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16),
                Foreground = (System.Windows.Media.Brush)FindResource("TextFillColorTertiaryBrush")
            });
        }
    }
}
