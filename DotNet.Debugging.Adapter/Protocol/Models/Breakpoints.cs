using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public class SourceBreakpoint {
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("column")] public int? Column { get; set; }
    [JsonPropertyName("condition")] public string? Condition { get; set; }
    [JsonPropertyName("hitCondition")] public string? HitCondition { get; set; }
    [JsonPropertyName("logMessage")] public string? LogMessage { get; set; }
}

public class FunctionBreakpoint {
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("condition")] public string? Condition { get; set; }
    [JsonPropertyName("hitCondition")] public string? HitCondition { get; set; }
}

public class ExceptionFilterOptions {
    [JsonPropertyName("filterId")] public string FilterId { get; set; } = string.Empty;
    [JsonPropertyName("condition")] public string? Condition { get; set; }
}

public class Breakpoint {
    [JsonPropertyName("id")] public int? Id { get; set; }
    [JsonPropertyName("verified")] public bool Verified { get; set; }
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("source")] public Source? Source { get; set; }
    [JsonPropertyName("line")] public int? Line { get; set; }
    [JsonPropertyName("column")] public int? Column { get; set; }
    [JsonPropertyName("endLine")] public int? EndLine { get; set; }
    [JsonPropertyName("endColumn")] public int? EndColumn { get; set; }
}

public class SetBreakpointsArguments : RequestArguments {
    [JsonPropertyName("source")] public Source Source { get; set; } = new Source();
    [JsonPropertyName("breakpoints")] public List<SourceBreakpoint>? Breakpoints { get; set; }
    [JsonPropertyName("sourceModified")] public bool? SourceModified { get; set; }

    public SetBreakpointsArguments() : base("setBreakpoints") { }
}

public class SetBreakpointsResponse {
    [JsonPropertyName("breakpoints")] public List<Breakpoint> Breakpoints { get; set; } = new List<Breakpoint>();
}

public class SetFunctionBreakpointsArguments : RequestArguments {
    [JsonPropertyName("breakpoints")] public List<FunctionBreakpoint>? Breakpoints { get; set; }

    public SetFunctionBreakpointsArguments() : base("setFunctionBreakpoints") { }
}

public class SetFunctionBreakpointsResponse {
    [JsonPropertyName("breakpoints")] public List<Breakpoint> Breakpoints { get; set; } = new List<Breakpoint>();
}

public class SetExceptionBreakpointsArguments : RequestArguments {
    [JsonPropertyName("filters")] public List<string>? Filters { get; set; }
    [JsonPropertyName("filterOptions")] public List<ExceptionFilterOptions> FilterOptions { get; set; } = new List<ExceptionFilterOptions>();

    public SetExceptionBreakpointsArguments() : base("setExceptionBreakpoints") { }
}

public class SetExceptionBreakpointsResponse {
    [JsonPropertyName("breakpoints")] public List<Breakpoint>? Breakpoints { get; set; }
}
