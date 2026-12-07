using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public class ExceptionInfoArguments : RequestArguments {
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }

    public ExceptionInfoArguments() : base("exceptionInfo") { }
}

public enum ExceptionBreakMode {
    Never,
    Always,
    Unhandled,
    UserUnhandled,
}

public class ExceptionInfoResponse {
    [JsonPropertyName("exceptionId")] public string ExceptionId { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("breakMode")] public ExceptionBreakMode BreakMode { get; set; }
    [JsonPropertyName("details")] public ExceptionDetails? Details { get; set; }
}

public class ExceptionDetails {
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("typeName")] public string? TypeName { get; set; }
    [JsonPropertyName("fullTypeName")] public string? FullTypeName { get; set; }
    [JsonPropertyName("evaluateName")] public string? EvaluateName { get; set; }
    [JsonPropertyName("stackTrace")] public string? StackTrace { get; set; }
    [JsonPropertyName("innerException")] public List<ExceptionDetails>? InnerException { get; set; }
}
