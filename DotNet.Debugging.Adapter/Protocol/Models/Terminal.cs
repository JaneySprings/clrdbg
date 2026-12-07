using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public enum RunInTerminalKind {
    Integrated,
    External,
}

public class RunInTerminalArguments : RequestArguments {
    [JsonPropertyName("kind")] public RunInTerminalKind? Kind { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("cwd")] public string Cwd { get; set; } = string.Empty;
    [JsonPropertyName("args")] public List<string> Args { get; set; } = new List<string>();
    [JsonPropertyName("env")] public Dictionary<string, string?>? Env { get; set; }

    public RunInTerminalArguments() : base("runInTerminal") { }
}

public class RunInTerminalResponse {
    [JsonPropertyName("processId")] public int? ProcessId { get; set; }
    [JsonPropertyName("shellProcessId")] public int? ShellProcessId { get; set; }
}
