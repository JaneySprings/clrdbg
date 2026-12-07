using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public class InitializedEvent : DebugEvent {
    public InitializedEvent() : base(Events.Initialized) { }
}

public enum StoppedReason {
    Step,
    Breakpoint,
    Exception,
    Pause,
    Entry,
    Goto,
    Unknown,
}

public class StoppedEvent : DebugEvent {
    [JsonPropertyName("reason")] public StoppedReason Reason { get; set; }
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("threadId")] public int? ThreadId { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("allThreadsStopped")] public bool? AllThreadsStopped { get; set; }
    [JsonPropertyName("hitBreakpointIds")] public List<int>? HitBreakpointIds { get; set; }

    public StoppedEvent() : base("stopped") { }
}

public enum OutputCategory {
    Console,
    Important,
    Stdout,
    Stderr,
}

public class OutputEvent : DebugEvent {
    [JsonPropertyName("category")] public OutputCategory? Category { get; set; }
    [JsonPropertyName("output")] public string Output { get; set; } = string.Empty;

    public OutputEvent() : base(Events.Output) { }
}

public enum ThreadEventReason {
    Started,
    Exited,
}

public class ThreadEvent : DebugEvent {
    [JsonPropertyName("reason")] public ThreadEventReason Reason { get; set; }
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }

    public ThreadEvent() : base("thread") { }
}

public enum ModuleEventReason {
    New,
    Changed,
    Removed,
}

public class ModuleEvent : DebugEvent {
    [JsonPropertyName("reason")] public ModuleEventReason Reason { get; set; }
    [JsonPropertyName("module")] public Module Module { get; set; } = new Module();

    public ModuleEvent() : base("module") { }
}

public enum BreakpointEventReason {
    Changed,
    New,
    Removed,
}

public class BreakpointEvent : DebugEvent {
    [JsonPropertyName("reason")] public BreakpointEventReason Reason { get; set; }
    [JsonPropertyName("breakpoint")] public Breakpoint Breakpoint { get; set; } = new Breakpoint();

    public BreakpointEvent() : base("breakpoint") { }
}

public enum ProcessStartMethod {
    Launch,
    Attach,
    AttachForSuspendedLaunch,
}

public class ProcessEvent : DebugEvent {
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("systemProcessId")] public int? SystemProcessId { get; set; }
    [JsonPropertyName("startMethod")] public ProcessStartMethod? StartMethod { get; set; }

    public ProcessEvent() : base("process") { }
}

public class ExitedEvent : DebugEvent {
    [JsonPropertyName("exitCode")] public int ExitCode { get; set; }

    public ExitedEvent() : base("exited") { }
}

public class TerminatedEvent : DebugEvent {
    public TerminatedEvent() : base("terminated") { }
}
