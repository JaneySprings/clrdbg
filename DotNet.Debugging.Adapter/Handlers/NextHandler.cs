using DotNet.Debugging.Engine.Enums;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private NextResponse HandleNextRequest(NextArguments arguments) {
        return Invoke(() => {
            InvokeDebugger(() => session.StepAsync(arguments.ThreadId, StepKind.Over));
            return new NextResponse();
        });
    }
}