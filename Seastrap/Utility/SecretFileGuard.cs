using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Seastrap.Utility
{
    /// <summary>
    /// Filesystem hardening for files that hold credential material
    /// (Accounts.json with vault-protected cookies, Settings.json with
    /// vault-protected API keys/password, ExtraReputationKeys.json).
    ///
    /// The vault encryption is the primary defence; this is the second
    /// layer for installs whose data folder is not already private to
    /// the user (a custom install location outside the user profile, a
    /// portable copy in a shared folder): the file's DACL is replaced
    /// with a protected (non-inheriting) one granting full control to
    /// the current user and SYSTEM only, so other local users cannot
    /// even read the encrypted blobs to attack them offline.
    ///
    /// Implemented with advapi32 P/Invoke + an SDDL string instead of
    /// System.IO.FileSystem.AccessControl so no extra package is
    /// needed. Best effort by design: on a filesystem without ACLs
    /// (FAT32 portable media) the call fails, is logged, and the save
    /// proceeds — refusing to save accounts at all on such media
    /// would be worse than relying on the vault encryption alone.
    /// </summary>
    internal static class SecretFileGuard
    {
        private const int SeFileObject = 1; // SE_FILE_OBJECT
        private const uint DaclSecurityInformation = 0x00000004;
        private const uint ProtectedDaclSecurityInformation = 0x80000000;
        private const uint SddlRevision1 = 1;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(
            string stringSecurityDescriptor, uint stringSDRevision,
            out IntPtr securityDescriptor, out uint securityDescriptorSize);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSecurityDescriptorDacl(
            IntPtr securityDescriptor, out bool daclPresent,
            out IntPtr dacl, out bool daclDefaulted);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint SetNamedSecurityInfo(
            string objectName, int objectType, uint securityInfo,
            IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        /// <summary>
        /// True when the path exists and is a symlink/junction/other
        /// reparse point. A secret file reached through a link could
        /// silently redirect credential blobs into a synced/shared
        /// folder (or over another file), so callers refuse to load
        /// or save through one instead of following it.
        /// </summary>
        public static bool IsReparsePoint(string path)
        {
            try
            {
                return File.Exists(path)
                    && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // cannot tell: treat as unsafe for a secret file
                return true;
            }
        }

        /// <summary>
        /// Restrict an existing file to the current user (+ SYSTEM).
        /// Returns false (and logs) when the ACL could not be applied;
        /// never throws.
        /// </summary>
        public static bool TryRestrictToCurrentUser(string path, string logIdent)
        {
            IntPtr descriptor = IntPtr.Zero;

            try
            {
                string? sid = WindowsIdentity.GetCurrent().User?.Value;

                if (String.IsNullOrEmpty(sid) || !File.Exists(path))
                    return false;

                // D:P = protected DACL (no inheritance from the folder,
                // which may be shared); FA = full control for the
                // current user and SYSTEM (AV/backup running as SYSTEM
                // keeps working; administrators can take ownership
                // regardless, so excluding them costs nothing)
                string sddl = $"D:P(A;;FA;;;{sid})(A;;FA;;;SY)";

                if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                        sddl, SddlRevision1, out descriptor, out _))
                {
                    App.Logger.WriteLine(logIdent,
                        $"Could not build a restrictive ACL for a secret-bearing file (Win32 error {Marshal.GetLastWin32Error()}); relying on vault encryption only");
                    return false;
                }

                if (!GetSecurityDescriptorDacl(descriptor, out bool present, out IntPtr dacl, out _)
                    || !present || dacl == IntPtr.Zero)
                {
                    App.Logger.WriteLine(logIdent,
                        "Could not read back the restrictive ACL for a secret-bearing file; relying on vault encryption only");
                    return false;
                }

                uint result = SetNamedSecurityInfo(path, SeFileObject,
                    DaclSecurityInformation | ProtectedDaclSecurityInformation,
                    IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero);

                if (result != 0)
                {
                    // e.g. ERROR_NOT_SUPPORTED on FAT32 portable media
                    App.Logger.WriteLine(logIdent,
                        $"Could not restrict a secret-bearing file to the current user (Win32 error {result}); relying on vault encryption only");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(logIdent, "Restricting a secret-bearing file to the current user failed; relying on vault encryption only");
                App.Logger.WriteException(logIdent, ex);
                return false;
            }
            finally
            {
                if (descriptor != IntPtr.Zero)
                    LocalFree(descriptor);
            }
        }
    }
}
