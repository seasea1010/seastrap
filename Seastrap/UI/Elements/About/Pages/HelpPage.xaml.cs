using System.Windows;
using System.Windows.Controls;

namespace Seastrap.UI.Elements.About.Pages
{
    /// <summary>Built-in help / FAQ (item 99). Fully offline: the text
    /// ships in the string resources, nothing is fetched.</summary>
    public partial class HelpPage
    {
        public HelpPage()
        {
            InitializeComponent();

            AddSection(Strings.Help_Intro, null);
            AddSection(Strings.Help_Q1, Strings.Help_A1);
            AddSection(Strings.Help_Q2, Strings.Help_A2);
            AddSection(Strings.Help_Q3, Strings.Help_A3);
            AddSection(Strings.Help_Q4, Strings.Help_A4);
            AddSection(Strings.Help_Q5, Strings.Help_A5);
            AddSection(Strings.Help_Q6, Strings.Help_A6);
        }

        private void AddSection(string heading, string? body)
        {
            ContentList.Children.Add(new TextBlock
            {
                Text = heading,
                FontWeight = body is null ? FontWeights.Normal : FontWeights.SemiBold,
                FontSize = body is null ? 14 : 15,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, body is null ? 16 : 4)
            });

            if (body is not null)
            {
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
}
