using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Seastrap.Utility
{
    internal static class Filesystem
    {
        /// <summary>
        /// Free space on the volume holding <paramref name="path"/>,
        /// or long.MaxValue when it cannot be determined (UNC share,
        /// unready drive): callers compare against a requirement, so
        /// "unknown" must not read as "no space" and block a deploy
        /// that would have fitted -- a real disk-full still surfaces
        /// as a write failure with the previous version kept.
        /// </summary>
        internal static long GetFreeDiskSpace(string path)
        {
            try
            {
                string fullPath = Path.GetFullPath(path);
                string? root = Path.GetPathRoot(fullPath);

                if (String.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
                    return long.MaxValue;

                var drive = new DriveInfo(root);

                return drive.IsReady ? drive.AvailableFreeSpace : long.MaxValue;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine("Filesystem::GetFreeDiskSpace", $"Could not determine free space for {path}");
                App.Logger.WriteException("Filesystem::GetFreeDiskSpace", ex);
                return long.MaxValue;
            }
        }

        internal static void AssertReadOnly(string filePath)
        {
            var fileInfo = new FileInfo(filePath);

            if (!fileInfo.Exists || !fileInfo.IsReadOnly)
                return;

            fileInfo.IsReadOnly = false;
            App.Logger.WriteLine("Filesystem::AssertReadOnly", $"The following file was set as read-only: {filePath}");
        }

        internal static void AssertReadOnlyDirectory(string directoryPath)
        {
            var directory = new DirectoryInfo(directoryPath) { Attributes = FileAttributes.Normal };

            foreach (var info in directory.GetFileSystemInfos("*", SearchOption.AllDirectories))
                info.Attributes = FileAttributes.Normal;

            App.Logger.WriteLine("Filesystem::AssertReadOnlyDirectory", $"The following directory was set as read-only: {directoryPath}");
        }
    }
}
