using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace Seastrap.Utility
{
    /// <summary>
    /// Loads a user's interactive 3D avatar model from Roblox's public
    /// avatar-3d thumbnail endpoint and turns the OBJ/MTL/texture bundle
    /// into a frozen WPF <see cref="Model3DGroup"/> that the profile page
    /// can rotate and zoom.
    ///
    /// This uses WPF's built-in Viewport3D renderer, so no extra 3D
    /// library is bundled into the exe. The endpoint is public: no
    /// account cookie is ever sent. Downloads are restricted to Roblox
    /// CDN hosts, size-capped, and the parsed geometry is vertex/face
    /// capped. Every failure returns null so the UI can keep showing
    /// the flat 2D avatar image instead.
    /// </summary>
    internal static class RobloxAvatar3DLoader
    {
        private const string LOG_IDENT = "RobloxAvatar3DLoader";

        private static readonly TimeSpan DiskCacheLifetime = TimeSpan.FromHours(6);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

        private const int MaxDescriptorBytes = 1 * 1024 * 1024;
        private const int MaxObjBytes = 32 * 1024 * 1024;
        private const int MaxMtlBytes = 2 * 1024 * 1024;
        private const int MaxTextureBytes = 10 * 1024 * 1024;
        private const int MaxTextures = 64;
        private const int MaxPositions = 1_000_000;
        private const int MaxFaces = 1_000_000;

        private static readonly object MemoryCacheLock = new();
        private static readonly Dictionary<long, Task<Model3DGroup?>> MemoryCache = new();

        private sealed record TextureData(string Reference, byte[]? Bytes);

        private sealed record Avatar3DBundle(string ObjText, string MtlText, List<TextureData> Textures);

        private sealed class DiskManifest
        {
            public long SavedAtUnix { get; set; }
            public List<string> TextureReferences { get; set; } = new();
        }

        public static async Task<Model3DGroup?> GetAvatarModelAsync(long userId, bool forceRefresh = false)
        {
            if (userId <= 0)
                return null;

            Task<Model3DGroup?> task;

            lock (MemoryCacheLock)
            {
                if (MemoryCache.TryGetValue(userId, out var existing)
                    && (!forceRefresh || !existing.IsCompleted))
                {
                    task = existing;
                }
                else
                {
                    task = LoadAvatarModelAsync(userId, forceRefresh);
                    MemoryCache[userId] = task;
                }
            }

            try
            {
                Model3DGroup? model = await task;

                // do not pin a failure for the whole session
                if (model is null)
                {
                    lock (MemoryCacheLock)
                    {
                        if (MemoryCache.TryGetValue(userId, out var current) && current == task)
                            MemoryCache.Remove(userId);
                    }
                }
                else
                {
                    // each model holds decoded textures; cap how many
                    // users' models stay resident for the session
                    lock (MemoryCacheLock)
                    {
                        foreach (long cachedId in MemoryCache.Keys.ToList())
                        {
                            if (MemoryCache.Count <= 8)
                                break;

                            if (cachedId != userId && MemoryCache[cachedId].IsCompleted)
                                MemoryCache.Remove(cachedId);
                        }
                    }
                }

                return model;
            }
            catch (Exception ex)
            {
                lock (MemoryCacheLock)
                {
                    if (MemoryCache.TryGetValue(userId, out var current) && current == task)
                        MemoryCache.Remove(userId);
                }

                App.Logger.WriteLine(LOG_IDENT, $"Failed to load the 3D avatar for user {userId}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static async Task<Model3DGroup?> LoadAvatarModelAsync(long userId, bool forceRefresh)
        {
            try
            {
                if (!forceRefresh)
                {
                    Avatar3DBundle? cached = TryLoadFromDisk(userId);

                    if (cached is not null)
                    {
                        Model3DGroup? cachedModel = BuildModel(cached);

                        if (cachedModel is not null)
                            return cachedModel;

                        App.Logger.WriteLine(LOG_IDENT, $"Cached 3D avatar for user {userId} could not be built; refetching");
                    }
                }

                Avatar3DBundle? bundle = await DownloadBundleAsync(userId);

                if (bundle is null)
                    return null;

                Model3DGroup? model = BuildModel(bundle);

                if (model is not null)
                    SaveToDisk(userId, bundle);

                return model;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to load the 3D avatar for user {userId}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static async Task<Avatar3DBundle?> DownloadBundleAsync(long userId)
        {
            string? descriptorReference = null;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                byte[]? bytes = await DownloadCandidateAsync(
                    $"https://thumbnails.roblox.com/v1/users/avatar-3d?userId={userId}",
                    MaxDescriptorBytes);

                if (bytes is null)
                    return null;

                using var document = JsonDocument.Parse(bytes);
                JsonElement root = document.RootElement;
                string? state = GetString(root, "state");
                string? imageUrl = GetString(root, "imageUrl");

                if (state == "Completed" && !String.IsNullOrEmpty(imageUrl))
                {
                    descriptorReference = imageUrl;
                    break;
                }

                if (state != "Pending")
                {
                    App.Logger.WriteLine(LOG_IDENT, $"avatar-3d for user {userId} returned state {state ?? "(none)"}");
                    return null;
                }

                await Task.Delay(Math.Min(600 * (attempt + 1), 3000));
            }

            if (descriptorReference is null)
            {
                App.Logger.WriteLine(LOG_IDENT, $"avatar-3d for user {userId} stayed pending");
                return null;
            }

            byte[]? descriptorBytes = await DownloadCandidateAsync(descriptorReference, MaxDescriptorBytes);

            if (descriptorBytes is null)
                return null;

            string? objReference;
            string? mtlReference;
            var textureReferences = new List<string>();

            using (var document = JsonDocument.Parse(descriptorBytes))
            {
                JsonElement root = document.RootElement;
                objReference = GetString(root, "obj");
                mtlReference = GetString(root, "mtl");

                if (root.TryGetProperty("textures", out JsonElement texturesElement)
                    && texturesElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement texture in texturesElement.EnumerateArray())
                    {
                        string? reference = texture.ValueKind == JsonValueKind.String
                            ? texture.GetString()
                            : GetString(texture, "url") ?? GetString(texture, "hash") ?? GetString(texture, "name");

                        if (!String.IsNullOrWhiteSpace(reference))
                            textureReferences.Add(reference);

                        if (textureReferences.Count >= MaxTextures)
                            break;
                    }
                }
            }

            if (String.IsNullOrWhiteSpace(objReference))
            {
                App.Logger.WriteLine(LOG_IDENT, $"avatar-3d descriptor for user {userId} had no obj");
                return null;
            }

            byte[]? objBytes = await DownloadCandidateAsync(objReference, MaxObjBytes);

            if (objBytes is null)
                return null;

            string mtlText = string.Empty;

            if (!String.IsNullOrWhiteSpace(mtlReference))
            {
                byte[]? mtlBytes = await DownloadCandidateAsync(mtlReference, MaxMtlBytes);

                if (mtlBytes is not null)
                    mtlText = Encoding.UTF8.GetString(mtlBytes);
            }

            // bounded parallelism: 64 textures at up to 10 MB each
            // downloaded all at once was a memory spike, not a speedup
            using var textureGate = new SemaphoreSlim(4, 4);

            var textureTasks = textureReferences
                .Select(async reference =>
                {
                    await textureGate.WaitAsync();

                    try
                    {
                        return new TextureData(
                            reference,
                            await DownloadCandidateAsync(reference, MaxTextureBytes));
                    }
                    finally
                    {
                        textureGate.Release();
                    }
                })
                .ToList();

            TextureData[] textures = await Task.WhenAll(textureTasks);

            return new Avatar3DBundle(
                Encoding.UTF8.GetString(objBytes),
                mtlText,
                textures.ToList());
        }

        private static string? GetString(JsonElement element, string property)
        {
            return element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty(property, out JsonElement value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }

        /// <summary>
        /// Download one bundle part. The descriptor may hand out full CDN
        /// URLs or bare CDN hashes; hashes are resolved to their CDN
        /// shard, with the other shards as a fallback.
        /// </summary>
        private static async Task<byte[]?> DownloadCandidateAsync(string reference, int maxBytes)
        {
            foreach (string url in CandidateUrls(reference))
            {
                var (bytes, tryNextShard) = await DownloadBytesAsync(url, maxBytes);

                if (bytes is not null)
                    return bytes;

                if (!tryNextShard)
                    return null;
            }

            return null;
        }

        private static IEnumerable<string> CandidateUrls(string reference)
        {
            reference = reference.Trim().Trim('"', '\'');

            if (Uri.TryCreate(reference, UriKind.Absolute, out Uri? uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            {
                if (IsAllowedHost(uri.Host))
                {
                    // upgrade plain http CDN links; the CDN serves https
                    yield return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.ToString();
                }

                yield break;
            }

            // bare CDN hash / thumbnail key: no path traversal, no query
            if (reference.Length == 0
                || reference.Contains("..")
                || reference.Any(c => !(Char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/')))
            {
                yield break;
            }

            int shard = 31;

            foreach (char c in reference)
                shard ^= c;

            shard = Math.Abs(shard % 8);

            yield return $"https://t{shard}.rbxcdn.com/{reference}";

            for (int i = 0; i < 8; i++)
            {
                if (i != shard)
                    yield return $"https://t{i}.rbxcdn.com/{reference}";
            }
        }

        private static async Task<(byte[]? Bytes, bool TryNextShard)> DownloadBytesAsync(string url, int maxBytes)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !IsAllowedHost(uri.Host))
            {
                App.Logger.WriteLine(LOG_IDENT, "Refusing to download 3D avatar data from an unexpected host");
                return (null, false);
            }

            try
            {
                using var timeout = new CancellationTokenSource(RequestTimeout);
                using var response = await App.HttpClient.GetAsync(
                    url,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token);

                if (!response.IsSuccessStatusCode)
                {
                    App.Logger.WriteLine(LOG_IDENT, $"3D avatar download failed with HTTP {(int)response.StatusCode}");

                    // a hash may live on another shard; other failures
                    // (rate limits, server errors) should not fan out
                    bool tryNextShard = response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden;
                    return (null, tryNextShard);
                }

                string? finalUrl = response.RequestMessage?.RequestUri?.ToString();

                if (finalUrl is not null
                    && (!Uri.TryCreate(finalUrl, UriKind.Absolute, out Uri? finalUri)
                        || finalUri.Scheme != Uri.UriSchemeHttps
                        || !IsAllowedHost(finalUri.Host)))
                {
                    App.Logger.WriteLine(LOG_IDENT, "3D avatar download redirected to an unexpected host");
                    return (null, false);
                }

                if (response.Content.Headers.ContentLength is long length && length > maxBytes)
                    return (null, false);

                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var memory = new MemoryStream();
                byte[] buffer = new byte[81920];
                int read;

                while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (memory.Length + read > maxBytes)
                        return (null, false);

                    memory.Write(buffer, 0, read);
                }

                return (memory.ToArray(), false);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to download 3D avatar data");
                App.Logger.WriteException(LOG_IDENT, ex);
                return (null, false);
            }
        }

        private static bool IsAllowedHost(string host)
        {
            return host.EndsWith(".rbxcdn.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("rbxcdn.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase)
                || host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase);
        }

        // ---------- disk cache ----------

        private static string CacheDirectory(long userId)
            => Path.Combine(Paths.Base, "Avatar3DCache", userId.ToString(CultureInfo.InvariantCulture));

        private static Avatar3DBundle? TryLoadFromDisk(long userId)
        {
            try
            {
                string directory = CacheDirectory(userId);
                string manifestPath = Path.Combine(directory, "manifest.json");

                if (!File.Exists(manifestPath))
                    return null;

                if (new FileInfo(manifestPath).Length > MaxDescriptorBytes)
                    return null;

                var manifest = JsonSerializer.Deserialize<DiskManifest>(File.ReadAllText(manifestPath));

                if (manifest is null)
                    return null;

                manifest.TextureReferences ??= new List<string>();

                var savedAt = DateTimeOffset.FromUnixTimeSeconds(manifest.SavedAtUnix);

                // a future stamp would keep the cache "fresh" until
                // that date; treat it as expired
                if (savedAt > DateTimeOffset.UtcNow.AddHours(1)
                    || DateTimeOffset.UtcNow - savedAt > DiskCacheLifetime)
                    return null;

                string objPath = Path.Combine(directory, "model.obj");
                string mtlPath = Path.Combine(directory, "model.mtl");

                if (!File.Exists(objPath) || new FileInfo(objPath).Length > MaxObjBytes)
                    return null;

                string objText = File.ReadAllText(objPath);
                string mtlText = File.Exists(mtlPath) && new FileInfo(mtlPath).Length <= MaxMtlBytes
                    ? File.ReadAllText(mtlPath)
                    : string.Empty;

                var textures = new List<TextureData>();

                for (int i = 0; i < Math.Min(manifest.TextureReferences.Count, MaxTextures); i++)
                {
                    string texturePath = Path.Combine(directory, $"texture-{i}.bin");
                    byte[]? bytes = File.Exists(texturePath) && new FileInfo(texturePath).Length <= MaxTextureBytes
                        ? File.ReadAllBytes(texturePath)
                        : null;

                    textures.Add(new TextureData(manifest.TextureReferences[i], bytes));
                }

                return new Avatar3DBundle(objText, mtlText, textures);
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, $"Failed to read the cached 3D avatar for user {userId}");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static void SaveToDisk(long userId, Avatar3DBundle bundle)
        {
            try
            {
                string directory = CacheDirectory(userId);
                string tempDirectory = directory + ".tmp-" + Guid.NewGuid().ToString("N");

                Directory.CreateDirectory(tempDirectory);

                try
                {
                    File.WriteAllText(Path.Combine(tempDirectory, "model.obj"), bundle.ObjText);
                    File.WriteAllText(Path.Combine(tempDirectory, "model.mtl"), bundle.MtlText);

                    for (int i = 0; i < bundle.Textures.Count; i++)
                    {
                        if (bundle.Textures[i].Bytes is byte[] bytes)
                            File.WriteAllBytes(Path.Combine(tempDirectory, $"texture-{i}.bin"), bytes);
                    }

                    var manifest = new DiskManifest
                    {
                        SavedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        TextureReferences = bundle.Textures.Select(x => x.Reference).ToList()
                    };

                    File.WriteAllText(
                        Path.Combine(tempDirectory, "manifest.json"),
                        JsonSerializer.Serialize(manifest));

                    if (Directory.Exists(directory))
                        Directory.Delete(directory, recursive: true);

                    Directory.Move(tempDirectory, directory);
                }
                finally
                {
                    if (Directory.Exists(tempDirectory))
                        Directory.Delete(tempDirectory, recursive: true);
                }
            }
            catch (Exception ex)
            {
                // the disk cache is best-effort only
                App.Logger.WriteLine(LOG_IDENT, $"Failed to cache the 3D avatar for user {userId}");
                App.Logger.WriteException(LOG_IDENT, ex);
            }
        }

        // ---------- OBJ / MTL parsing ----------

        private sealed class MaterialDefinition
        {
            public Color Diffuse { get; set; } = Colors.White;
            public double Alpha { get; set; } = 1;
            public string? MapReference { get; set; }
        }

        private sealed class MeshBuilder
        {
            public List<Point3D> Positions { get; } = new();
            public List<Point> TextureCoordinates { get; } = new();
            public List<Vector3D> Normals { get; } = new();
            public List<int> TriangleIndices { get; } = new();
            public Dictionary<(int, int, int), int> VertexMap { get; } = new();
            public bool HasAllNormals { get; set; } = true;
        }

        private sealed record FaceVertex(int Position, int Texture, int Normal);

        private sealed record Face(string Material, List<FaceVertex> Vertices);

        private static Model3DGroup? BuildModel(Avatar3DBundle bundle)
        {
            var materials = ParseMaterials(bundle.MtlText);
            var textureImages = DecodeTextures(bundle.Textures);
            var textureLookup = BuildTextureLookup(bundle.Textures, textureImages);

            var positions = new List<Point3D>();
            var textureCoordinates = new List<Point>();
            var normals = new List<Vector3D>();
            var faces = new List<Face>();
            string currentMaterial = string.Empty;

            foreach (string rawLine in bundle.ObjText.Split('\n'))
            {
                string line = rawLine.Trim();

                if (line.Length == 0 || line.StartsWith("#"))
                    continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length == 0)
                    continue;

                switch (parts[0])
                {
                    case "v" when parts.Length >= 4
                        && TryParseDouble(parts[1], out double x)
                        && TryParseDouble(parts[2], out double y)
                        && TryParseDouble(parts[3], out double z):
                        positions.Add(new Point3D(x, y, z));

                        if (positions.Count > MaxPositions)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "3D avatar OBJ exceeded the vertex cap");
                            return null;
                        }

                        break;

                    case "vt" when parts.Length >= 3
                        && TryParseDouble(parts[1], out double u)
                        && TryParseDouble(parts[2], out double v):
                        // OBJ texture origin is bottom-left, WPF is top-left
                        textureCoordinates.Add(new Point(u, 1 - v));

                        if (textureCoordinates.Count > MaxPositions)
                            return null;

                        break;

                    case "vn" when parts.Length >= 4
                        && TryParseDouble(parts[1], out double nx)
                        && TryParseDouble(parts[2], out double ny)
                        && TryParseDouble(parts[3], out double nz):
                        normals.Add(new Vector3D(nx, ny, nz));

                        if (normals.Count > MaxPositions)
                            return null;

                        break;

                    case "usemtl":
                        currentMaterial = parts.Length >= 2 ? String.Join(" ", parts.Skip(1)) : string.Empty;
                        break;

                    case "f" when parts.Length >= 4:
                        // one face with a million vertices triangulates
                        // into a million triangles; real avatar faces
                        // are triangles/quads
                        if (parts.Length > 1027)
                            return null;

                        var vertices = new List<FaceVertex>();

                        foreach (string token in parts.Skip(1))
                        {
                            if (TryParseFaceVertex(token, positions.Count, textureCoordinates.Count, normals.Count, out FaceVertex vertex))
                                vertices.Add(vertex);
                        }

                        if (vertices.Count >= 3)
                            faces.Add(new Face(currentMaterial, vertices));

                        if (faces.Count > MaxFaces)
                        {
                            App.Logger.WriteLine(LOG_IDENT, "3D avatar OBJ exceeded the face cap");
                            return null;
                        }

                        break;
                }
            }

            if (positions.Count == 0 || faces.Count == 0)
            {
                App.Logger.WriteLine(LOG_IDENT, "3D avatar OBJ had no usable geometry");
                return null;
            }

            // center the model on the origin (Roblox OBJ data is offset
            // by several units) and scale it to a predictable height so
            // the view control can use a fixed camera
            double minX = positions.Min(p => p.X), maxX = positions.Max(p => p.X);
            double minY = positions.Min(p => p.Y), maxY = positions.Max(p => p.Y);
            double minZ = positions.Min(p => p.Z), maxZ = positions.Max(p => p.Z);
            var center = new Point3D((minX + maxX) / 2, (minY + maxY) / 2, (minZ + maxZ) / 2);
            double maxDimension = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));

            if (maxDimension <= 0 || Double.IsNaN(maxDimension) || Double.IsInfinity(maxDimension))
                return null;

            double scale = 2.9 / maxDimension;

            var builders = new Dictionary<string, MeshBuilder>();

            foreach (Face face in faces)
            {
                if (!builders.TryGetValue(face.Material, out MeshBuilder? builder))
                {
                    builder = new MeshBuilder();
                    builders[face.Material] = builder;
                }

                // triangulate polygons as a fan around the first vertex
                for (int i = 1; i + 1 < face.Vertices.Count; i++)
                {
                    builder.TriangleIndices.Add(AddVertex(builder, face.Vertices[0], positions, textureCoordinates, normals, center, scale));
                    builder.TriangleIndices.Add(AddVertex(builder, face.Vertices[i], positions, textureCoordinates, normals, center, scale));
                    builder.TriangleIndices.Add(AddVertex(builder, face.Vertices[i + 1], positions, textureCoordinates, normals, center, scale));
                }
            }

            var group = new Model3DGroup();
            int totalTriangles = 0;

            foreach (var (materialName, builder) in builders)
            {
                if (builder.TriangleIndices.Count == 0)
                    continue;

                if (!builder.HasAllNormals)
                    ComputeSmoothNormals(builder);

                var geometry = new MeshGeometry3D
                {
                    Positions = new Point3DCollection(builder.Positions),
                    TextureCoordinates = new PointCollection(builder.TextureCoordinates),
                    Normals = new Vector3DCollection(builder.Normals),
                    TriangleIndices = new Int32Collection(builder.TriangleIndices)
                };
                geometry.Freeze();

                Material material = CreateMaterial(materialName, materials, bundle.Textures, textureImages, textureLookup);

                var model = new GeometryModel3D
                {
                    Geometry = geometry,
                    Material = material,
                    BackMaterial = material
                };
                model.Freeze();

                group.Children.Add(model);
                totalTriangles += builder.TriangleIndices.Count / 3;
            }

            if (group.Children.Count == 0)
                return null;

            group.Freeze();

            App.Logger.WriteLine(
                LOG_IDENT,
                $"Built 3D avatar model: {group.Children.Count} materials, {totalTriangles} triangles");

            return group;
        }

        private static int AddVertex(
            MeshBuilder builder,
            FaceVertex vertex,
            List<Point3D> positions,
            List<Point> textureCoordinates,
            List<Vector3D> normals,
            Point3D center,
            double scale)
        {
            var key = (vertex.Position, vertex.Texture, vertex.Normal);

            if (builder.VertexMap.TryGetValue(key, out int existing))
                return existing;

            Point3D position = positions[vertex.Position];
            builder.Positions.Add(new Point3D(
                (position.X - center.X) * scale,
                (position.Y - center.Y) * scale,
                (position.Z - center.Z) * scale));

            builder.TextureCoordinates.Add(
                vertex.Texture >= 0 && vertex.Texture < textureCoordinates.Count
                    ? textureCoordinates[vertex.Texture]
                    : new Point(0, 0));

            if (vertex.Normal >= 0 && vertex.Normal < normals.Count)
            {
                Vector3D normal = normals[vertex.Normal];

                if (normal.LengthSquared > 0)
                    normal.Normalize();
                else
                    normal = new Vector3D(0, 0, 1);

                builder.Normals.Add(normal);
            }
            else
            {
                builder.HasAllNormals = false;
                builder.Normals.Add(new Vector3D(0, 0, 0));
            }

            int index = builder.Positions.Count - 1;
            builder.VertexMap[key] = index;
            return index;
        }

        private static void ComputeSmoothNormals(MeshBuilder builder)
        {
            var accumulated = new Vector3D[builder.Positions.Count];

            for (int i = 0; i + 2 < builder.TriangleIndices.Count; i += 3)
            {
                int a = builder.TriangleIndices[i];
                int b = builder.TriangleIndices[i + 1];
                int c = builder.TriangleIndices[i + 2];

                Vector3D ab = builder.Positions[b] - builder.Positions[a];
                Vector3D ac = builder.Positions[c] - builder.Positions[a];
                Vector3D faceNormal = Vector3D.CrossProduct(ab, ac);

                accumulated[a] += faceNormal;
                accumulated[b] += faceNormal;
                accumulated[c] += faceNormal;
            }

            for (int i = 0; i < accumulated.Length; i++)
            {
                Vector3D normal = accumulated[i];

                if (normal.LengthSquared > 0)
                    normal.Normalize();
                else
                    normal = new Vector3D(0, 0, 1);

                builder.Normals[i] = normal;
            }
        }

        private static bool TryParseFaceVertex(
            string token,
            int positionCount,
            int textureCount,
            int normalCount,
            out FaceVertex vertex)
        {
            vertex = new FaceVertex(-1, -1, -1);

            string[] parts = token.Split('/');

            if (parts.Length == 0 || !Int32.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int position))
                return false;

            int resolvedPosition = ResolveIndex(position, positionCount);

            if (resolvedPosition < 0)
                return false;

            int resolvedTexture = -1;
            int resolvedNormal = -1;

            if (parts.Length >= 2 && Int32.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int texture))
                resolvedTexture = ResolveIndex(texture, textureCount);

            if (parts.Length >= 3 && Int32.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int normal))
                resolvedNormal = ResolveIndex(normal, normalCount);

            vertex = new FaceVertex(resolvedPosition, resolvedTexture, resolvedNormal);
            return true;
        }

        private static int ResolveIndex(int index, int count)
        {
            // OBJ indices are 1-based; negative indices count from the end
            int resolved = index > 0 ? index - 1 : count + index;
            return resolved >= 0 && resolved < count ? resolved : -1;
        }

        private static bool TryParseDouble(string text, out double value)
        {
            return Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && !Double.IsNaN(value)
                && !Double.IsInfinity(value);
        }

        private static Dictionary<string, MaterialDefinition> ParseMaterials(string mtlText)
        {
            var materials = new Dictionary<string, MaterialDefinition>();
            MaterialDefinition? current = null;

            foreach (string rawLine in mtlText.Split('\n'))
            {
                string line = rawLine.Trim();

                if (line.Length == 0 || line.StartsWith("#"))
                    continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length == 0)
                    continue;

                switch (parts[0])
                {
                    case "newmtl":
                        string name = parts.Length >= 2 ? String.Join(" ", parts.Skip(1)) : string.Empty;
                        current = new MaterialDefinition();
                        materials[name] = current;
                        break;

                    case "Kd" when current is not null && parts.Length >= 4
                        && TryParseDouble(parts[1], out double r)
                        && TryParseDouble(parts[2], out double g)
                        && TryParseDouble(parts[3], out double b):
                        current.Diffuse = Color.FromRgb(
                            (byte)Math.Clamp(Math.Round(r * 255), 0, 255),
                            (byte)Math.Clamp(Math.Round(g * 255), 0, 255),
                            (byte)Math.Clamp(Math.Round(b * 255), 0, 255));
                        break;

                    case "d" when current is not null && parts.Length >= 2
                        && TryParseDouble(parts[1], out double alpha):
                        current.Alpha = Math.Clamp(alpha, 0, 1);
                        break;

                    case "Tr" when current is not null && parts.Length >= 2
                        && TryParseDouble(parts[1], out double transparency):
                        current.Alpha = Math.Clamp(1 - transparency, 0, 1);
                        break;

                    case "map_Kd" when current is not null && parts.Length >= 2:
                        // options such as -s/-o may precede the file name;
                        // the reference itself is the last token
                        current.MapReference = parts[^1];
                        break;
                }
            }

            return materials;
        }

        private static List<ImageSource?> DecodeTextures(List<TextureData> textures)
        {
            var images = new List<ImageSource?>();

            foreach (TextureData texture in textures)
            {
                images.Add(texture.Bytes is null ? null : DecodeTexture(texture.Bytes));
            }

            return images;
        }

        private static ImageSource? DecodeTexture(byte[] bytes)
        {
            try
            {
                var image = new BitmapImage();

                using (var stream = new MemoryStream(bytes))
                {
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.StreamSource = stream;
                    image.EndInit();
                }

                if (image.PixelWidth > 2048 || image.PixelHeight > 2048)
                {
                    var resized = new BitmapImage();

                    using var stream = new MemoryStream(bytes);
                    resized.BeginInit();
                    resized.CacheOption = BitmapCacheOption.OnLoad;
                    resized.DecodePixelWidth = 2048;
                    resized.StreamSource = stream;
                    resized.EndInit();
                    image = resized;
                }

                image.Freeze();
                return image;
            }
            catch (Exception ex)
            {
                App.Logger.WriteLine(LOG_IDENT, "Failed to decode a 3D avatar texture");
                App.Logger.WriteException(LOG_IDENT, ex);
                return null;
            }
        }

        private static Dictionary<string, ImageSource> BuildTextureLookup(
            List<TextureData> textures,
            List<ImageSource?> images)
        {
            var lookup = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < textures.Count; i++)
            {
                if (images[i] is not ImageSource image)
                    continue;

                foreach (string key in TextureKeys(textures[i].Reference))
                    lookup[key] = image;
            }

            return lookup;
        }

        private static IEnumerable<string> TextureKeys(string reference)
        {
            string trimmed = reference.Trim().Trim('"', '\'');
            yield return trimmed;

            string fileName = trimmed.Split('/', '\\')[^1];
            yield return fileName;

            int dot = fileName.LastIndexOf('.');

            if (dot > 0)
                yield return fileName[..dot];
        }

        private static Material CreateMaterial(
            string materialName,
            Dictionary<string, MaterialDefinition> materials,
            List<TextureData> textures,
            List<ImageSource?> textureImages,
            Dictionary<string, ImageSource> textureLookup)
        {
            materials.TryGetValue(materialName, out MaterialDefinition? definition);
            definition ??= new MaterialDefinition();

            ImageSource? texture = null;

            if (!String.IsNullOrWhiteSpace(definition.MapReference))
            {
                foreach (string key in TextureKeys(definition.MapReference))
                {
                    if (textureLookup.TryGetValue(key, out ImageSource? found))
                    {
                        texture = found;
                        break;
                    }
                }

                // some bundles reference textures by index
                if (texture is null
                    && Int32.TryParse(definition.MapReference, out int textureIndex)
                    && textureIndex >= 0
                    && textureIndex < textureImages.Count)
                {
                    texture = textureImages[textureIndex];
                }
            }

            // a single-texture bundle unambiguously belongs to every
            // material that asks for a map
            if (texture is null
                && !String.IsNullOrWhiteSpace(definition.MapReference)
                && textureImages.Count(x => x is not null) == 1)
            {
                texture = textureImages.First(x => x is not null);
            }

            Brush brush;

            if (texture is not null)
            {
                brush = new ImageBrush(texture)
                {
                    Stretch = Stretch.Fill,
                    TileMode = TileMode.None,
                    Opacity = definition.Alpha
                };
            }
            else
            {
                Color color = definition.Diffuse;
                color.A = (byte)Math.Clamp(Math.Round(definition.Alpha * 255), 0, 255);
                brush = new SolidColorBrush(color);
            }

            brush.Freeze();

            var material = new MaterialGroup();
            material.Children.Add(new DiffuseMaterial(brush));
            material.Children.Add(new SpecularMaterial(
                new SolidColorBrush(Color.FromArgb(48, 255, 255, 255)),
                24));
            material.Freeze();

            return material;
        }
    }
}
