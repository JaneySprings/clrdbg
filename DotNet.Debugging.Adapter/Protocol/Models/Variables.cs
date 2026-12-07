using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public class VariablesArguments : RequestArguments {
    [JsonPropertyName("variablesReference")] public int VariablesReference { get; set; }

    public VariablesArguments() : base("variables") { }
}

public class VariablesResponse {
    [JsonPropertyName("variables")] public List<Variable> Variables { get; set; } = new List<Variable>();
}

public class Variable {
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("presentationHint")] public VariablePresentationHint? PresentationHint { get; set; }
    [JsonPropertyName("evaluateName")] public string? EvaluateName { get; set; }
    [JsonPropertyName("variablesReference")] public int VariablesReference { get; set; }
    [JsonPropertyName("namedVariables")] public int? NamedVariables { get; set; }
    [JsonPropertyName("indexedVariables")] public int? IndexedVariables { get; set; }
}

public enum VariablePresentationKind {
    Property,
    Method,
    Class,
    Data,
}

public enum VariablePresentationAttribute {
    ReadOnly,
    FailedEvaluation,
    ExpansionHasSideEffects,
}

public enum VariablePresentationVisibility {
    Public,
    Private,
    Protected,
    Internal,
}

public class VariablePresentationHint {
    [JsonPropertyName("kind")] public VariablePresentationKind? Kind { get; set; }
    [JsonPropertyName("attributes")] public List<VariablePresentationAttribute>? Attributes { get; set; }
    [JsonPropertyName("visibility")] public VariablePresentationVisibility? Visibility { get; set; }
    [JsonPropertyName("lazy")] public bool? Lazy { get; set; }
}

public class SetVariableArguments : RequestArguments {
    [JsonPropertyName("variablesReference")] public int VariablesReference { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;

    public SetVariableArguments() : base("setVariable") { }
}

public class SetVariableResponse {
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("variablesReference")] public int? VariablesReference { get; set; }
    [JsonPropertyName("namedVariables")] public int? NamedVariables { get; set; }
    [JsonPropertyName("indexedVariables")] public int? IndexedVariables { get; set; }
}

// Not an enum: the set is open, a client may name a context of its own
public static class EvaluateContext {
    public const string Repl = "repl";
}

public class EvaluateArguments : RequestArguments {
    [JsonPropertyName("expression")] public string Expression { get; set; } = string.Empty;
    [JsonPropertyName("frameId")] public int? FrameId { get; set; }
    [JsonPropertyName("context")] public string? Context { get; set; }

    public EvaluateArguments() : base("evaluate") { }
}

public class EvaluateResponse {
    [JsonPropertyName("result")] public string Result { get; set; } = string.Empty;
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("variablesReference")] public int VariablesReference { get; set; }
}

public class CompletionsArguments : RequestArguments {
    [JsonPropertyName("frameId")] public int? FrameId { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
    [JsonPropertyName("column")] public int Column { get; set; }
    [JsonPropertyName("line")] public int? Line { get; set; }

    public CompletionsArguments() : base("completions") { }
}

public class CompletionsResponse {
    [JsonPropertyName("targets")] public List<CompletionItem> Targets { get; set; } = new List<CompletionItem>();
}

public class CompletionItem {
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
}
