using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotNet.Debugging.Adapter;
using DotNet.Debugging.Protocol;
using DotNet.Debugging.Protocol.Models;
using NUnit.Framework;
using DapExceptionFilterOptions = DotNet.Debugging.Protocol.Models.ExceptionFilterOptions;

namespace DotNet.Debugging.Tests;

[TestFixture]
public abstract class BaseDebugTestFixture {
    protected string SandboxDirectory { get; init; }
    protected string ProjectName { get; init; }

    protected string ProjectDirectory { get; private set; } = null!;
    protected string ProgramFilePath { get; private set; } = null!;
    protected string ProgramPath { get; private set; } = null!;

    protected ProtocolEndpoint Host { get; private set; } = null!;
    // What the adapter answered to 'initialize'
    protected InitializeResponse Capabilities { get; private set; } = null!;

    private AnonymousPipeServerStream hostInput = null!;
    private AnonymousPipeServerStream hostOutput = null!;
    private AnonymousPipeClientStream adapterInput = null!;
    private AnonymousPipeClientStream adapterOutput = null!;
    private BlockingCollection<DebugEvent> eventQueue = null!;
    private ConcurrentQueue<DebugEvent> receivedEvents = null!;

    protected IReadOnlyCollection<DebugEvent> ReceivedEvents => receivedEvents;

    protected BaseDebugTestFixture(string name) {
        ProjectName = name;
        SandboxDirectory = Path.Combine(AppContext.BaseDirectory, "Sandbox");
    }

    // A fixture that mutates the build output (e.g. moves the PDB away) opts out and builds fresh every run
    protected virtual bool ReuseSandbox => true;

    protected abstract string CreateProgramFileContent();
    // Additional files the debuggee project needs, written before it is built
    protected virtual void CreateProjectFiles(string projectDirectory) { }
    protected virtual string CreateProjectFileContent() {
        return """
        <Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
                <RollForward>major</RollForward>
                <NoWarn>$(NoWarn);CS0414;CS0169;CS0219</NoWarn>
            </PropertyGroup>
        </Project>
        """;
    }

    [OneTimeSetUp]
    public void GlobalSetup() {
        ProjectDirectory = Path.Combine(SandboxDirectory, ProjectName);
        Directory.CreateDirectory(ProjectDirectory);
        ProgramFilePath = Path.Combine(ProjectDirectory, "Program.cs");
        ProgramPath = Path.Combine(ProjectDirectory, "bin", "Debug", "net10.0", $"{ProjectName}.dll");
        File.WriteAllText(Path.Combine(ProjectDirectory, $"{ProjectName}.csproj"), CreateProjectFileContent());
        File.WriteAllText(ProgramFilePath, CreateProgramFileContent());
        CreateProjectFiles(ProjectDirectory);

        // The sandboxes are kept between runs: a full run builds ~25 debuggee projects, an unchanged one
        // is reused instead of rebuilt. The stamp holds the hash of every source file of the project
        var stampPath = Path.Combine(ProjectDirectory, "sandbox.stamp");
        var fingerprint = ComputeSandboxFingerprint();
        if (ReuseSandbox && File.Exists(ProgramPath) && File.Exists(stampPath) && File.ReadAllText(stampPath) == fingerprint)
            return;

        var buildProcess = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet", "build -c Debug -nologo") {
            WorkingDirectory = ProjectDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        Assert.That(buildProcess, Is.Not.Null);
        // Both streams are drained, a full stderr pipe would block the build
        var buildErrors = buildProcess!.StandardError.ReadToEndAsync();
        var buildOutput = buildProcess.StandardOutput.ReadToEnd();
        buildProcess.WaitForExit();
        Assert.That(buildProcess.ExitCode, Is.EqualTo(0), $"Failed to build the debuggee:{Environment.NewLine}{buildOutput}{buildErrors.Result}");
        Assert.That(File.Exists(ProgramPath), $"Debuggee assembly not found: {ProgramPath}");
        File.WriteAllText(stampPath, fingerprint);
    }

    private string ComputeSandboxFingerprint() {
        var content = new StringBuilder();
        foreach (var filePath in Directory.EnumerateFiles(ProjectDirectory, "*", SearchOption.AllDirectories).OrderBy(it => it, StringComparer.Ordinal)) {
            var relativePath = Path.GetRelativePath(ProjectDirectory, filePath);
            if (relativePath.StartsWith("bin") || relativePath.StartsWith("obj") || relativePath == "sandbox.stamp")
                continue;
            content.Append(relativePath).Append('|').Append(File.ReadAllText(filePath)).Append('|');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString())));
    }

    [SetUp]
    public void SetUp() {
        eventQueue = new BlockingCollection<DebugEvent>();
        receivedEvents = new ConcurrentQueue<DebugEvent>();

        hostInput = new AnonymousPipeServerStream(PipeDirection.Out);
        adapterInput = new AnonymousPipeClientStream(PipeDirection.In, hostInput.ClientSafePipeHandle);
        hostOutput = new AnonymousPipeServerStream(PipeDirection.In);
        adapterOutput = new AnonymousPipeClientStream(PipeDirection.Out, hostOutput.ClientSafePipeHandle);

        var debugSession = new DebugSession(adapterInput, adapterOutput);
        _ = debugSession.Protocol.RunAsync();

        Host = new ProtocolEndpoint(hostOutput, hostInput);
        Host.AddEventHandler<InitializedEvent>(OnEventReceived);
        Host.AddEventHandler<StoppedEvent>(OnEventReceived);
        Host.AddEventHandler<OutputEvent>(OnEventReceived);
        Host.AddEventHandler<ThreadEvent>(OnEventReceived);
        Host.AddEventHandler<ModuleEvent>(OnEventReceived);
        Host.AddEventHandler<BreakpointEvent>(OnEventReceived);
        Host.AddEventHandler<ProcessEvent>(OnEventReceived);
        Host.AddEventHandler<ExitedEvent>(OnEventReceived);
        Host.AddEventHandler<TerminatedEvent>(OnEventReceived);
        _ = Host.RunAsync();
        Capabilities = Host.SendRequestSync<InitializeResponse>(new InitializeArguments() {
            AdapterID = "meteor-v2",
            LinesStartAt1 = true,
            ColumnsStartAt1 = true,
        });
    }

    [TearDown]
    public void TearDown() {
        // A session the test already disconnected answers no further requests, so the wait is bounded
        var disconnect = Task.Run(() => {
            try {
                Host.SendRequestSync(new DisconnectArguments() { TerminateDebuggee = true });
            }
            catch { /* the session may be terminated already */ }
        });
        disconnect.Wait(TimeSpan.FromSeconds(10));
        try {
            Host.Stop();
        }
        catch { /* best effort */ }

        hostInput.Dispose();
        hostOutput.Dispose();
        adapterInput.Dispose();
        adapterOutput.Dispose();
        eventQueue.Dispose();
    }

    private void OnEventReceived(DebugEvent debugEvent) {
        receivedEvents.Enqueue(debugEvent);
        try {
            eventQueue.Add(debugEvent);
        }
        catch (ObjectDisposedException) {
            // Events may still arrive while the session is being torn down
        }
    }

    // Launches the program. 'properties' are added to the launch configuration.
    protected void Launch(bool stopAtEntry = false, bool justMyCode = true, JsonObject? properties = null) {
        var configuration = new JsonObject {
            ["program"] = ProgramPath,
            ["stopAtEntry"] = stopAtEntry,
            ["justMyCode"] = justMyCode,
        };
        // A node belongs to one object only, so the ones of the caller are copied
        foreach (var (key, value) in properties ?? new JsonObject())
            configuration[key] = value?.DeepClone();

        Host.SendRequestSync(new LaunchArguments() { ConfigurationProperties = ToConfigurationProperties(configuration) });
    }
    // Attaches to a process started outside the debugger. The attach itself is deferred until
    // 'ConfigurationDone', the same as a launch.
    protected void Attach(int processId, bool justMyCode = true) {
        var configuration = new JsonObject {
            ["processId"] = processId,
            ["justMyCode"] = justMyCode,
        };
        Host.SendRequestSync(new AttachArguments() { ConfigurationProperties = ToConfigurationProperties(configuration) });
    }
    protected static Dictionary<string, JsonElement> ToConfigurationProperties(JsonObject configuration) {
        return configuration.Deserialize<Dictionary<string, JsonElement>>()!;
    }
    // Starts the debuggee outside the debugger, for the attach tests, and counts what it prints. Only
    // a launched program has its streams redirected into the adapter, so an attached one's output
    // arrives here rather than as OutputEvents - which is what lets a test tell a process that is
    // really suspended from one that is only reported as such.
    protected Debuggee StartDebuggee() {
        var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("dotnet", ProgramPath) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        Assert.That(process, Is.Not.Null);

        var debuggee = new Debuggee(process!);
        debuggee.BeginReading();
        return debuggee;
    }

    protected sealed class Debuggee : IDisposable {
        private readonly System.Diagnostics.Process process;
        private int printedLines;

        public Debuggee(System.Diagnostics.Process process) {
            this.process = process;
        }

        public int Id => process.Id;
        public int PrintedLines => System.Threading.Volatile.Read(ref printedLines);

        public void BeginReading() {
            // Drained continuously: a full pipe would block the debuggee, which looks exactly like a
            // process suspended by the debugger
            process.OutputDataReceived += (_, args) => {
                if (args.Data != null)
                    System.Threading.Interlocked.Increment(ref printedLines);
            };
            process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (PrintedLines == 0) {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("The debuggee printed nothing, so it never got going");
                System.Threading.Thread.Sleep(25);
            }
        }

        // How many lines the debuggee printed during the given window. Zero means suspended.
        public int CountPrintedDuring(TimeSpan window) {
            var before = PrintedLines;
            System.Threading.Thread.Sleep(window);
            return PrintedLines - before;
        }

        public void Dispose() {
            try {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            catch { /* already gone */ }
            finally {
                process.Dispose();
            }
        }
    }

    protected List<Breakpoint> SetBreakpoints(params SourceBreakpoint[] breakpoints) {
        var response = Host.SendRequestSync<SetBreakpointsResponse>(new SetBreakpointsArguments() {
            Source = new Source() { Path = ProgramFilePath },
            Breakpoints = breakpoints.ToList(),
        });
        return response.Breakpoints;
    }
    protected List<Breakpoint> SetBreakpoints(params int[] lines) {
        return SetBreakpoints(lines.Select(line => new SourceBreakpoint() { Line = line }).ToArray());
    }
    protected List<Breakpoint> SetExceptionBreakpoints(string[] filters, params (string FilterId, string? Condition)[] filterOptions) {
        var response = Host.SendRequestSync<SetExceptionBreakpointsResponse>(new SetExceptionBreakpointsArguments() {
            Filters = filters.ToList(),
            FilterOptions = filterOptions.Select(it => new DapExceptionFilterOptions() {
                FilterId = it.FilterId,
                Condition = it.Condition,
            }).ToList(),
        });
        return response.Breakpoints ?? new List<Breakpoint>();
    }
    protected void ConfigurationDone() {
        Host.SendRequestSync(new ConfigurationDoneArguments());
    }
    protected void Continue(int threadId) {
        Host.SendRequestSync(new ContinueArguments() { ThreadId = threadId });
    }

    // Launches the program with a breakpoint at the marker line and returns the stopped thread.
    protected int LaunchToMarker(string marker = "marker:stop", bool justMyCode = true, JsonObject? properties = null) {
        Launch(justMyCode: justMyCode, properties: properties);
        SetBreakpoints(GetMarkerLine(marker));
        ConfigurationDone();
        var stopped = WaitForStopped(StoppedReason.Breakpoint);
        return stopped.ThreadId!.Value;
    }
    // Launches with the given exception filters active, the way a client ticks the checkboxes.
    protected void LaunchWithExceptionFilters(params string[] filters) {
        Launch();
        SetExceptionBreakpoints(filters, filters.Select(it => (it, (string?)null)).ToArray());
        ConfigurationDone();
    }

    protected StackFrame StepIn(int threadId) {
        Host.SendRequestSync(new StepInArguments() { ThreadId = threadId });
        var stopped = WaitForStopped(StoppedReason.Step);
        return GetTopStackFrame(stopped.ThreadId!.Value);
    }
    protected StackFrame StepOver(int threadId) {
        Host.SendRequestSync(new NextArguments() { ThreadId = threadId });
        var stopped = WaitForStopped(StoppedReason.Step);
        return GetTopStackFrame(stopped.ThreadId!.Value);
    }
    protected StackFrame StepOut(int threadId) {
        Host.SendRequestSync(new StepOutArguments() { ThreadId = threadId });
        var stopped = WaitForStopped(StoppedReason.Step);
        return GetTopStackFrame(stopped.ThreadId!.Value);
    }

    protected TEvent WaitForEvent<TEvent>(Func<TEvent, bool>? predicate = null, int timeoutMs = 30000) where TEvent : DebugEvent {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline) {
            if (!eventQueue.TryTake(out var debugEvent, 500))
                continue;
            if (debugEvent is TEvent typedEvent && (predicate == null || predicate(typedEvent)))
                return typedEvent;
        }
        throw new TimeoutException($"Timed out waiting for the '{typeof(TEvent).Name}' event. Events received so far: {DescribeReceivedEvents()}");
    }
    // The next stop of the debuggee, required to have the expected reason. A stop for another reason
    // fails the test right away rather than being skipped into a timeout.
    protected StoppedEvent WaitForStopped(StoppedReason? reason = null) {
        var stopped = WaitForEvent<StoppedEvent>();
        if (reason != null && stopped.Reason != reason)
            Assert.Fail($"The debuggee stopped with reason '{stopped.Reason}' instead of '{reason}': {stopped.Text}");
        return stopped;
    }
    // Continues through every stop until the debuggee exits, returning the stops in order.
    protected List<StoppedEvent> CollectStopsUntilExit(Action<StoppedEvent>? onStopped = null) {
        var stops = new List<StoppedEvent>();
        while (true) {
            var debugEvent = WaitForEvent<DebugEvent>(it => it is TerminatedEvent or StoppedEvent);
            if (debugEvent is TerminatedEvent)
                return stops;

            var stopped = (StoppedEvent)debugEvent;
            stops.Add(stopped);
            if (stops.Count > 50)
                throw new InvalidOperationException("The debuggee stopped more than 50 times, aborting a probably endless stop loop");
            onStopped?.Invoke(stopped);
            Continue(stopped.ThreadId!.Value);
        }
    }
    // The first thread of an attached debuggee, which is the point a client can do anything with it.
    // 'PerformAttach' is fire-and-forget, so the attach is still landing when 'ConfigurationDone'
    // returns and there is nothing to act on until this answers.
    protected int WaitForFirstThread(int timeoutMs = 30000) {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline) {
            var threads = Host.SendRequestSync<ThreadsResponse>(new ThreadsArguments()).Threads;
            if (threads.Count > 0)
                return threads[0].Id;

            System.Threading.Thread.Sleep(25);
        }
        throw new TimeoutException("The attach never produced any threads");
    }

    protected StackFrame GetTopStackFrame(int threadId) {
        var frames = GetStackFrames(threadId);
        Assert.That(frames, Is.Not.Empty);
        return frames[0];
    }
    protected List<StackFrame> GetStackFrames(int threadId) {
        return Host.SendRequestSync<StackTraceResponse>(new StackTraceArguments() { ThreadId = threadId }).StackFrames;
    }
    protected List<Variable> GetLocalVariables(int threadId) {
        var frame = GetTopStackFrame(threadId);
        var scopes = Host.SendRequestSync<ScopesResponse>(new ScopesArguments() { FrameId = frame.Id });
        Assert.That(scopes.Scopes, Is.Not.Empty);
        return GetVariables(scopes.Scopes[0].VariablesReference);
    }
    protected List<Variable> GetVariables(int variablesReference) {
        return Host.SendRequestSync<VariablesResponse>(new VariablesArguments() { VariablesReference = variablesReference }).Variables;
    }
    protected EvaluateResponse Evaluate(string expression, int threadId) {
        var frame = GetTopStackFrame(threadId);
        return Host.SendRequestSync<EvaluateResponse>(new EvaluateArguments() { Expression = expression, FrameId = frame.Id });
    }
    protected ExceptionInfoResponse GetExceptionInfo(int threadId) {
        return Host.SendRequestSync<ExceptionInfoResponse>(new ExceptionInfoArguments() { ThreadId = threadId });
    }

    // Consecutive duplicates are collapsed ('Output x12'), the interesting shape of the stream stays visible
    private string DescribeReceivedEvents() {
        var parts = new List<string>();
        string? current = null;
        var count = 0;
        foreach (var debugEvent in receivedEvents) {
            var name = debugEvent is StoppedEvent stopped ? $"Stopped({stopped.Reason})" : debugEvent.GetType().Name;
            if (name == current) {
                count++;
                continue;
            }
            if (current != null)
                parts.Add(count > 1 ? $"{current} x{count}" : current);
            current = name;
            count = 1;
        }
        if (current != null)
            parts.Add(count > 1 ? $"{current} x{count}" : current);
        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    protected int GetMarkerLine(string marker) {
        var lines = File.ReadAllLines(ProgramFilePath);
        for (var i = 0; i < lines.Length; i++) {
            if (lines[i].Contains(marker, StringComparison.Ordinal))
                return i + 1;
        }
        throw new InvalidOperationException($"Marker '{marker}' not found in '{ProgramFilePath}'");
    }
}