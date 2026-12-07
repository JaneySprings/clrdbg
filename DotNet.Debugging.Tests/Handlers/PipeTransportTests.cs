using System.Text.Json.Nodes;
using DotNet.Debugging.Adapter;
using DotNet.Debugging.Protocol;
using DotNet.Debugging.Protocol.Models;
using NUnit.Framework;

namespace DotNet.Debugging.Tests;

public class PipeTransportTests : BaseDebugTestFixture {
    public PipeTransportTests() : base(nameof(PipeTransportTests)) { }

    protected override string CreateProgramFileContent() {
        return """
        var origin = Environment.GetEnvironmentVariable("PIPE_ORIGIN") ?? "none";
        while (true) {
            Console.WriteLine($"tick {origin}"); // marker:tick
            Console.Out.Flush();
            Thread.Sleep(50);
        }
        """;
    }
    // The pipe program is the adapter itself, started a second time. The environment given to the pipe program
    // reaches only a debuggee that the debugger behind the pipe has started, which tells the two debuggers apart.
    [Test]
    public void LaunchWithPipeTransportIsDebuggedBehindThePipeTest() {
        var threadId = LaunchToMarker("marker:tick", properties: new JsonObject {
            ["pipeTransport"] = CreatePipeTransport("dotnet"),
        });

        Assert.That(GetTopStackFrame(threadId).Line, Is.EqualTo(GetMarkerLine("marker:tick")));
        Assert.That(Evaluate("origin", threadId).Result, Is.EqualTo("\"behind the pipe\""));

        Continue(threadId);
        WaitForStopped(StoppedReason.Breakpoint);
    }

    [Test]
    public void LaunchWithoutPipeTransportIsDebuggedHereTest() {
        var threadId = LaunchToMarker("marker:tick");

        Assert.That(Evaluate("origin", threadId).Result, Is.EqualTo("\"none\""));
    }

    [Test]
    public void AttachWithPipeTransportStopsAtBreakpointTest() {
        using var debuggee = StartDebuggee();

        Host.SendRequestSync(CreateAttachArguments(debuggee.Id, CreatePipeTransport("dotnet")));
        SetBreakpoints(GetMarkerLine("marker:tick"));
        ConfigurationDone();

        var stopped = WaitForStopped(StoppedReason.Breakpoint);
        Assert.That(GetTopStackFrame(stopped.ThreadId!.Value).Line, Is.EqualTo(GetMarkerLine("marker:tick")));
    }

    // A pipe program that cannot be started fails the request that starts the debugging. The process is running
    // and could be attached to from here, so the failure also shows that an attach goes through the pipe.
    [Test]
    public void AttachFailsWhenThePipeProgramCannotStartTest() {
        using var debuggee = StartDebuggee();
        var pipeProgram = Path.Combine(ProjectDirectory, "missing-pipe-program");
        Host.SendRequestSync(CreateAttachArguments(debuggee.Id, CreatePipeTransport(pipeProgram)));

        var failure = Assert.Throws<ProtocolException>(ConfigurationDone);

        Assert.That(failure!.Message, Does.Contain("missing-pipe-program"));
    }

    // The pipe program starts, but there is no debugger for it to run: it exits before it has answered anything.
    // What it says about that reaches the client, which is back with the session of this process afterwards.
    [Test]
    public void LaunchFailsWhenThePipeProgramExitsTest() {
        var pipeTransport = CreatePipeTransport("dotnet", Path.Combine(ProjectDirectory, "missing-debugger.dll"));
        Launch(properties: new JsonObject { ["pipeTransport"] = pipeTransport });

        Assert.Throws<ProtocolException>(ConfigurationDone);

        WaitForEvent<OutputEvent>(it => it.Category == OutputCategory.Stderr && it.Output.Contains("missing-debugger.dll"));
        Assert.That(SetBreakpoints(GetMarkerLine("marker:tick")), Has.Count.EqualTo(1));
    }

    // The adapter next to the tests has no runtime of its own: the pipe program runs it on the runtime of the tests
    private static JsonObject CreatePipeTransport(string pipeProgram, string? debuggerPath = null) {
        var testAssemblyPath = typeof(PipeTransportTests).Assembly.Location;
        return new JsonObject {
            ["pipeProgram"] = pipeProgram,
            ["pipeArgs"] = new JsonArray(
                "exec",
                "--runtimeconfig", Path.ChangeExtension(testAssemblyPath, ".runtimeconfig.json"),
                "--depsfile", Path.ChangeExtension(testAssemblyPath, ".deps.json"),
                debuggerPath ?? typeof(DebugSession).Assembly.Location),
            ["pipeEnv"] = new JsonObject { ["PIPE_ORIGIN"] = "behind the pipe" },
        };
    }
    private static AttachArguments CreateAttachArguments(int processId, JsonObject pipeTransport) {
        var configuration = new JsonObject {
            ["processId"] = processId,
            ["pipeTransport"] = pipeTransport,
        };
        return new AttachArguments() { ConfigurationProperties = ToConfigurationProperties(configuration) };
    }
}
