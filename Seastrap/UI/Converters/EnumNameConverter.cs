using System.Windows.Data;

namespace Seastrap.UI.Converters
{
    class EnumNameConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is not Enum enumVal)
                return value?.ToString() ?? String.Empty;

            var stringVal = enumVal.ToString();
            var type = enumVal.GetType();
            var typeName = type.FullName ?? type.Name;

            // composite [Flags] values ("A, B") and undefined values
            // have no single member to read attributes from
            var members = type.GetMember(stringVal);

            if (members.Length == 0)
                return stringVal;

            var attributes = members[0].GetCustomAttributes(typeof(EnumNameAttribute), false);

            if (attributes.Length > 0)
            {
                var attribute = (EnumNameAttribute)attributes[0];

                if (attribute is not null)
                {
                    if (attribute.StaticName is not null)
                        return attribute.StaticName;

                    if (attribute.FromTranslation is not null)
                        return Strings.ResourceManager.GetStringSafe(attribute.FromTranslation);
                }
            }

            string resourceName = String.Format(
                "{0}.{1}",
                typeName.Substring(typeName.IndexOf('.', StringComparison.Ordinal) + 1),
                stringVal);

            string? translated = Strings.ResourceManager.GetStringSafe(resourceName);
            return String.IsNullOrEmpty(translated) || translated == resourceName
                ? stringVal
                : translated;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
            => System.Windows.Data.Binding.DoNothing;
    }
}
