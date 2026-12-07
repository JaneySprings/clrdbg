using DotNet.Debugging.Engine.Enums;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private StepInResponse HandleStepInRequest(StepInArguments arguments) {
        return Invoke(() => {
            InvokeDebugger(() => session.StepAsync(arguments.ThreadId, StepKind.Into));
            return new StepInResponse();
        });
    }
}