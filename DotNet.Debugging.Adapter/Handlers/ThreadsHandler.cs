using DotNet.Debugging.Adapter.Extensions;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private ThreadsResponse HandleThreadsRequest(ThreadsArguments arguments) {
        return Invoke(() => {
            var threads = InvokeDebugger(() => session.GetThreads());
            return new ThreadsResponse { Threads = threads.Select(it => it.ToThread()).ToList() };
        });
    }
}