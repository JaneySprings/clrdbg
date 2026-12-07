using System.Text.Json;
using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public abstract class ConfigurationArguments : RequestArguments {
    [JsonExtensionData] public Dictionary<string, JsonElement> ConfigurationProperties { get; set; } = new Dictionary<string, JsonElement>();

    protected ConfigurationArguments(string command) : base(command) { }
}

public class LaunchArguments : ConfigurationArguments {
    public LaunchArguments() : base("launch") { }
}

public class LaunchResponse {
}

public class AttachArguments : ConfigurationArguments {
    public AttachArguments() : base("attach") { }
}

public class AttachResponse {
}

public class ConfigurationDoneArguments : RequestArguments {
    public ConfigurationDoneArguments() : base("configurationDone") { }
}

public class ConfigurationDoneResponse {
}

public class DisconnectArguments : RequestArguments {
    [JsonPropertyName("restart")] public bool? Restart { get; set; }
    [JsonPropertyName("terminateDebuggee")] public bool? TerminateDebuggee { get; set; }
    [JsonPropertyName("suspendDebuggee")] public bool? SuspendDebuggee { get; set; }

    public DisconnectArguments() : base(Commands.Disconnect) { }
}

public class DisconnectResponse {
}

public class TerminateArguments : RequestArguments {
    [JsonPropertyName("restart")] public bool? Restart { get; set; }

    public TerminateArguments() : base("terminate") { }
}

public class TerminateResponse {
}
