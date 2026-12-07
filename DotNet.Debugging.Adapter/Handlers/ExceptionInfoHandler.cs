using DotNet.Debugging.Adapter.Extensions;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private ExceptionInfoResponse HandleExceptionInfoRequest(ExceptionInfoArguments arguments) {
        return Invoke(() => {
            var exception = InvokeDebugger(() => session.GetExceptionInfoAsync(arguments.ThreadId));
            return exception.ToExceptionInfoResponse();
        });
    }
}