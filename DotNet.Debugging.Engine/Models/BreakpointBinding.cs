using DotNet.Debugging.CorApi;
using DotNet.Debugging.Engine.Enums;

namespace DotNet.Debugging.Engine.Models;

// A breakpoint's runtime breakpoint at one IL location, shared with every other breakpoint bound there
internal class BreakpointBinding {
    public ICorDebugFunctionBreakpoint CorBreakpoint { get; }
    public ICorDebugModule Module { get; }
    public int MethodToken { get; }
    public int ILOffset { get; }
    public SourceLocation Location { get; }
    public DocumentMatchKind MatchKind { get; }

    public BreakpointBinding(ICorDebugFunctionBreakpoint corBreakpoint, ICorDebugModule module, ResolvedBreakpoint resolved) {
        CorBreakpoint = corBreakpoint;
        Module = module;
        MethodToken = resolved.MethodToken;
        ILOffset = resolved.ILOffset;
        Location = resolved.Location;
        MatchKind = resolved.MatchKind;
    }

    public bool IsAt(ICorDebugModule module, int methodToken, int ilOffset) {
        return Module == module && MethodToken == methodToken && ILOffset == ilOffset;
    }
}
