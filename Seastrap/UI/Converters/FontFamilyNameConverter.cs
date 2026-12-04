using System.Windows;
using System.Windows.Data;

namespace Seastrap.UI.Converters
{
    /// <summary>
    /// Converts a font family name to the resolved font family for that
    /// name, through FontHelper so downloaded Google Fonts families (which
    /// are file-based) resolve too. Returns UnsetValue when the name cannot
    /// be resolved, leaving the target property unset so the element falls
    /// back to the normal UI font instead of failing.
    /// </summary>
    class FontFamilyNameConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not string familyName)
                return DependencyProperty.UnsetValue;

            try
            {
                return FontHelper.ResolveFontFamily(familyName) ?? (object)DependencyProperty.UnsetValue;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("FontFamilyNameConverter::Convert", $"Failed to resolve a font for '{familyName}'");
                App.Logger.WriteException("FontFamilyNameConverter::Convert", ex);

                return DependencyProperty.UnsetValue;
            }
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            throw new NotSupportedException();
        }
    }
}
