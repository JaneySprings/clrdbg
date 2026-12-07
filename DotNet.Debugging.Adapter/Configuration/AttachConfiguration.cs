using System.Diagnostics;
using System.Text.Json;
using DotNet.Debugging.Common.Extensions;
using DotNet.Debugging.Protocol;

namespace DotNet.Debugging.Adapter;

public class AttachConfiguration : BaseConfiguration {
    public int ProcessId { get; }
    public string? ProcessName { get; private set; }

    public AttachConfiguration(Dictionary<string, JsonElement> properties) : base(properties) {
        ProcessId = properties.TryGetValue("processId").ToValue<int>();
        ProcessName = properties.TryGetValue("processId").ToClass<string>();
    }

    public override IDebugAgent CreateDebugAgent(DebugSession debugSession) {
        if (PipeTransport != null)
            return new PipeTransportDebugAgent(this, debugSession);
        return new AttachDebugAgent(this, debugSession);
    }
    public override string GetApplicationName() {
        if (string.IsNullOrEmpty(ProcessName))
            ProcessName = SafeExtensions.Invoke("dotnet", () => System.Diagnostics.Process.GetProcessById(ProcessId).ProcessName);
        return ProcessName;
    }
    public override void VerifyMissingProperties() {
        if (string.IsNullOrEmpty(ProcessName) && ProcessId <= 0)
            throw new ArgumentException(Resources.MsgMissingProcess);
    }

    public int GetProcessId() {
        if (ProcessId > 0)
            return ProcessId;

        ArgumentNullException.ThrowIfNullOrEmpty(ProcessName);
        var processes = Process.GetProcessesByName(ProcessName);
        if (processes == null || processes.Length == 0)
            throw new ProtocolException(Resources.MsgNoRunningProcesses);
        if (processes.Length > 1)
            throw new ProtocolException(Resources.MsgMultipleProcesses);

        return processes[0].Id;
    }
}