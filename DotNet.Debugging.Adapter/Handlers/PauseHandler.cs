using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private PauseResponse HandlePauseRequest(PauseArguments arguments) {
        return Invoke(() => {
            InvokeDebugger(() => session.Pause(arguments.ThreadId));
            return new PauseResponse();
        });
    }
}