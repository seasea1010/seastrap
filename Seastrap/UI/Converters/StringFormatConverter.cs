using System.Windows.Data;

namespace Seastrap.UI.Converters
{
    public class StringFormatConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string? valueStr = value as string;
            string? parameterStr = parameter as string;

            if (valueStr is null)
                return "";

            if (parameterStr is null)
                return valueStr;

            string[] args = parameterStr.Split(new char[] { '|' });

            try
            {
                return string.Format(culture ?? CultureInfo.CurrentCulture, valueStr, args);
            }
            catch (FormatException)
            {
                return valueStr;
            }
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => Binding.DoNothing;
    }
}
