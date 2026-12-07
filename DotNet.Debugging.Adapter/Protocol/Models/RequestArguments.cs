using System.Text.Json.Serialization;

namespace DotNet.Debugging.Protocol.Models;

public abstract class RequestArguments {
    [JsonIgnore] public string Command { get; }

    protected RequestArguments(string command) {
        Command = command;
    }
}
