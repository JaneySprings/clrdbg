using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public abstract class DebugEvent {
    [JsonIgnore] public string Type { get; }

    protected DebugEvent(string type) {
        Type = type;
    }
}
