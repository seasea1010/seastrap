using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Seastrap.Utility
{
    /// <summary>
    /// Renders a flat 1200x630 profile card PNG (for sharing) and saves
    /// the avatar render as a transparent PNG. The avatar thumbnail
    /// Roblox serves already has a transparent background; encoding it
    /// as PNG preserves that alpha instead of flattening it.
    /// </summary>
    internal static class ProfileCardRenderer
    {
        /// <summary>Profile text is other people's input: cap it
        /// and strip control/bidi characters before it is laid
        /// out, so a crafted description cannot hang the renderer
        /// or spoof the card.</summary>
        private static string CleanText(string? value, int maxLength)
        {
            string clean = new string((value ?? String.Empty)
                .Where(c => !Char.IsControl(c)
                    && c is not ('\u200B' or '\u200E' or '\u200F' or '\u2060' or '\uFEFF')
                    && !(c is >= '\u202A' and <= '\u202E')
                    && !(c is >= '\u2066' and <= '\u2069'))
                .ToArray()).Trim();
            return clean.Length <= maxLength ? clean : clean[..maxLength];
        }

        public static void SaveTransparentPng(ImageSource image, string outputPath)
        {
            if (image is not BitmapSource bitmap)
                throw new InvalidOperationException("Avatar image is not a bitmap.");

            if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0
                || bitmap.PixelWidth > 8192 || bitmap.PixelHeight > 8192
                || (long)bitmap.PixelWidth * bitmap.PixelHeight > 32L * 1024 * 1024)
                throw new InvalidOperationException("Avatar image dimensions are not usable.");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(stream);
        }

        public static void SaveProfileCardPng(
            RobloxProfileData profile, ImageSource? avatarImage, string outputPath)
        {
            const int width = 1200;
            const int height = 630;
            var background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1E, 0x24));
            var panel = new SolidColorBrush(Color.FromRgb(0x26, 0x2A, 0x33));
            var accent = new SolidColorBrush(Color.FromRgb(0x2E, 0x9C, 0xC7));
            var primary = Brushes.White;
            var secondary = new SolidColorBrush(Color.FromRgb(0xB8, 0xBE, 0xC9));
            var typeface = new Typeface(new FontFamily("Segoe UI"),
                FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var boldTypeface = new Typeface(new FontFamily("Segoe UI"),
                FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

            FormattedText Text(string text, double size, Brush brush, bool bold, double maxWidth)
                => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    bold ? boldTypeface : typeface, size, brush, 1.0)
                {
                    MaxTextWidth = maxWidth,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis
                };

            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(background, null, new Rect(0, 0, width, height));
                context.DrawRectangle(accent, null, new Rect(0, 0, width, 8));

                // avatar panel on the right
                var avatarRect = new Rect(width - 470, 65, 400, 500);
                context.DrawRoundedRectangle(panel, null, avatarRect, 16, 16);
                if (avatarImage is not null
                    && avatarImage.Width > 0 && avatarImage.Height > 0
                    && !Double.IsNaN(avatarImage.Width) && !Double.IsNaN(avatarImage.Height)
                    && !Double.IsInfinity(avatarImage.Width) && !Double.IsInfinity(avatarImage.Height))
                {
                    double scale = Math.Min(avatarRect.Width / avatarImage.Width,
                        avatarRect.Height / avatarImage.Height);
                    double w = avatarImage.Width * scale;
                    double h = avatarImage.Height * scale;
                    context.DrawImage(avatarImage, new Rect(
                        avatarRect.X + (avatarRect.Width - w) / 2,
                        avatarRect.Y + (avatarRect.Height - h) / 2, w, h));
                }

                double x = 70;
                double textWidth = width - 470 - x - 50;
                double y = 80;

                string displayName = CleanText(
                    String.IsNullOrWhiteSpace(profile.DisplayName)
                        ? profile.Username : profile.DisplayName, 100);
                var nameText = Text(displayName, 56, primary, true, textWidth);
                context.DrawText(nameText, new Point(x, y));
                y += nameText.Height + 6;

                var usernameText = Text("@" + CleanText(profile.Username, 100), 30, secondary, false, textWidth);
                context.DrawText(usernameText, new Point(x, y));
                y += usernameText.Height + 28;

                if (!String.IsNullOrWhiteSpace(profile.Description))
                {
                    var description = new FormattedText(CleanText(profile.Description, 500),
                        CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        typeface, 24, secondary, 1.0)
                    {
                        MaxTextWidth = textWidth,
                        MaxTextHeight = 110,
                        Trimming = TextTrimming.CharacterEllipsis
                    };
                    context.DrawText(description, new Point(x, y));
                    y += Math.Min(description.Height, 110) + 28;
                }

                string Count(long? value) => value?.ToString("N0", CultureInfo.CurrentCulture)
                    ?? Strings.Common_NotAvailable;
                var stats = new[]
                {
                    (Strings.Menu_Profile_FriendsCount, Count(profile.FriendsCount)),
                    (Strings.Menu_Profile_FollowersCount, Count(profile.FollowersCount)),
                    (Strings.Menu_Profile_FollowingCount, Count(profile.FollowingCount)),
                    (Strings.Menu_Profile_GroupsCount, profile.Groups.Count.ToString("N0", CultureInfo.CurrentCulture)),
                    (Strings.Menu_Profile_BadgesCount, profile.Badges.Count.ToString("N0", CultureInfo.CurrentCulture))
                };

                foreach (var (label, value) in stats)
                {
                    if (y > height - 110)
                        break;
                    var labelText = Text(label, 22, secondary, false, textWidth - 180);
                    var valueText = Text(value, 26, primary, true, 170);
                    context.DrawText(labelText, new Point(x, y));
                    context.DrawText(valueText, new Point(x + textWidth - valueText.Width, y - 3));
                    y += 42;
                }

                if (profile.CreatedDate is not null)
                {
                    var created = Text(
                        String.Format(Strings.Menu_Profile_CardCreated,
                            profile.CreatedDate.Value.ToLocalTime()
                                .ToString("yyyy/MM/dd", CultureInfo.CurrentCulture)),
                        22, secondary, false, textWidth);
                    context.DrawText(created, new Point(x, height - 70));
                }
            }

            var rendered = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rendered.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rendered));
            using var stream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(stream);
        }
    }
}
