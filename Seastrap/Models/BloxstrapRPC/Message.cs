namespace Seastrap.Models.BloxstrapRPC;

public class Message
{
    private string _command = "";

    [JsonPropertyName("command")]
    public string Command { get => _command; set => _command = value ?? ""; }
    
    [JsonPropertyName("data")]
    public JsonElement Data { get; set; }
}
