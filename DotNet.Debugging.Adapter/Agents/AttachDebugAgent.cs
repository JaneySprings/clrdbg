using DotNet.Debugging.Engine;

namespace DotNet.Debugging.Adapter;

public class AttachDebugAgent : BaseDebugAgent<AttachConfiguration> {
    public AttachDebugAgent(AttachConfiguration configuration, DebugSession debugSession) : base(configuration, debugSession) { }

    public override Task ConnectAsync(ManagedDebugger debugger) {
        debugger.Attach(Configuration.GetProcessId());
        return Task.CompletedTask;
    }
}