using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public class ThreadsArguments : RequestArguments {
    public ThreadsArguments() : base("threads") { }
}

public class ThreadsResponse {
    [JsonPropertyName("threads")] public List<Thread> Threads { get; set; } = new List<Thread>();
}

public class Thread {
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
}

public class StackTraceArguments : RequestArguments {
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }
    [JsonPropertyName("startFrame")] public int? StartFrame { get; set; }
    [JsonPropertyName("levels")] public int? Levels { get; set; }

    public StackTraceArguments() : base("stackTrace") { }
}

public class StackTraceResponse {
    [JsonPropertyName("stackFrames")] public List<StackFrame> StackFrames { get; set; } = new List<StackFrame>();
    [JsonPropertyName("totalFrames")] public int? TotalFrames { get; set; }
}

public enum StackFramePresentationHint {
    Normal,
    Label,
    Subtle,
}

public class StackFrame {
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("source")] public Source? Source { get; set; }
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("column")] public int Column { get; set; }
    [JsonPropertyName("endLine")] public int? EndLine { get; set; }
    [JsonPropertyName("endColumn")] public int? EndColumn { get; set; }
    [JsonPropertyName("moduleId")] public int? ModuleId { get; set; }
    [JsonPropertyName("presentationHint")] public StackFramePresentationHint? PresentationHint { get; set; }
}

public class ScopesArguments : RequestArguments {
    [JsonPropertyName("frameId")] public int FrameId { get; set; }

    public ScopesArguments() : base("scopes") { }
}

public class ScopesResponse {
    [JsonPropertyName("scopes")] public List<Scope> Scopes { get; set; } = new List<Scope>();
}

public enum ScopePresentationHint {
    Arguments,
    Locals,
    Registers,
    ReturnValue,
}

public class Scope {
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("presentationHint")] public ScopePresentationHint? PresentationHint { get; set; }
    [JsonPropertyName("variablesReference")] public int VariablesReference { get; set; }
    [JsonPropertyName("expensive")] public bool Expensive { get; set; }
}
