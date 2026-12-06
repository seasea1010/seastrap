using System.Windows.Controls;

using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for GamesPage.xaml. This is the single
    /// consolidated games page: favorites / in-game friends /
    /// player finder in the first tab, with the existing game
    /// explorer, play statistics and media pages hosted unchanged
    /// in the other three tabs.
    ///
    /// The hosted pages are created lazily, when their tab is first
    /// selected, so opening the games page does not start the
    /// explorer's network loads, the statistics read or the media
    /// folder scan / volume poll. Each hosted page is created only
    /// once; their own Loaded/Unloaded handling (cancelling pending
    /// explorer requests, pausing the media volume poll) keeps
    /// working as tabs are switched.
    /// </summary>
    public partial class GamesPage
    {
        public GamesPage()
        {
            DataContext = new GamesViewModel();
            InitializeComponent();
        }

        private void GameTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // SelectionChanged bubbles up from controls inside the
            // tabs (combo boxes, lists); only react to the tab
            // control's own selection.
            if (e.Source != GameTabs)
                return;

            if (GameExplorerTab?.IsSelected == true && GameExplorerFrame.Content is null)
                GameExplorerFrame.Content = new GameExplorerPage();
            else if (StatisticsTab?.IsSelected == true && StatisticsFrame.Content is null)
                StatisticsFrame.Content = new StatisticsPage();
            else if (MediaTab?.IsSelected == true && MediaFrame.Content is null)
                MediaFrame.Content = new MediaPage();
        }
    }
}
