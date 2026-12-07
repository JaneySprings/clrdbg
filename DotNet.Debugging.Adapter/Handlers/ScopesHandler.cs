using DotNet.Debugging.Protocol.Models;
using DebugProtocol = DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private ScopesResponse HandleScopesRequest(ScopesArguments arguments) {
        return Invoke(() => {
            var localsReference = InvokeDebugger(() => session.GetLocalsReference(arguments.FrameId));
            var scopes = new List<DebugProtocol.Scope>();
            if (localsReference != 0) {
                scopes.Add(new DebugProtocol.Scope() {
                    Name = "Locals",
                    PresentationHint = DebugProtocol.ScopePresentationHint.Locals,
                    VariablesReference = localsReference,
                });
            }
            return new ScopesResponse { Scopes = scopes };
        });
    }
}