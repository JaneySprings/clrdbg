using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private InitializeResponse HandleInitializeRequest(InitializeArguments arguments) {
        return new InitializeResponse() {
            SupportsConfigurationDoneRequest = true,
            SupportsTerminateRequest = true,
            SupportTerminateDebuggee = true,
            SupportsEvaluateForHovers = true,
            SupportsExceptionInfoRequest = true,
            SupportsConditionalBreakpoints = true,
            SupportsHitConditionalBreakpoints = true,
            SupportsFunctionBreakpoints = true,
            SupportsLogPoints = true,
            SupportsExceptionFilterOptions = true,
            SupportsSetVariable = true,
            SupportsGotoTargetsRequest = true,
            ExceptionBreakpointFilters = new List<ExceptionBreakpointsFilter> {
                ExceptionsFilter.AllExceptions,
                ExceptionsFilter.UserUnhandledExceptions
            }
        };
    }
}