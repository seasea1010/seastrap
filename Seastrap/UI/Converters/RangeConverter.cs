using System.Windows.Data;

namespace Seastrap.UI.Converters
{
    internal class RangeConverter : IValueConverter
    {
        public int? From { get; set; }

        public int? To { get; set; }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            int numvalue;

            try
            {
                if (value is null)
                    return false;

                numvalue = System.Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return false;
            }

            if (From is null)
                return numvalue < To;

            if (To is null)
                return numvalue > From;

            return numvalue > From && numvalue < To;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => Binding.DoNothing;
    }
}
