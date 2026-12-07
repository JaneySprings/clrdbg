using DotNet.Debugging.Engine.Enums;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private StepOutResponse HandleStepOutRequest(StepOutArguments arguments) {
        return Invoke(() => {
            InvokeDebugger(() => session.StepAsync(arguments.ThreadId, StepKind.Out));
            return new StepOutResponse();
        });
    }
}