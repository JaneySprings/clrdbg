using System.Diagnostics;
using DotNet.Debugging.Common;
using DotNet.Debugging.Common.Extensions;
using DotNet.Debugging.Engine;
using DotNet.Debugging.Protocol;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public class PipeTransportDebugAgent : BaseDebugAgent<BaseConfiguration> {
    private readonly List<ProtocolMessage> clientRequests;
    private ProtocolEndpoint? pipeDebugger;
    private ConfigurationArguments? arguments;

    public PipeTransportDebugAgent(BaseConfiguration configuration, DebugSession debugSession) : base(configuration, debugSession) {
        clientRequests = new List<ProtocolMessage>();
    }

    public override Task ConnectAsync(ManagedDebugger debugger) {
        ArgumentNullException.ThrowIfNull(arguments);

        var pipeProgram = StartPipeProgram();
        pipeProgram.AddFinalizer(() => Protocol.SendEvent(new TerminatedEvent()));
        Disposables.Add(() => pipeProgram.Terminate(entireProcessTree: true));

        pipeDebugger = new ProtocolEndpoint(pipeProgram.StandardOutput.BaseStream, pipeProgram.StandardInput.BaseStream);
        pipeDebugger.OnEventReceived(SendEvent);
        _ = pipeDebugger.RunAsync();

        pipeDebugger.SendRequestSync(new InitializeArguments());
        pipeDebugger.SendRequestSync(arguments);
        clientRequests.ForEach(pipeDebugger.SendRequestSync);
        return Task.CompletedTask;
    }
    public void SetConfigurationArguments(ConfigurationArguments configurationArguments) {
        arguments = configurationArguments; // TODO: clone?
        arguments.ConfigurationProperties.Remove("pipeTransport");
        arguments.ConfigurationProperties.Remove("console");
    }
    public bool TrySendRequest(ProtocolMessage request) {
        if (pipeDebugger == null)
            clientRequests.Add(request);
        if (pipeDebugger == null || !pipeDebugger.IsRunning)
            return false;

        pipeDebugger.SendRequest(request, response => Protocol.SendResponse(request, response));
        return true;
    }

    private Process StartPipeProgram() {
        ArgumentNullException.ThrowIfNull(Configuration.PipeTransport);

        var startInfo = new ProcessStartInfo(Configuration.PipeTransport.Program.ToPlatformPath()) {
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        Configuration.PipeTransport.Arguments?.ForEach(it => startInfo.ArgumentList.Add(it));
        Configuration.PipeTransport.EnvironmentVariables?.ForEach(it => startInfo.Environment[it.Key] = it.Value);

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The process could not be started");
        process.ErrorDataReceived += (_, args) => {
            if (!string.IsNullOrEmpty(args.Data))
                ProcessLogger.OnErrorDataReceived(args.Data);
        };
        process.BeginErrorReadLine();
        return process;
    }
    private void SendEvent(ProtocolMessage debugEvent) {
        if (debugEvent.Event != Events.Initialized)
            Protocol.SendEvent(debugEvent);
    }
}
