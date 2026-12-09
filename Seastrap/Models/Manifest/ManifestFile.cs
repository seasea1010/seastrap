namespace Seastrap.Models.Manifest
{
    public class ManifestFile
    {
        private string _name = "";
        public string Name { get => _name; set => _name = value ?? ""; }
        private string _signature = "";
        public string Signature { get => _signature; set => _signature = value ?? ""; }

        public override string ToString()
        {
            return $"[{Signature}] {Name}";
        }
    }
}
