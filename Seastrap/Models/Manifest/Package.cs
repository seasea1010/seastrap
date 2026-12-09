/*
 * Roblox Studio Mod Manager (ProjectSrc/Utility/Package.cs)
 * MIT License
 * Copyright (c) 2015-present MaximumADHD
*/

namespace Seastrap.Models.Manifest
{
    public class Package
    {
        private string _name = "";
        public string Name { get => _name; set => _name = value ?? ""; }

        private string _signature = "";
        public string Signature { get => _signature; set => _signature = value ?? ""; }

        public int PackedSize { get; set; }

        public int Size { get; set; }

        public string DownloadPath => Path.Combine(Paths.Downloads, Signature);

        public override string ToString()
        {
            return $"[{Signature}] {Name}";
        }
    }
}
