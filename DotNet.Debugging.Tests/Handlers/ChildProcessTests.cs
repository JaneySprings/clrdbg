using System.Text.Json.Nodes;
using DotNet.Debugging.Adapter;
using DotNet.Debugging.Adapter.Terminal;
using DotNet.Debugging.Protocol.Models;
using NUnit.Framework;

namespace DotNet.Debugging.Tests;

// The debugger creates the debuggee suspended and puts nothing into its environment, so a process the debuggee starts
// is an ordinary one: it runs and exits, and a variable of the launch configuration reaches it as it was given. A
// runtime held at startup through a variable of the environment would be inherited by a managed child, which would
// then wait for a debugger of its own and hang the debuggee the moment it waits for that child
public class ChildProcessTests : BaseDebugTestFixture {
    public ChildProcessTests() : base(nameof(ChildProcessTests)) { }

    // The result travels through a file rather than the debuggee's output: a debuggee launched in a terminal
    // prints to the terminal, and only a launched one has its streams redirected into the adapter
    private string ResultPath => Path.Combine(Path.GetDirectoryName(ProgramPath)!, "child.result");

    protected override string CreateProgramFileContent() {
        return """
        using System.Diagnostics;
        using System.Reflection;

        // The debuggee starts itself again: what reproduces the hang is a child process with a runtime of its own
        if (args.Length > 0 && args[0] == "child") {
            var suspend = Environment.GetEnvironmentVariable("DOTNET_DefaultDiagnosticPortSuspend");
            Console.WriteLine($"child ran, suspend={suspend ?? "none"}");
            return;
        }

        var startInfo = new ProcessStartInfo(Environment.ProcessPath!) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        startInfo.ArgumentList.Add("child");

        var child = Process.Start(startInfo)!;
        var childOutput = child.StandardOutput.ReadToEndAsync();
        _ = child.StandardError.ReadToEndAsync();
        var exited = child.WaitForExit(20000);
        File.WriteAllText(
            Path.Combine(AppContext.BaseDirectory, "child.result"),
            exited ? $"exited: {childOutput.Result.Trim()}" : "the child never exited");
        if (!exited)
            child.Kill(entireProcessTree: true);
        Console.WriteLine("done"); // marker:end
        """;
    }

    [SetUp]
    public void DeleteResult() {
        File.Delete(ResultPath);
    }

    [Test]
    public void ChildProcessOfALaunchedDebuggeeRunsTest() {
        Launch();
        ConfigurationDone();

        Assert.That(WaitForResult(), Is.EqualTo("exited: child ran, suspend=none"));
        WaitForEvent<TerminatedEvent>();
    }

    // Both terminal kinds are started by the same terminal host, the test stands in for the client's terminal either way
    [TestCase("integratedTerminal")]
    [TestCase("externalTerminal")]
    public void ChildProcessOfATerminalDebuggeeRunsTest(string console) {
        Host.AddRequestHandler<RunInTerminalArguments, RunInTerminalResponse>(runInTerminal => {
            var connection = runInTerminal.Args.FirstOrDefault(it => it.StartsWith(Program.ConnectionOption, StringComparison.Ordinal));
            Assert.That(connection, Is.Not.Null, "The runInTerminal request names no '--connection' pipe");
            Task.Run(() => TerminalHost.Run(connection!.Substring(Program.ConnectionOption.Length)));
            return new RunInTerminalResponse();
        });

        Launch(properties: new JsonObject { ["console"] = console });
        ConfigurationDone();

        Assert.That(WaitForResult(), Is.EqualTo("exited: child ran, suspend=none"));
    }

    // A value the launch configuration itself sets is the user's: it is handed on to the child rather than removed
    [Test]
    public void ConfiguredSuspendVariableReachesTheChildTest() {
        var environment = new JsonObject();
        environment["DOTNET_DefaultDiagnosticPortSuspend"] = "0";
        Launch(properties: new JsonObject { ["env"] = environment });
        ConfigurationDone();

        Assert.That(WaitForResult(), Is.EqualTo("exited: child ran, suspend=0"));
        WaitForEvent<TerminatedEvent>();
    }

    // The debuggee gives up on its child after 20 seconds and reports that instead, so the wait outlasts it:
    // a failure then names what went wrong rather than timing out
    private string WaitForResult(int timeoutMs = 40000) {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline) {
            if (File.Exists(ResultPath))
                return File.ReadAllText(ResultPath).Trim();
            System.Threading.Thread.Sleep(100);
        }
        throw new TimeoutException("The debuggee reported nothing about its child process");
    }
}
