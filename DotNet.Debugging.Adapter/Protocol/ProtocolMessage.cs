using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol;

public class ProtocolMessage {
    public const string RequestType = "request";
    public const string ResponseType = "response";
    public const string EventType = "event";

    [JsonPropertyName("seq")] public int Seq { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("command")] public string? Command { get; set; }
    [JsonPropertyName("arguments")] public JsonElement? Arguments { get; set; }
    [JsonPropertyName("request_seq")] public int? RequestSeq { get; set; }
    [JsonPropertyName("success")] public bool? Success { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("event")] public string? Event { get; set; }
    [JsonPropertyName("body")] public JsonElement? Body { get; set; }

    public override string ToString() {
        return JsonSerializer.Serialize(this, ProtocolSerializer.Options);
    }
}

public class ErrorResponse {
    [JsonPropertyName("error")] public ErrorMessage? Error { get; set; }
}

public class ErrorMessage {
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("format")] public string Format { get; set; } = string.Empty;
}
