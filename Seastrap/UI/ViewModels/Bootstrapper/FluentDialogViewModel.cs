using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using Wpf.Ui.Appearance;

namespace Seastrap.UI.ViewModels.Bootstrapper
{
    public class FluentDialogViewModel : BootstrapperDialogViewModel
    {
        // NOTE: no longer bound in FluentDialog.xaml. The dialog sets its
        // backdrop deterministically in code before DataContext assignment
        // (a OneTime binding could re-transfer on DataContext change and
        // re-apply a backdrop after ExtendsContentIntoTitleBar=false).
        // Kept only so the design-time view model shape is unchanged.
        public BackgroundType WindowBackdropType { get; set; } = BackgroundType.Mica;

        public SolidColorBrush BackgroundColourBrush { get; set; } = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

        [Obsolete("Do not use this! This is for the designer only.", true)]
        public FluentDialogViewModel() : base()
        { }

        public FluentDialogViewModel(IBootstrapperDialog dialog, bool aero) : base(dialog)
        {
            // The transparent style is a genuinely transparent layered
            // window. Do not ask Wpf.Ui/DWM for an Aero backdrop and do not
            // tint the content grid: that combination renders as an opaque
            // black rectangle instead of showing the desktop through it.
            WindowBackdropType = aero ? BackgroundType.Disable : BackgroundType.Mica;
            BackgroundColourBrush = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        }
    }
}
