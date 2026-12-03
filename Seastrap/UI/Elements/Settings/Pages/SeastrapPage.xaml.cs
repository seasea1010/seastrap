using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Seastrap.UI.ViewModels.Settings;

namespace Seastrap.UI.Elements.Settings.Pages
{
    /// <summary>
    /// Interaction logic for SeastrapPage.xaml
    /// </summary>
    public partial class SeastrapPage
    {
        public SeastrapPage()
        {
            DataContext = new SeastrapViewModel();
            InitializeComponent();
        }
    }
}
