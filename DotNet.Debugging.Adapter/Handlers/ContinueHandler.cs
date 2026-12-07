using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private ContinueResponse HandleContinueRequest(ContinueArguments arguments) {
        return Invoke(() => {
            InvokeDebugger(() => session.Continue());
            return new ContinueResponse() { AllThreadsContinued = true };
        });
    }
}