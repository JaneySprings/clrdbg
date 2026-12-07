using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private CompletionsResponse HandleCompletionsRequest(CompletionsArguments arguments) {
        // skip
        return new CompletionsResponse();
    }
}
