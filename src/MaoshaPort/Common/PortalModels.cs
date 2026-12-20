using System.Text.Json;
using System.Text.Json.Serialization;

namespace MaoshaPort.Common;

public sealed class PortalModulesResponse
{
    [JsonPropertyName("modules")]
    public List<PortalModule> Modules { get; set; } = new();
}

public sealed class PortalModule
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public LocalizedText Name { get; set; } = new();

    [JsonPropertyName("routes")]
    public List<string> Routes { get; set; } = new();

    [JsonPropertyName("requires")]
    public List<string> Requires { get; set; } = new();

    [JsonPropertyName("access")]
    public string Access { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
