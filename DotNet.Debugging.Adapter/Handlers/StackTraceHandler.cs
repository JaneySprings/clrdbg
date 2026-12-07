using DotNet.Debugging.Adapter.Extensions;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private StackTraceResponse HandleStackTraceRequest(StackTraceArguments arguments) {
        return Invoke(() => {
            var frames = InvokeDebugger(() => session.GetStackFrames(arguments.ThreadId));
            var stackFrames = frames
                .Skip(arguments.StartFrame ?? 0)
                .Take(arguments.Levels ?? int.MaxValue)
                .Select(it => it.ToStackFrame(sourceLinkResolver, session))
                .ToList();

            return new StackTraceResponse { StackFrames = stackFrames, TotalFrames = frames.Count };
        });
    }
}