namespace Seastrap.Models
{
    public class FastFlag
    {
        private string _name = "";
        public string Name { get => _name; set => _name = value ?? ""; }

        private string _value = "";
        public string Value { get => _value; set => _value = value ?? ""; }
    }
}
