using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public class ContinueArguments : RequestArguments {
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }

    public ContinueArguments() : base("continue") { }
}

public class ContinueResponse {
    [JsonPropertyName("allThreadsContinued")] public bool? AllThreadsContinued { get; set; }
}

public class NextArguments : RequestArguments {
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }

    public NextArguments() : base("next") { }
}

public class NextResponse {
}

public class StepInArguments : RequestArguments {
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }

    public StepInArguments() : base("stepIn") { }
}

public class StepInResponse {
}

public class StepOutArguments : RequestArguments {
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }

    public StepOutArguments() : base("stepOut") { }
}

public class StepOutResponse {
}

public class PauseArguments : RequestArguments {
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }

    public PauseArguments() : base("pause") { }
}

public class PauseResponse {
}

public class GotoTargetsArguments : RequestArguments {
    [JsonPropertyName("source")] public Source Source { get; set; } = new Source();
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("column")] public int? Column { get; set; }

    public GotoTargetsArguments() : base("gotoTargets") { }
}

public class GotoTargetsResponse {
    [JsonPropertyName("targets")] public List<GotoTarget> Targets { get; set; } = new List<GotoTarget>();
}

public class GotoTarget {
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = string.Empty;
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("column")] public int? Column { get; set; }
}

public class GotoArguments : RequestArguments {
    [JsonPropertyName("threadId")] public int ThreadId { get; set; }
    [JsonPropertyName("targetId")] public int TargetId { get; set; }

    public GotoArguments() : base("goto") { }
}

public class GotoResponse {
}
