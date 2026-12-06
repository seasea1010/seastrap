namespace Seastrap.Utility
{
    internal static class PathValidator
    {
        public enum ValidationResult
        {
            Ok,
            IllegalCharacter,
            ReservedFileName,
            ReservedDirectoryName
        }

        private static readonly HashSet<string> _reservedNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "CON",
            "PRN",
            "AUX",
            "NUL",
            "CONIN$",
            "CONOUT$",
            "COM0",
            "COM1",
            "COM2",
            "COM3",
            "COM4",
            "COM5",
            "COM6",
            "COM7",
            "COM8",
            "COM9",
            "LPT0",
            "LPT1",
            "LPT2",
            "LPT3",
            "LPT4",
            "LPT5",
            "LPT6",
            "LPT7",
            "LPT8",
            "LPT9"
        };

        private static readonly char[] _directorySeperatorDelimiters = new char[]
        {
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar
        };

        private static readonly char[] _invalidPathChars = GetInvalidPathChars();

        public static char[] GetInvalidPathChars()
        {
            char[] invalids = new char[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };
            char[] otherInvalids = Path.GetInvalidPathChars();

            char[] result = new char[invalids.Length + otherInvalids.Length];
            invalids.CopyTo(result, 0);
            otherInvalids.CopyTo(result, invalids.Length);

            return result;
        }

        // A single path segment is only a plain name when Windows will
        // treat it as exactly that name: "." and ".." are navigation, a
        // trailing dot or space is silently stripped by Windows (so
        // "CON " or "foo." is not the name it looks like), and reserved
        // device names are reserved with any extension, in any case.
        // IsFileNameValid previously accepted "." and "..", which let a
        // custom theme named ".." resolve to the Tide install folder
        // itself, where CreateCustomTheme deletes the target directory
        // recursively before recreating it.
        private static ValidationResult ValidateSegment(string segment, bool isFileName)
        {
            if (String.IsNullOrWhiteSpace(segment))
                return ValidationResult.IllegalCharacter;

            if (segment is "." or "..")
                return ValidationResult.IllegalCharacter;

            if (segment.EndsWith('.') || segment.EndsWith(' '))
                return ValidationResult.IllegalCharacter;

            if (segment.IndexOfAny(_invalidPathChars) != -1)
                return ValidationResult.IllegalCharacter;

            string segmentNoExt = Path.GetFileNameWithoutExtension(segment);

            if (_reservedNames.Contains(segment) || _reservedNames.Contains(segmentNoExt))
                return isFileName ? ValidationResult.ReservedFileName : ValidationResult.ReservedDirectoryName;

            return ValidationResult.Ok;
        }

        public static ValidationResult IsFileNameValid(string fileName)
        {
            if (fileName is null)
                return ValidationResult.IllegalCharacter;

            return ValidateSegment(fileName, isFileName: true);
        }

        /// <summary>
        /// Whether a candidate path resolves to somewhere strictly inside
        /// a parent directory (not the parent itself, not a sibling whose
        /// name merely shares a prefix). Callers about to recursively
        /// delete or move a directory built from an untrusted name must
        /// check this on the normalized full path, as defense in depth
        /// behind name validation: a name like ".." must never be able
        /// to turn a per-theme delete into a delete of the install folder.
        /// </summary>
        public static bool IsContainedUnder(string parentDirectory, string candidatePath)
        {
            if (String.IsNullOrWhiteSpace(parentDirectory) || String.IsNullOrWhiteSpace(candidatePath))
                return false;

            string root = Path.GetFullPath(parentDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            return Path.GetFullPath(candidatePath).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }

        public static ValidationResult IsPathValid(string path)
        {
            if (String.IsNullOrWhiteSpace(path))
                return ValidationResult.IllegalCharacter;

            string? pathRoot = Path.GetPathRoot(path);
            string pathNoRoot = pathRoot != null ? path[pathRoot.Length..] : path;

            string[] pathParts = pathNoRoot.Split(_directorySeperatorDelimiters, StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < pathParts.Length; i++)
            {
                bool isLast = i == pathParts.Length - 1;
                var result = ValidateSegment(pathParts[i], isFileName: isLast);

                if (result != ValidationResult.Ok)
                    return result;
            }

            return ValidationResult.Ok;
        }
    }
}
