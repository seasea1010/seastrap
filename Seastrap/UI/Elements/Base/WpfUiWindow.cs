using System.Windows;
using System.Windows.Interop;
using System.Windows.Navigation;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using Wpf.Ui.Mvvm.Contracts;
using Wpf.Ui.Mvvm.Services;

namespace Seastrap.UI.Elements.Base
{
    public abstract class WpfUiWindow : UiWindow
    {
        private readonly IThemeService _themeService = new ThemeService();

        public WpfUiWindow()
        {
            ApplyTheme();
        }

        public void ApplyTheme()
        {
            const int customThemeIndex = 2; // index for CustomTheme merged dictionary

            _themeService.SetTheme(App.Settings.Prop.Theme.GetFinal() == Enums.Theme.Dark ? ThemeType.Dark : ThemeType.Light);
            Seastrap.Utility.AppThemeApplier.ApplyAccent(_themeService);
            Seastrap.Utility.AppThemeApplier.ApplyBackground();

            // backdrop material only for Tide's own main windows;
            // bootstrapper dialogs manage their own (incl. the
            // transparent style) and must not be overridden here
            string ns = GetType().Namespace ?? "";
            if (ns.Contains(".Settings") || ns.Contains(".About"))
            {
                WindowBackdropType = App.Settings.Prop.AppBackdrop switch
                {
                    Enums.AppBackdrop.Acrylic => BackgroundType.Acrylic,
                    Enums.AppBackdrop.Tabbed => BackgroundType.Tabbed,
                    Enums.AppBackdrop.Solid => BackgroundType.Disable,
                    _ => BackgroundType.Mica
                };
            }

            // there doesn't seem to be a way to query the name for merged dictionaries
            var dict = new ResourceDictionary { Source = new Uri($"pack://application:,,,/UI/Style/{Enum.GetName(App.Settings.Prop.Theme.GetFinal())}.xaml") };
            Application.Current.Resources.MergedDictionaries[customThemeIndex] = dict;

#if QA_BUILD
            this.BorderBrush = System.Windows.Media.Brushes.Red;
            this.BorderThickness = new Thickness(4);
#endif
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            if (App.Settings.Prop.WPFSoftwareRender || App.LaunchSettings.NoGPUFlag.Active)
            {
                if (PresentationSource.FromVisual(this) is HwndSource hwndSource)
                    hwndSource.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
            }

            base.OnSourceInitialized(e);
        }

        protected void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            Utilities.ShellExecute(e.Uri.AbsoluteUri);
        }
    }
}
