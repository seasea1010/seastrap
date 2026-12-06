using System.Drawing;

namespace Seastrap.Extensions
{
    static class BootstrapperIconEx
    {
        public static IReadOnlyCollection<BootstrapperIcon> Selections => new BootstrapperIcon[]
        {
            BootstrapperIcon.IconBloxstrap,
            BootstrapperIcon.Icon2022,
            BootstrapperIcon.Icon2019,
            BootstrapperIcon.Icon2017,
            BootstrapperIcon.IconLate2015,
            BootstrapperIcon.IconEarly2015,
            BootstrapperIcon.Icon2011,
            BootstrapperIcon.Icon2008,
            BootstrapperIcon.IconCustom
        };

        // small note on handling icon sizes
        // i'm using multisize icon packs here with sizes 16, 24, 32, 48, 64 and 128
        // use this for generating multisize packs: https://www.aconvert.com/icon/

        public static Icon GetIcon(this BootstrapperIcon icon)
        {
            const string LOG_IDENT = "BootstrapperIconEx::GetIcon";

            // load the custom icon file
            if (icon == BootstrapperIcon.IconCustom)
            {
                Icon? customIcon = null;
                string location = App.Settings.Prop.BootstrapperIconCustomLocation;

                if (String.IsNullOrEmpty(location)) 
                {
                    App.Logger.WriteLine(LOG_IDENT, "Warning: custom icon is not set.");
                }
                else
                {
                    try
                    {
                        customIcon = new Icon(location);
                    }
                    catch (Exception ex)
                    {
                        App.Logger.WriteLine(LOG_IDENT, $"Failed to load custom icon!");
                        App.Logger.WriteException(LOG_IDENT, ex);
                    }
                }

                return customIcon ?? LoadEmbeddedIcon("IconBloxstrap.ico");
            }

            // the .ico files are embedded once, as manifest resources
            // (ExtractIconsTask writes the same streams out to disk);
            // they used to be duplicated in Properties.Resources as well
            return icon switch
            {
                BootstrapperIcon.Icon2008 => LoadEmbeddedIcon("Icon2008.ico"),
                BootstrapperIcon.Icon2011 => LoadEmbeddedIcon("Icon2011.ico"),
                BootstrapperIcon.IconEarly2015 => LoadEmbeddedIcon("IconEarly2015.ico"),
                BootstrapperIcon.IconLate2015 => LoadEmbeddedIcon("IconLate2015.ico"),
                BootstrapperIcon.Icon2017 => LoadEmbeddedIcon("Icon2017.ico"),
                BootstrapperIcon.Icon2019 => LoadEmbeddedIcon("Icon2019.ico"),
                BootstrapperIcon.Icon2022 => LoadEmbeddedIcon("Icon2022.ico"),
                _ => LoadEmbeddedIcon("IconBloxstrap.ico")
            };
        }

        private static Icon LoadEmbeddedIcon(string fileName)
        {
            // Icon(Stream) reads the whole stream into memory, so the
            // manifest stream can be disposed straight away
            using var stream = Resource.GetStream(fileName);
            return new Icon(stream);
        }
    }
}
