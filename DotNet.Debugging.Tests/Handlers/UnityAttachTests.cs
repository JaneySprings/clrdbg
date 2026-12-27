using System.Text.Json.Nodes;
using DotNet.Debugging.Protocol;
using DotNet.Debugging.Protocol.Models;
using NUnit.Framework;

namespace DotNet.Debugging.Tests;

// The program stands in for the Unity editor, the sandbox for the 'Library' folder of its project
public class UnityAttachTests : BaseDebugTestFixture {
    private string EditorInstancePath => Path.Combine(SandboxDirectory, "Library", "EditorInstance.json");

    public UnityAttachTests() : base(nameof(UnityAttachTests)) { }

    // The test moves the PDB out of the build output, a reused sandbox would be left without one
    protected override bool ReuseSandbox => false;

    protected override string CreateProgramFileContent() {
        return """
        while (true) {
            Console.WriteLine("tick"); // marker:tick
            Thread.Sleep(50);
        }
        """;
    }

    [Test]
    public void EditorIsFoundThroughItsInstanceFileTest() {
        var symbolsDirectory = Path.Combine(SandboxDirectory, "Library", "ScriptAssemblies");
        Directory.CreateDirectory(symbolsDirectory);
        var pdbPath = Path.ChangeExtension(ProgramPath, ".pdb");
        File.Move(pdbPath, Path.Combine(symbolsDirectory, Path.GetFileName(pdbPath)), true);

        using var editor = StartDebuggee();
        File.WriteAllText(EditorInstancePath, $$"""{ "process_id" : {{editor.Id}}, "version" : "7000.0.0b2" }""");

        AttachUnity(EditorInstancePath);
        SetBreakpoints(GetMarkerLine("marker:tick"));
        ConfigurationDone();

        var stopped = WaitForEvent<StoppedEvent>();
        Assert.That(stopped.Reason, Is.EqualTo(StoppedReason.Breakpoint));
    }

    [Test]
    public void ClosedEditorIsReportedTest() {
        var missingInstancePath = Path.Combine(SandboxDirectory, "Closed", "EditorInstance.json");

        var error = Assert.Throws<ProtocolException>(() => AttachUnity(missingInstancePath));
        Assert.That(error?.Message, Does.Contain(missingInstancePath));
    }

    private void AttachUnity(string editorInstancePath) {
        var configuration = new JsonObject {
            ["unityDebuggerOptions"] = new JsonObject { ["editorInstancePath"] = editorInstancePath },
        };
        Host.SendRequestSync(new AttachArguments() { ConfigurationProperties = ToConfigurationProperties(configuration) });
    }
}
