using DotNet.Debugging.Adapter.Extensions;
using DotNet.Debugging.Engine.Models;
using DotNet.Debugging.Protocol;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private GotoTargetsResponse HandleGotoTargetsRequest(GotoTargetsArguments arguments) {
        var targetId = gotoHandles.Create(new SourceLocation(arguments.Source.Path ?? string.Empty, arguments.Line, arguments.Column ?? 0, arguments.Line, 0));
        return arguments.ToJumpToCursorTarget(targetId);
    }
    private GotoResponse HandleGotoRequest(GotoArguments arguments) {
        return Invoke(() => {
            var target = gotoHandles.Get(arguments.TargetId);
            if (target == null)
                throw new ProtocolException("GotoTarget not found");

            InvokeDebugger(() => session.SetNextStatement(arguments.ThreadId, target.FilePath, target.Line));
            Protocol.SendEvent(new StoppedEvent {
                Reason = StoppedReason.Goto,
                ThreadId = arguments.ThreadId,
                AllThreadsStopped = true,
            });
            return new GotoResponse();
        });
    }
}