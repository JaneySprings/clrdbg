using System.Diagnostics;
using System.Text.Json;
using DotNet.Debugging.Common.Extensions;
using DotNet.Debugging.Protocol;

namespace DotNet.Debugging.Adapter;

public class AttachConfiguration : BaseConfiguration {
    public int ProcessId { get; }
    public string? ProcessName { get; private set; }
    public UnityDebuggerOptions? UnityOptions { get; }

    public AttachConfiguration(Dictionary<string, JsonElement> properties) : base(properties) {
        ProcessId = properties.TryGetValue("processId").ToValue<int>();
        ProcessName = properties.TryGetValue("processId").ToClass<string>();
        UnityOptions = properties.TryGetValue("unityDebuggerOptions").ToClass<UnityDebuggerOptions>();

        if (!string.IsNullOrEmpty(UnityOptions?.EditorInstancePath))
            UnityOptions.EditorInstancePath = UnityOptions.EditorInstancePath.ToPlatformPath();
    }

    public override IDebugAgent CreateDebugAgent(DebugSession debugSession) {
        if (PipeTransport != null)
            return new PipeTransportDebugAgent(this, debugSession);
        if (UnityOptions != null)
            return new UnityDebugAgent(this, debugSession);
        return new AttachDebugAgent(this, debugSession);
    }
    public override string GetApplicationName() {
        if (UnityOptions != null)
            return $"Unity ({UnityOptions.EditorInstance?.Version})";
        if (string.IsNullOrEmpty(ProcessName))
            ProcessName = SafeExtensions.Invoke("dotnet", () => System.Diagnostics.Process.GetProcessById(ProcessId).ProcessName);
        return ProcessName;
    }
    public override void VerifyMissingProperties() {
        if (UnityOptions != null) {
            if (!File.Exists(UnityOptions.EditorInstancePath))
                throw new ArgumentException(string.Format(Resources.MsgUnityEditorNotFound, UnityOptions.EditorInstancePath));
            return;
        }
        if (string.IsNullOrEmpty(ProcessName) && ProcessId <= 0)
            throw new ArgumentException(Resources.MsgMissingProcess);
    }

    public int GetProcessId() {
        if (UnityOptions?.EditorInstancePath != null) {
            UnityOptions.EditorInstance = SafeExtensions.Invoke(() => JsonSerializer.Deserialize<UnityEditorInstance>(File.ReadAllText(UnityOptions.EditorInstancePath), ProtocolSerializer.Options));
            if (UnityOptions.EditorInstance == null)
                throw new ProtocolException(string.Format(Resources.MsgInvalidUnityEditorInstance, UnityOptions.EditorInstancePath));
            return UnityOptions.EditorInstance.ProcessId;
        }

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