using System.Windows.Markup;

namespace Seastrap.Models.Entities
{
    public class ModPresetFileData
    {
        public string FilePath { get; private set; }

        public string FullFilePath => Path.Combine(Paths.Modifications, FilePath);

        public FileStream FileStream => File.OpenRead(FullFilePath);

        public string ResourceIdentifier { get; private set; }

        public Stream ResourceStream => Resource.GetStream(ResourceIdentifier);

        public byte[] ResourceHash { get; private set; }

        public ModPresetFileData(string contentPath, string resource)
        {
            FilePath = contentPath;
            ResourceIdentifier = resource;

            using var stream = ResourceStream;
            // a fresh MD5 per call: HashAlgorithm instances are not
            // thread-safe, and the old shared App.MD5Provider could be
            // used from several setting tasks at once
            ResourceHash = MD5Hash.BytesFromStream(stream);
        }

        public bool HashMatches()
        {
            if (!File.Exists(FullFilePath))
                return false;

            using var fileStream = FileStream;
            var fileHash = MD5Hash.BytesFromStream(fileStream);

            return fileHash.SequenceEqual(ResourceHash);
        }
    }
}
