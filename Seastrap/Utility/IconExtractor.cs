using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Seastrap.Utility
{
    /// <summary>
    /// Extracts the largest icon Windows has for an executable - the 256px
    /// "jumbo" shell icon - as a frozen WPF <see cref="BitmapSource"/>.
    ///
    /// The small 32px icon returned by SHGetFileInfo / ExtractAssociatedIcon
    /// is not used: it turns into a blurry smear at poster sizes. The jumbo
    /// image list (SHGetImageList with SHIL_JUMBO) is the standard way to get
    /// the real 256px icon resource out of an exe.
    ///
    /// Results are cached per exe path + file size + last-write time, so a
    /// client update (a new version folder, or a changed exe) is picked up
    /// automatically while repeated page loads stay free.
    /// </summary>
    public static class IconExtractor
    {
        private const string LOG_IDENT = "IconExtractor";

        private const int SHIL_JUMBO = 0x4;
        private const int ILD_TRANSPARENT = 0x1;

        private const uint SHGFI_SYSICONINDEX = 0x000004000;
        private const uint SHGFI_ICON = 0x000000100;
        private const uint SHGFI_LARGEICON = 0x000000000;

        // Only successful extractions are cached (ConcurrentDictionary cannot
        // hold null values); a failed extraction is simply retried next time.
        private static readonly ConcurrentDictionary<string, BitmapSource> _cache = new();

        /// <summary>
        /// Gets the jumbo (256px) icon for the given executable, or null if
        /// Windows cannot provide one. Never throws.
        /// </summary>
        public static BitmapSource? GetJumboIcon(string exePath)
        {
            try
            {
                var info = new FileInfo(exePath);

                if (!info.Exists)
                    return null;

                string key = $"{exePath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";

                if (_cache.TryGetValue(key, out var cached))
                    return cached;

                var extracted = Extract(exePath);

                if (extracted is not null)
                    _cache[key] = extracted;

                return extracted;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to get the icon for {exePath}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static BitmapSource? Extract(string exePath)
        {
            var shfi = new SHFILEINFO();
            IntPtr result = SHGetFileInfo(exePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_SYSICONINDEX);

            if (result == IntPtr.Zero)
                return ExtractLargeIcon(exePath);

            Guid iidImageList = new("46EB5926-582E-4017-9FDF-E8998DAA0950");
            IImageList? imageList = null;

            try
            {
                int hr = SHGetImageList(SHIL_JUMBO, ref iidImageList, ref imageList);

                if (hr != 0 || imageList is null)
                    return ExtractLargeIcon(exePath);

                IntPtr hIcon = IntPtr.Zero;

                try
                {
                    hr = imageList.GetIcon(shfi.iIcon, ILD_TRANSPARENT, ref hIcon);

                    if (hr != 0 || hIcon == IntPtr.Zero)
                        return ExtractLargeIcon(exePath);

                    var source = Imaging.CreateBitmapSourceFromHIcon(hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    source.Freeze();
                    return source;
                }
                finally
                {
                    if (hIcon != IntPtr.Zero)
                        DestroyIcon(hIcon);
                }
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Jumbo icon extraction failed for {exePath}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return ExtractLargeIcon(exePath);
            }
            finally
            {
                if (imageList is not null)
                    Marshal.ReleaseComObject(imageList);
            }
        }

        /// <summary>
        /// Last-resort fallback: the classic 32px large icon. Blurry at poster
        /// size, but better than no icon at all.
        /// </summary>
        private static BitmapSource? ExtractLargeIcon(string exePath)
        {
            var shfi = new SHFILEINFO();
            IntPtr result = SHGetFileInfo(exePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON);

            if (result == IntPtr.Zero || shfi.hIcon == IntPtr.Zero)
                return null;

            try
            {
                var source = Imaging.CreateBitmapSourceFromHIcon(shfi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Large icon extraction failed for {exePath}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
            finally
            {
                DestroyIcon(shfi.hIcon);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        // The IImageList vtable, declared in order up to GetIcon (the only
        // method called). Slots after GetIcon are never used.
        [ComImport]
        [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IImageList
        {
            [PreserveSig]
            int Initialize(int cx, int cy, int flags, int cInitial, int cGrow);

            [PreserveSig]
            int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);

            [PreserveSig]
            int ReplaceIcon(int i, IntPtr hicon, ref int pi);

            [PreserveSig]
            int SetOverlayImage(int iImage, int iOverlay);

            [PreserveSig]
            int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);

            [PreserveSig]
            int AddMasked(IntPtr hbmImage, uint crMask, ref int pi);

            [PreserveSig]
            int Draw(IntPtr pimldp);

            [PreserveSig]
            int Remove(int i);

            [PreserveSig]
            int GetIcon(int i, int flags, ref IntPtr picon);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbSizeFileInfo, uint uFlags);

        [DllImport("shell32.dll", PreserveSig = true)]
        private static extern int SHGetImageList(int iImageList, ref Guid riid, ref IImageList ppv);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);
    }
}
