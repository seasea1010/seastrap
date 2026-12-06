using System.Text;

namespace Seastrap.Extensions
{
    static class CustomThemeTemplateEx
    {
        const string EXAMPLES_URL = "https://github.com/selvoxel/custom-bootstrapper-examples";

        public static string GetFileName(this CustomThemeTemplate template)
        {
            return $"CustomBootstrapperTemplate_{template}.xml";
        }

        public static string GetFileContents(this CustomThemeTemplate template)
        {
            // synchronous read of an embedded resource; .Result on the
            // async version is a sync-over-async deadlock risk on the
            // UI thread for no benefit
            string contents = Resource.GetStringSync(template.GetFileName());

            switch (template)
            {
                case CustomThemeTemplate.Blank:
                    {
                        string moreText = string.Format(Strings.CustomTheme_Templates_Blank_MoreExamples, EXAMPLES_URL);
                        return contents.Replace("{0}", Strings.CustomTheme_Templates_Blank_UIElements).Replace("{1}", moreText);
                    }
                case CustomThemeTemplate.Simple:
                    {
                        string moreText = string.Format(Strings.CustomTheme_Templates_Simple_MoreExamples, EXAMPLES_URL);
                        return contents.Replace("{0}", moreText);
                    }
                default:
                    Debug.Assert(false);
                    return contents;
            }
        }
    }
}
