using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public class InitializeArguments : RequestArguments {
    [JsonPropertyName("clientID")] public string? ClientID { get; set; }
    [JsonPropertyName("clientName")] public string? ClientName { get; set; }
    [JsonPropertyName("adapterID")] public string AdapterID { get; set; } = string.Empty;
    [JsonPropertyName("locale")] public string? Locale { get; set; }
    [JsonPropertyName("linesStartAt1")] public bool? LinesStartAt1 { get; set; }
    [JsonPropertyName("columnsStartAt1")] public bool? ColumnsStartAt1 { get; set; }
    [JsonPropertyName("pathFormat")] public string? PathFormat { get; set; }
    [JsonPropertyName("supportsVariableType")] public bool? SupportsVariableType { get; set; }
    [JsonPropertyName("supportsVariablePaging")] public bool? SupportsVariablePaging { get; set; }
    [JsonPropertyName("supportsRunInTerminalRequest")] public bool? SupportsRunInTerminalRequest { get; set; }
    [JsonPropertyName("supportsMemoryReferences")] public bool? SupportsMemoryReferences { get; set; }
    [JsonPropertyName("supportsProgressReporting")] public bool? SupportsProgressReporting { get; set; }
    [JsonPropertyName("supportsInvalidatedEvent")] public bool? SupportsInvalidatedEvent { get; set; }
    [JsonPropertyName("supportsMemoryEvent")] public bool? SupportsMemoryEvent { get; set; }
    [JsonPropertyName("supportsArgsCanBeInterpretedByShell")] public bool? SupportsArgsCanBeInterpretedByShell { get; set; }
    [JsonPropertyName("supportsStartDebuggingRequest")] public bool? SupportsStartDebuggingRequest { get; set; }
    [JsonPropertyName("supportsANSIStyling")] public bool? SupportsANSIStyling { get; set; }

    public InitializeArguments() : base("initialize") { }
}

public class InitializeResponse {
    [JsonPropertyName("supportsConfigurationDoneRequest")] public bool? SupportsConfigurationDoneRequest { get; set; }
    [JsonPropertyName("supportsFunctionBreakpoints")] public bool? SupportsFunctionBreakpoints { get; set; }
    [JsonPropertyName("supportsConditionalBreakpoints")] public bool? SupportsConditionalBreakpoints { get; set; }
    [JsonPropertyName("supportsHitConditionalBreakpoints")] public bool? SupportsHitConditionalBreakpoints { get; set; }
    [JsonPropertyName("supportsEvaluateForHovers")] public bool? SupportsEvaluateForHovers { get; set; }
    [JsonPropertyName("exceptionBreakpointFilters")] public List<ExceptionBreakpointsFilter>? ExceptionBreakpointFilters { get; set; }
    [JsonPropertyName("supportsSetVariable")] public bool? SupportsSetVariable { get; set; }
    [JsonPropertyName("supportsGotoTargetsRequest")] public bool? SupportsGotoTargetsRequest { get; set; }
    [JsonPropertyName("supportsExceptionInfoRequest")] public bool? SupportsExceptionInfoRequest { get; set; }
    [JsonPropertyName("supportTerminateDebuggee")] public bool? SupportTerminateDebuggee { get; set; }
    [JsonPropertyName("supportsLogPoints")] public bool? SupportsLogPoints { get; set; }
    [JsonPropertyName("supportsTerminateRequest")] public bool? SupportsTerminateRequest { get; set; }
    [JsonPropertyName("supportsExceptionFilterOptions")] public bool? SupportsExceptionFilterOptions { get; set; }
}

public class ExceptionBreakpointsFilter {
    [JsonPropertyName("filter")] public string Filter { get; set; } = string.Empty;
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("default")] public bool? Default { get; set; }
    [JsonPropertyName("supportsCondition")] public bool? SupportsCondition { get; set; }
    [JsonPropertyName("conditionDescription")] public string? ConditionDescription { get; set; }
}
