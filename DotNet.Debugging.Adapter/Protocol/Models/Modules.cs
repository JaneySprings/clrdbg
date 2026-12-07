using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public class Module {
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("isOptimized")] public bool? IsOptimized { get; set; }
    [JsonPropertyName("isUserCode")] public bool? IsUserCode { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("symbolStatus")] public string? SymbolStatus { get; set; }
    [JsonPropertyName("symbolFilePath")] public string? SymbolFilePath { get; set; }
}
