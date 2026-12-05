using Seastrap.UI.ViewModels.Dialogs;
using Seastrap.UI.ViewModels.Installer;
using SimpleFeedReader;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Wpf.Ui.Mvvm.Interfaces;

namespace Seastrap.UI.Elements.Dialogs
{
    /// <summary>
    /// Interaction logic for LaunchMenuDialog.xaml
    /// </summary>
    public partial class LaunchMenuDialog
    {
        public NextAction CloseAction = NextAction.Terminate;

        private LaunchMenuViewModel ViewModel = new(false);

        public LaunchMenuDialog()
        {
            ViewModel.CloseWindowRequest += (_, closeAction) =>
            {
                CloseAction = closeAction;
                Close();
            };

            DataContext = ViewModel;

            InitializeComponent();

            string logoFilename = "WordmarkDark.png";

            if (App.Settings.Prop.Theme.GetFinal() == Theme.Light)
                logoFilename = "WordmarkLight.png";

            Logo.Source = new BitmapImage(new Uri($"pack://application:,,,/Resources/{logoFilename}"));

            // one-time notice left behind by a manual update: shown only
            // when the copy now running is the version that was installed,
            // and cleared either way so it appears exactly once
            try
            {
                string noticeVersion = App.State.Prop.PendingUpdateNoticeVersion;

                if (!String.IsNullOrEmpty(noticeVersion))
                {
                    if (noticeVersion == App.Version)
                    {
                        UpdateNoticeText.Text = String.Format(Strings.ManualUpdate_UpdatedNotice, App.Version);
                        UpdateNoticeText.Visibility = Visibility.Visible;
                    }

                    App.State.Prop.PendingUpdateNoticeVersion = "";
                    App.State.Save();
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteException("LaunchMenuDialog", ex);
            }
        }

    }
}

