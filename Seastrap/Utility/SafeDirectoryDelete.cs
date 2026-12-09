namespace Seastrap.Utility
{
    /// <summary>
    /// Recursive directory deletion that never follows a
    /// junction/symlink: the link itself is removed, its target
    /// is never touched. A plain Directory.Delete(path, true)
    /// can recurse through a link planted inside the tree and
    /// delete files outside the folder the caller meant to
    /// remove, so every cleanup/delete path over a folder whose
    /// contents are not fully Tide-controlled goes through here.
    /// </summary>
    internal static class SafeDirectoryDelete
    {
        public static void DeleteRecursive(string path)
        {
            if (!Directory.Exists(path))
                return;

            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(path, false);
                return;
            }

            // Remove nested links first, walking manually so the
            // walk itself never descends through one.
            var pending = new Stack<string>();
            pending.Push(path);

            while (pending.Count > 0)
            {
                string current = pending.Pop();

                foreach (string sub in Directory.EnumerateDirectories(current).ToList())
                {
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                            Directory.Delete(sub, false);
                        else
                            pending.Push(sub);
                    }
                    catch (Exception)
                    {
                        // the recursive delete below reports any real failure
                    }
                }
            }

            Directory.Delete(path, true);
        }
    }
}
