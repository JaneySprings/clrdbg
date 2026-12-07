using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

// Not an enum: a source comes back from the client in its requests, with whatever hint the client wrote
public static class SourcePresentationHint {
    public const string Normal = "normal";
    public const string Emphasize = "emphasize";
    public const string Deemphasize = "deemphasize";
}

public class Source {
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("sourceReference")] public int? SourceReference { get; set; }
    [JsonPropertyName("presentationHint")] public string? PresentationHint { get; set; }
}

public class SourceArguments : RequestArguments {
    [JsonPropertyName("source")] public Source? Source { get; set; }
    [JsonPropertyName("sourceReference")] public int SourceReference { get; set; }

    public SourceArguments() : base("source") { }
}

public class SourceResponse {
    [JsonPropertyName("content")] public string Content { get; set; } = string.Empty;
    [JsonPropertyName("mimeType")] public string? MimeType { get; set; }
}
