using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Xml.Linq;

namespace Seastrap.UI.Elements.Bootstrapper
{
    public partial class CustomDialog
    {
        struct GetImageSourceDataResult
        {
            public bool IsIcon = false;
            public Uri? Uri = null;

            public GetImageSourceDataResult()
            {
            }
        }

        private static string GetXmlAttribute(XElement element, string attributeName, string? defaultValue = null)
        {
            var attribute = element.Attribute(attributeName);

            if (attribute == null)
            {
                if (defaultValue != null)
                    return defaultValue;

                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMissing", element.Name, attributeName);
            }

            return attribute.Value.ToString();
        }

        private static T ParseXmlAttribute<T>(XElement element, string attributeName, T? defaultValue = null) where T : struct
        {
            var attribute = element.Attribute(attributeName);

            if (attribute == null)
            {
                if (defaultValue != null)
                    return (T)defaultValue;

                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMissing", element.Name, attributeName);
            }

            T? parsed = ConvertValue<T>(attribute.Value);
            if (parsed == null)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeInvalidType", element.Name, attributeName, typeof(T).Name);

            return (T)parsed;
        }

        /// <summary>
        /// ParseXmlAttribute but the default value is always null
        /// </summary>
        private static T? ParseXmlAttributeNullable<T>(XElement element, string attributeName) where T : struct
        {
            var attribute = element.Attribute(attributeName);

            if (attribute == null)
                return null;

            T? parsed = ConvertValue<T>(attribute.Value);
            if (parsed == null)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeInvalidType", element.Name, attributeName, typeof(T).Name);

            return (T)parsed;
        }

        private static void ValidateXmlElement(string elementName, string attributeName, int value, int? min = null, int? max = null)
        {
            if (min != null && value < min)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMustBeLargerThanMin", elementName, attributeName, min);
            if (max != null && value > max)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMustBeSmallerThanMax", elementName, attributeName, max);
        }

        private static void ValidateXmlElement(string elementName, string attributeName, double value, double? min = null, double? max = null)
        {
            if (min != null && value < min)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMustBeLargerThanMin", elementName, attributeName, min);
            if (max != null && value > max)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMustBeSmallerThanMax", elementName, attributeName, max);
        }

        // You can't do numeric only generics in .NET 6. The feature is exclusive to .NET 7+.
        private static int ParseXmlAttributeClamped(XElement element, string attributeName, int? defaultValue = null, int? min = null, int? max = null)
        {
            int value = ParseXmlAttribute<int>(element, attributeName, defaultValue);
            ValidateXmlElement(element.Name.ToString(), attributeName, value, min, max);
            return value;
        }

        private static FontWeight GetFontWeightFromXElement(XElement element)
        {
            string? value = element.Attribute("FontWeight")?.Value?.ToString();
            if (string.IsNullOrEmpty(value))
                value = "Normal";

            // bruh
            // https://learn.microsoft.com/en-us/dotnet/api/system.windows.fontweights?view=windowsdesktop-6.0
            switch (value)
            {
                case "Thin":
                    return FontWeights.Thin;

                case "ExtraLight":
                case "UltraLight":
                    return FontWeights.ExtraLight;

                case "Medium":
                    return FontWeights.Medium;

                case "Normal":
                case "Regular":
                    return FontWeights.Normal;

                case "DemiBold":
                case "SemiBold":
                    return FontWeights.DemiBold;

                case "Bold":
                    return FontWeights.Bold;

                case "ExtraBold":
                case "UltraBold":
                    return FontWeights.ExtraBold;

                case "Black":
                case "Heavy":
                    return FontWeights.Black;

                case "ExtraBlack":
                case "UltraBlack":
                    return FontWeights.UltraBlack;

                default:
                    throw new CustomThemeException("CustomTheme.Errors.UnknownEnumValue", element.Name, "FontWeight", value);
            }
        }

        private static FontStyle GetFontStyleFromXElement(XElement element)
        {
            string? value = element.Attribute("FontStyle")?.Value?.ToString();
            if (string.IsNullOrEmpty(value))
                value = "Normal";

            switch (value)
            {
                case "Normal":
                    return FontStyles.Normal;

                case "Italic":
                    return FontStyles.Italic;

                case "Oblique":
                    return FontStyles.Oblique;

                default:
                    throw new CustomThemeException("CustomTheme.Errors.UnknownEnumValue", element.Name, "FontStyle", value);
            }
        }

        private static TextDecorationCollection? GetTextDecorationsFromXElement(XElement element)
        {
            string? value = element.Attribute("TextDecorations")?.Value?.ToString();
            if (string.IsNullOrEmpty(value))
                return null;

            switch (value)
            {
                case "Baseline":
                    return TextDecorations.Baseline;

                case "OverLine":
                    return TextDecorations.OverLine;

                case "Strikethrough":
                    return TextDecorations.Strikethrough;

                case "Underline":
                    return TextDecorations.Underline;

                default:
                    throw new CustomThemeException("CustomTheme.Errors.UnknownEnumValue", element.Name, "TextDecorations", value);
            }
        }

        private static string? GetTranslatedText(string? text)
        {
            if (text == null || !text.StartsWith('{') || !text.EndsWith('}'))
                return text; // can't be translated (not in the correct format)

            string resourceName = text[1..^1];

            if (resourceName == "Version")
                return App.Version;

            return Strings.ResourceManager.GetStringSafe(resourceName);
        }

        // Theme XML is untrusted input (themes are shared between users),
        // so every external reference in it must stay inside the theme's
        // own folder. A reference is either "theme://<relative path>" or
        // a plain relative path; rooted paths, UNC paths, drive letters
        // and URI forms (http:, file:, pack:, ...) are all rejected, and
        // the fully-resolved path must still be contained in ThemeDir,
        // so ".." segments and reparse points cannot escape it either.
        private static bool TryResolveThemePath(CustomDialog dialog, string? sourcePath, out string fullPath)
        {
            fullPath = string.Empty;

            if (String.IsNullOrWhiteSpace(sourcePath) || String.IsNullOrWhiteSpace(dialog.ThemeDir))
                return false;

            string relative = sourcePath.Trim();

            if (relative.StartsWith("theme://", StringComparison.OrdinalIgnoreCase))
                relative = relative["theme://".Length..];

            // after the optional theme:// prefix only a plain relative
            // path may remain: no scheme/drive/ADS colon, no rooted or
            // UNC prefix
            if (relative.Length == 0
                || relative.IndexOfAny(new[] { ':', '\0' }) != -1
                || Path.IsPathRooted(relative))
                return false;

            try
            {
                string themeRoot = Path.GetFullPath(dialog.ThemeDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                // if the theme folder itself is a reparse point, compare
                // against where it really points
                string? resolvedRoot = ResolveReparsePoint(themeRoot);

                if (resolvedRoot == string.Empty)
                    return false;

                if (resolvedRoot != null)
                    themeRoot = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                string candidate = Path.GetFullPath(Path.Combine(themeRoot, relative));

                if (!IsPathUnderDirectory(candidate, themeRoot))
                    return false;

                // a junction/symlink inside the theme folder must not
                // smuggle the reference outside it either
                string? realPath = ResolveReparsePointsUnder(themeRoot, candidate);

                if (realPath == null || !IsPathUnderDirectory(realPath, themeRoot))
                    return false;

                fullPath = realPath;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static bool IsPathUnderDirectory(string path, string directory)
        {
            string root = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Walks the components of <paramref name="candidate"/> below
        /// <paramref name="root"/>, replacing any reparse point with its
        /// final target. Returns null if a reparse point's target cannot
        /// be determined. Nonexistent components are left as-is (the
        /// caller loading the file will report the missing file).
        /// </summary>
        private static string? ResolveReparsePointsUnder(string root, string candidate)
        {
            string relative = Path.GetRelativePath(root, candidate);
            string current = root;

            foreach (string segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.Length == 0 || segment == ".")
                    continue;

                current = Path.Combine(current, segment);

                string? resolved = ResolveReparsePoint(current);

                if (resolved == string.Empty)
                    return null;

                if (resolved != null)
                    current = resolved;
            }

            return current;
        }

        /// <summary>
        /// Returns the final target of <paramref name="path"/> if it is
        /// an existing reparse point, an empty string if it is one but
        /// its target cannot be determined, and null if it is not a
        /// reparse point (or does not exist).
        /// </summary>
        private static string? ResolveReparsePoint(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return null;

            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                return null;

            FileSystemInfo info = Directory.Exists(path)
                ? new DirectoryInfo(path)
                : new FileInfo(path);

            return info.ResolveLinkTarget(true)?.FullName ?? string.Empty;
        }

        private static GetImageSourceDataResult GetImageSourceData(CustomDialog dialog, string name, XElement xmlElement)
        {
            string path = GetXmlAttribute(xmlElement, name);

            if (path == "{Icon}")
                return new GetImageSourceDataResult { IsIcon = true };

            // images may only come from inside the theme folder: no
            // http/file/UNC references to arbitrary locations
            if (!TryResolveThemePath(dialog, path, out string fullPath))
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeParseError", xmlElement.Name, name, "theme-local image path");

            var result = new Uri(fullPath);

            if (!result.IsFile || result.Host.Length != 0)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeBlacklistedUriScheme", xmlElement.Name, name, result.Scheme);

            return new GetImageSourceDataResult { Uri = result };
        }

        private static bool IsFontFileExtension(string extension)
            => extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".otf", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// FontFamily may be a plain installed family name (or a
        /// comma-separated fallback list of them), or a font file inside
        /// the theme folder ("theme://font.ttf#Family Name" or a plain
        /// relative path). URI forms (http:, file:, pack:, UNC, rooted
        /// paths) are rejected so a theme cannot make Tide fetch or
        /// load fonts from outside its own folder.
        /// </summary>
        private static FontFamily? GetFontFamilyFromXElement(CustomDialog dialog, XElement xmlElement)
        {
            string? value = xmlElement.Attribute("FontFamily")?.Value?.Trim();

            if (String.IsNullOrEmpty(value))
                return null;

            // split off the optional "#Family Name" fragment used by
            // local font files
            string pathPart = value;
            string? familyPart = null;
            int hashIdx = value.IndexOf('#');

            if (hashIdx != -1)
            {
                pathPart = value[..hashIdx];
                familyPart = value[(hashIdx + 1)..];

                if (familyPart.Length == 0
                    || familyPart.IndexOfAny(new[] { '/', '\\', ':', '<', '>', '"', '|', '?', '*', '\0' }) != -1)
                    throw new CustomThemeException("CustomTheme.Errors.ElementAttributeParseError", xmlElement.Name, "FontFamily", "FontFamily");
            }

            bool looksLikePath = pathPart.StartsWith("theme://", StringComparison.OrdinalIgnoreCase)
                || pathPart.IndexOfAny(new[] { '/', '\\' }) != -1
                || IsFontFileExtension(Path.GetExtension(pathPart));

            if (!looksLikePath)
            {
                // plain family name: no URI scheme and no fragment
                if (familyPart != null
                    || value.IndexOfAny(new[] { ':', '<', '>', '"', '|', '?', '*', '\0' }) != -1)
                {
                    int colonIdx = value.IndexOf(':');
                    string scheme = colonIdx > 0 ? value[..colonIdx] : value;
                    throw new CustomThemeException("CustomTheme.Errors.ElementAttributeBlacklistedUriScheme", xmlElement.Name, "FontFamily", scheme);
                }

                return new FontFamily(value);
            }

            if (!IsFontFileExtension(Path.GetExtension(pathPart))
                || !TryResolveThemePath(dialog, pathPart, out string fullPath))
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeParseError", xmlElement.Name, "FontFamily", "theme-local font file");

            return new FontFamily(familyPart == null ? fullPath : $"{fullPath}#{familyPart}");
        }

        private static object? GetContentFromXElement(CustomDialog dialog, XElement xmlElement)
        {
            var contentAttr = xmlElement.Attribute("Content");
            var contentElement = xmlElement.Element($"{xmlElement.Name}.Content");
            if (contentAttr != null && contentElement != null)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMultipleDefinitions", xmlElement.Name, "Content");

            if (contentAttr != null)
                return GetTranslatedText(contentAttr.Value);

            if (contentElement == null)
                return null;

            var children = contentElement.Elements();
            if (children.Count() > 1)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMultipleChildren", xmlElement.Name, "Content");

            var first = contentElement.FirstNode as XElement;
            if (first == null)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMissingChild", xmlElement.Name, "Content");

            var uiElement = HandleXml<UIElement>(dialog, first);
            return uiElement;
        }

        private static void ApplyEffects_UIElement(CustomDialog dialog, UIElement uiElement, XElement xmlElement)
        {
            var effectElement = xmlElement.Element($"{xmlElement.Name}.Effect");
            if (effectElement == null)
                return;

            var children = effectElement.Elements();
            if (children.Count() > 1)
                throw new CustomThemeException("CustomTheme.Errors.ElementAttributeMultipleChildren", xmlElement.Name, "Effect");

            var child = children.FirstOrDefault();
            if (child == null)
                return;

            Effect effect = HandleXml<Effect>(dialog, child);
            uiElement.Effect = effect;
        }

        private static void ApplyTransformation_UIElement(CustomDialog dialog, string name, DependencyProperty property, UIElement uiElement, XElement xmlElement)
        {
            var transformElement = xmlElement.Element($"{xmlElement.Name}.{name}");

            if (transformElement == null)
                return;

            var tg = new TransformGroup();

            foreach (var child in transformElement.Elements())
            {
                Transform element = HandleXml<Transform>(dialog, child);
                tg.Children.Add(element);
            }

            uiElement.SetValue(property, tg);
        }

        private static void ApplyTransformations_UIElement(CustomDialog dialog, UIElement uiElement, XElement xmlElement)
        {
            ApplyTransformation_UIElement(dialog, "RenderTransform", FrameworkElement.RenderTransformProperty, uiElement, xmlElement);
            ApplyTransformation_UIElement(dialog, "LayoutTransform", FrameworkElement.LayoutTransformProperty, uiElement, xmlElement);
        }
    }
}
