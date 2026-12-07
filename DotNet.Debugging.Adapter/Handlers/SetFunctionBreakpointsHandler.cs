using DotNet.Debugging.Adapter.Extensions;
using DotNet.Debugging.Engine.Models;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private SetFunctionBreakpointsResponse HandleSetFunctionBreakpointsRequest(SetFunctionBreakpointsArguments arguments) {
        return Invoke(() => {
            var requests = (arguments.Breakpoints ?? new List<FunctionBreakpoint>()).Select(it => new FunctionBreakpointRequest(it.Name) {
                Condition = it.Condition,
                HitCondition = it.HitCondition,
            }).ToList();

            var breakpoints = InvokeDebugger(() => session.SetFunctionBreakpoints(requests));
            return new SetFunctionBreakpointsResponse { Breakpoints = breakpoints.Select(it => it.ToBreakpoint(sourceLinkResolver, session)).ToList() };
        });
    }
}