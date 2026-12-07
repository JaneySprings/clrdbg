using DotNet.Debugging.Protocol;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private SourceResponse HandleSourceRequest(SourceArguments arguments) {
        return Invoke(() => {
            var sourceReference = arguments.Source?.SourceReference ?? arguments.SourceReference;
            var content = sourceLinkResolver.GetSourceContent(sourceReference);
            if (content == null)
                throw new ProtocolException("No source available");

            return new SourceResponse { Content = content };
        });
    }
}