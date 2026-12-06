using System.Reflection;

namespace Seastrap
{
    static class Resource
    {
        static readonly Assembly assembly = Assembly.GetExecutingAssembly();
        static readonly string[] resourceNames = assembly.GetManifestResourceNames();

        public static Stream GetStream(string name)
        {
            // match on a dot boundary: a bare EndsWith could pick a
            // different resource whose name merely ends with the same
            // suffix, and Single() then throws on the ambiguity
            string path = resourceNames.Single(str => str == name || str.EndsWith("." + name, StringComparison.Ordinal));
            return assembly.GetManifestResourceStream(path)!;
        }

        public static byte[] GetBytes(string name)
        {
            using var stream = GetStream(name);
            using var memoryStream = new MemoryStream();
            stream.CopyTo(memoryStream);
            return memoryStream.ToArray();
        }

        public static string GetStringSync(string name)
        {
            return Encoding.UTF8.GetString(GetBytes(name));
        }

        public static async Task<byte[]> Get(string name)
        {
            using var stream = GetStream(name);
            using var memoryStream = new MemoryStream();
            
            await stream.CopyToAsync(memoryStream);
            return memoryStream.ToArray();
        }

        public static async Task<string> GetString(string name)
        {
            return Encoding.UTF8.GetString(await Get(name));
        }
    }
}
