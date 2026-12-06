using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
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
    /// The jumbo canvas is always 256px, though, even when the exe only
    /// stores a small icon that Windows upscales into it. Callers that
    /// care about sharpness therefore also check
    /// <see cref="GetGenuineIconResolution"/>, which reads the icon
    /// resources stored in the exe itself.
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

        private static readonly ConcurrentDictionary<string, int> _resolutionCache = new();

        private static readonly ConcurrentDictionary<string, BitmapSource> _storedIconCache = new();

        // The largest stored icon payload, shared by the resolution check
        // and the decode so the (potentially 100 MB+) executable is read
        // from disk once, not once per question.
        private static readonly ConcurrentDictionary<string, (byte[] Payload, int Resolution)> _payloadCache = new();

        private static (byte[]? Payload, int Resolution) GetLargestPayloadCached(string exePath, string key)
        {
            if (_payloadCache.TryGetValue(key, out var cached))
                return cached;

            var (payload, resolution) = ReadLargestIconPayload(exePath);

            // only cache a real payload: a failure (locked or half-written
            // exe during an install) must be retried next time, not pinned
            if (payload is not null && resolution > 0)
            {
                if (_payloadCache.Count > 64)
                    _payloadCache.Clear();

                _payloadCache[key] = (payload, resolution);
            }

            return (payload, resolution);
        }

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

        /// <summary>
        /// The largest icon resolution genuinely stored in the executable,
        /// read from its RT_GROUP_ICON / RT_ICON resources (the PNG IHDR
        /// or DIB header of each stored icon), or 0 when it cannot be
        /// determined. This is the number that decides whether the shell's
        /// 256px jumbo canvas holds real detail or an upscale of a small
        /// icon. Never throws.
        /// </summary>
        public static int GetGenuineIconResolution(string exePath)
        {
            try
            {
                var info = new FileInfo(exePath);

                if (!info.Exists)
                    return 0;

                string key = $"{exePath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";

                if (_resolutionCache.TryGetValue(key, out int cached))
                    return cached;

                int resolution = GetLargestPayloadCached(exePath, key).Resolution;

                // 0 means "could not determine" (locked/half-written exe);
                // caching it pinned the bundled fallback art until the exe
                // changed size or timestamp
                if (resolution > 0)
                    _resolutionCache[key] = resolution;

                return resolution;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to read the stored icon resolution of {exePath}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return 0;
            }
        }

        /// <summary>
        /// Decodes the largest icon genuinely stored in the executable,
        /// straight from its RT_ICON payload. This bypasses the shell
        /// image list, whose 256px jumbo canvas can contain an upscale of
        /// a much smaller cached icon even when the exe stores a large
        /// one (the Player poster's blur). Returns null when the stored
        /// icon cannot be decoded. Never throws.
        /// </summary>
        public static BitmapSource? GetLargestStoredIcon(string exePath)
        {
            try
            {
                var info = new FileInfo(exePath);

                if (!info.Exists)
                    return null;

                string key = $"{exePath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";

                if (_storedIconCache.TryGetValue(key, out var cached))
                    return cached;

                var (payload, _) = GetLargestPayloadCached(exePath, key);

                if (payload is null)
                    return null;

                var decoded = DecodeIconPayload(payload);

                if (decoded is not null)
                    _storedIconCache[key] = decoded;

                return decoded;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to decode the stored icon of {exePath}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static BitmapSource? DecodeIconPayload(byte[] payload)
        {
            // PNG-compressed icon (the usual 256px form)
            if (payload.Length >= 8
                && payload[0] == 0x89 && payload[1] == (byte)'P'
                && payload[2] == (byte)'N' && payload[3] == (byte)'G')
            {
                using var stream = new MemoryStream(payload);
                var image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = stream;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }

            // DIB icon: BITMAPINFOHEADER, bottom-up colour rows, then a
            // 1bpp transparency mask
            if (payload.Length < 40)
                return null;

            int headerSize = BitConverter.ToInt32(payload, 0);

            if (headerSize < 40 || headerSize > payload.Length)
                return null;

            int width = BitConverter.ToInt32(payload, 4);
            int height = BitConverter.ToInt32(payload, 8) / 2;
            int bitCount = BitConverter.ToInt16(payload, 14);
            int colorsUsed = BitConverter.ToInt32(payload, 32);

            if (width <= 0 || height <= 0 || width > 1024 || height > 1024)
                return null;

            if (bitCount != 32 && bitCount != 24 && bitCount != 8)
                return null;

            // colorsUsed comes from the file: an absurd value must not
            // overflow the offset arithmetic below into a small/negative
            // pixel offset that then reads out of bounds
            if (bitCount <= 8 && (colorsUsed < 0 || colorsUsed > 256))
                return null;

            int paletteEntries = bitCount <= 8
                ? (colorsUsed > 0 ? colorsUsed : 1 << bitCount)
                : 0;

            int pixelOffset = headerSize + paletteEntries * 4;
            int rowStride = ((width * bitCount + 31) / 32) * 4;
            int maskOffset = pixelOffset + rowStride * height;
            int maskStride = ((width + 31) / 32) * 4;

            if (pixelOffset < 0 || pixelOffset > payload.Length || maskOffset < pixelOffset || maskOffset > payload.Length)
                return null;

            var pixels = new byte[width * height * 4];
            bool anyAlpha = false;

            // 32bpp icons with a real alpha channel ignore the mask;
            // older icons carry transparency only in the mask
            bool hasAlphaChannel = false;

            if (bitCount == 32)
            {
                for (int y = 0; y < height && !hasAlphaChannel; y++)
                {
                    int row = pixelOffset + y * rowStride;

                    for (int x = 0; x < width; x++)
                    {
                        if (payload[row + x * 4 + 3] != 0)
                        {
                            hasAlphaChannel = true;
                            break;
                        }
                    }
                }
            }

            for (int y = 0; y < height; y++)
            {
                int sourceRow = pixelOffset + (height - 1 - y) * rowStride;
                int maskRow = maskOffset + (height - 1 - y) * maskStride;

                for (int x = 0; x < width; x++)
                {
                    int destination = (y * width + x) * 4;
                    byte blue, green, red, alpha;

                    if (bitCount == 32)
                    {
                        int source = sourceRow + x * 4;
                        blue = payload[source];
                        green = payload[source + 1];
                        red = payload[source + 2];
                        alpha = payload[source + 3];
                    }
                    else if (bitCount == 24)
                    {
                        int source = sourceRow + x * 3;
                        blue = payload[source];
                        green = payload[source + 1];
                        red = payload[source + 2];
                        alpha = 255;
                    }
                    else
                    {
                        int paletteIndex = payload[sourceRow + x];
                        int palette = headerSize + paletteIndex * 4;

                        if (palette + 4 > payload.Length)
                            return null;

                        blue = payload[palette];
                        green = payload[palette + 1];
                        red = payload[palette + 2];
                        alpha = 255;
                    }

                    if (!hasAlphaChannel)
                    {
                        int maskByte = maskRow + x / 8;
                        bool masked = maskByte < payload.Length
                            && (payload[maskByte] & (0x80 >> (x % 8))) != 0;
                        alpha = masked ? (byte)0 : (byte)255;
                    }

                    if (alpha != 0)
                        anyAlpha = true;

                    pixels[destination] = blue;
                    pixels[destination + 1] = green;
                    pixels[destination + 2] = red;
                    pixels[destination + 3] = alpha;
                }
            }

            if (!anyAlpha)
            {
                // a fully transparent result means the mask/alpha reading
                // was wrong for this payload; let the caller fall back
                return null;
            }

            var bitmap = BitmapSource.Create(
                width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        private static (byte[]? Payload, int Resolution) ReadLargestIconPayload(string exePath)
        {
            byte[] data = File.ReadAllBytes(exePath);

            // DOS header -> PE header
            if (data.Length < 0x40 || data[0] != (byte)'M' || data[1] != (byte)'Z')
                return (null, 0);

            int peOffset = BitConverter.ToInt32(data, 0x3C);

            if (peOffset < 0 || peOffset + 24 > data.Length
                || data[peOffset] != (byte)'P' || data[peOffset + 1] != (byte)'E')
                return (null, 0);

            int sectionCount = BitConverter.ToUInt16(data, peOffset + 6);
            int optionalHeaderSize = BitConverter.ToUInt16(data, peOffset + 20);
            int optionalHeader = peOffset + 24;

            if (optionalHeader + optionalHeaderSize > data.Length || optionalHeaderSize < 2)
                return (null, 0);

            ushort magic = BitConverter.ToUInt16(data, optionalHeader);
            int dataDirectoryOffset = magic switch
            {
                0x10B => optionalHeader + 96,   // PE32
                0x20B => optionalHeader + 112,  // PE32+
                _ => -1
            };

            if (dataDirectoryOffset < 0)
                return (null, 0);

            // resource directory is data directory entry 2
            int resourceEntry = dataDirectoryOffset + 2 * 8;

            if (resourceEntry + 8 > optionalHeader + optionalHeaderSize)
                return (null, 0);

            uint resourceRva = BitConverter.ToUInt32(data, resourceEntry);
            uint resourceSize = BitConverter.ToUInt32(data, resourceEntry + 4);

            if (resourceRva == 0 || resourceSize == 0)
                return (null, 0);

            // section table, for RVA -> file offset mapping
            var sections = new List<(uint VirtualAddress, uint VirtualSize, uint RawPointer, uint RawSize)>();
            int sectionTable = optionalHeader + optionalHeaderSize;

            for (int i = 0; i < sectionCount; i++)
            {
                int section = sectionTable + i * 40;

                if (section + 40 > data.Length)
                    break;

                sections.Add((
                    BitConverter.ToUInt32(data, section + 12),
                    BitConverter.ToUInt32(data, section + 8),
                    BitConverter.ToUInt32(data, section + 20),
                    BitConverter.ToUInt32(data, section + 16)));
            }

            int RvaToOffset(uint rva)
            {
                foreach (var section in sections)
                {
                    uint span = Math.Max(section.VirtualSize, section.RawSize);

                    if (rva >= section.VirtualAddress && rva < section.VirtualAddress + span)
                    {
                        long offset = (long)section.RawPointer + (rva - section.VirtualAddress);
                        return offset >= 0 && offset < data.Length ? (int)offset : -1;
                    }
                }

                return -1;
            }

            int resourceOffset = RvaToOffset(resourceRva);

            if (resourceOffset < 0)
                return (null, 0);

            // resource tree: type -> name/id -> language -> data entry.
            // Collect the stored RT_ICON payloads by icon id, and the
            // RT_GROUP_ICON directories that reference them.
            var iconPayloads = new Dictionary<int, (int Offset, int Size)>();
            var groupPayloads = new List<(int Offset, int Size)>();

            void WalkDirectory(int directoryOffset, int depth, int typeId, int nameId)
            {
                if (directoryOffset < 0 || directoryOffset + 16 > data.Length || depth > 3)
                    return;

                int namedEntries = BitConverter.ToUInt16(data, directoryOffset + 12);
                int idEntries = BitConverter.ToUInt16(data, directoryOffset + 14);
                int entryCount = namedEntries + idEntries;

                for (int i = 0; i < entryCount; i++)
                {
                    int entry = directoryOffset + 16 + i * 8;

                    if (entry + 8 > data.Length)
                        return;

                    uint name = BitConverter.ToUInt32(data, entry);
                    uint target = BitConverter.ToUInt32(data, entry + 4);
                    int id = (name & 0x80000000) != 0 ? -1 : (int)name;

                    if ((target & 0x80000000) != 0)
                    {
                        int subDirectory = resourceOffset + (int)(target & 0x7FFFFFFF);

                        if (depth == 0)
                            WalkDirectory(subDirectory, depth + 1, id, -1);
                        else if (depth == 1)
                            WalkDirectory(subDirectory, depth + 1, typeId, id);
                        else
                            WalkDirectory(subDirectory, depth + 1, typeId, nameId);
                    }
                    else
                    {
                        int dataEntry = resourceOffset + (int)target;

                        if (dataEntry + 16 > data.Length)
                            continue;

                        uint payloadRva = BitConverter.ToUInt32(data, dataEntry);
                        uint payloadSize = BitConverter.ToUInt32(data, dataEntry + 4);
                        int payloadOffset = RvaToOffset(payloadRva);

                        if (payloadOffset < 0 || payloadSize == 0)
                            continue;

                        int size = (int)Math.Min(payloadSize, (uint)(data.Length - payloadOffset));

                        if (typeId == 3 && nameId >= 0) // RT_ICON
                            iconPayloads[nameId] = (payloadOffset, size);
                        else if (typeId == 14) // RT_GROUP_ICON
                            groupPayloads.Add((payloadOffset, size));
                    }
                }
            }

            WalkDirectory(resourceOffset, 0, -1, -1);

            int largest = 0;
            (int Offset, int Size)? largestPayload = null;

            // the group directory lists each stored icon; measure the
            // payload it points at, not the group's own size bytes, so an
            // upscaled canvas can never masquerade as stored detail
            foreach (var (groupOffset, groupSize) in groupPayloads)
            {
                if (groupSize < 6)
                    continue;

                int count = BitConverter.ToUInt16(data, groupOffset + 4);

                for (int i = 0; i < count; i++)
                {
                    int entry = groupOffset + 6 + i * 14;

                    if (entry + 14 > groupOffset + groupSize)
                        break;

                    int iconId = BitConverter.ToUInt16(data, entry + 12);

                    if (iconPayloads.TryGetValue(iconId, out var payload))
                    {
                        int measured = MeasureIconPayload(data, payload.Offset, payload.Size);

                        if (measured > largest)
                        {
                            largest = measured;
                            largestPayload = payload;
                        }
                    }
                }
            }

            // no usable group directory: fall back to measuring every
            // stored icon payload directly
            if (largest == 0)
            {
                foreach (var payload in iconPayloads.Values)
                {
                    int measured = MeasureIconPayload(data, payload.Offset, payload.Size);

                    if (measured > largest)
                    {
                        largest = measured;
                        largestPayload = payload;
                    }
                }
            }

            if (largestPayload is null)
                return (null, largest);

            var bytes = new byte[largestPayload.Value.Size];
            Array.Copy(data, largestPayload.Value.Offset, bytes, 0, bytes.Length);
            return (bytes, largest);
        }

        /// <summary>
        /// The stored pixel size of one icon payload: PNG icons carry it
        /// in the IHDR chunk, DIB icons in the BITMAPINFOHEADER (whose
        /// height counts both the image and the mask, hence the halving).
        /// Returns the smaller side, 0 when unrecognised.
        /// </summary>
        private static int MeasureIconPayload(byte[] data, int offset, int size)
        {
            if (size >= 24
                && data[offset] == 0x89 && data[offset + 1] == (byte)'P'
                && data[offset + 2] == (byte)'N' && data[offset + 3] == (byte)'G')
            {
                int width = (data[offset + 16] << 24) | (data[offset + 17] << 16) | (data[offset + 18] << 8) | data[offset + 19];
                int height = (data[offset + 20] << 24) | (data[offset + 21] << 16) | (data[offset + 22] << 8) | data[offset + 23];

                return width > 0 && height > 0 ? Math.Min(width, height) : 0;
            }

            if (size >= 16)
            {
                int headerSize = BitConverter.ToInt32(data, offset);

                if (headerSize >= 40)
                {
                    int width = BitConverter.ToInt32(data, offset + 4);
                    int height = BitConverter.ToInt32(data, offset + 8) / 2;

                    return width > 0 && height > 0 ? Math.Min(width, height) : 0;
                }
            }

            return 0;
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
