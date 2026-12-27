using DotNet.Debugging.Adapter.Extensions;
using DotNet.Debugging.Adapter.Logging;
using DotNet.Debugging.Adapter.Symbols;
using DotNet.Debugging.Engine;
using DotNet.Debugging.Engine.Enums;
using DotNet.Debugging.Engine.Logging;
using DotNet.Debugging.Engine.Models;
using DotNet.Debugging.Protocol.Models;
using Breakpoint = DotNet.Debugging.Engine.Models.Breakpoint;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession : Session {
    private readonly Handles<SourceLocation> gotoHandles = new Handles<SourceLocation>();
    private readonly Handles<PagedVariablesReference> pagingHandles = new Handles<PagedVariablesReference>(1_000_000_000);
    private readonly ExceptionFilterOptions allExceptionsFilter = new ExceptionFilterOptions();
    private readonly ExceptionFilterOptions userUnhandledExceptionsFilter = new ExceptionFilterOptions();
    private readonly ManagedDebugger session;

    private IDebugAgent debugAgent = null!;
    private SourceLinkResolver sourceLinkResolver = null!;
    private SymbolsResolver symbolsResolver = null!;

    public DebugSession(Stream input, Stream output) : base(input, output) {
        DebuggerLoggingService.CustomLogger = new EngineLogger();
        session = new ManagedDebugger();

        session.OnStopped += TargetStopped;
        session.OnStopSkipped += TargetStopSkipped;
        session.OnExceptionThrown += TargetExceptionThrown;
        session.OnExited += TargetExited;
        session.OnDetached += TargetDetached;
        session.OnProcessStarted += TargetProcessStarted;
        session.OnThreadStarted += TargetThreadStarted;
        session.OnThreadExited += TargetThreadStopped;
        session.OnModuleLoaded += AssemblyLoaded;
        session.OnModuleUnloaded += AssemblyUnloaded;
        session.OnSymbolsRequested += SymbolsRequested;
        session.OnOutput += TargetOutput;
        session.OnLogPoint += TargetLogPoint;
        session.OnDebugMessage += TargetDebugMessage;
        session.OnBreakpointChanged += BreakpointStatusChanged;
        session.OnTerminalLaunchRequested += TerminalLaunchRequested;

        Protocol.AddRequestHandler<InitializeArguments, InitializeResponse>(HandleInitializeRequest);
        Protocol.AddRequestHandler<LaunchArguments, LaunchResponse>(HandleLaunchRequest);
        Protocol.AddRequestHandler<AttachArguments, AttachResponse>(HandleAttachRequest);
        Protocol.AddRequestHandler<ConfigurationDoneArguments, ConfigurationDoneResponse>(HandleConfigurationDoneRequest);
        Protocol.AddRequestHandler<DisconnectArguments, DisconnectResponse>(HandleDisconnectRequest);
        Protocol.AddRequestHandler<TerminateArguments, TerminateResponse>(HandleTerminateRequest);
        Protocol.AddRequestHandler<SetBreakpointsArguments, SetBreakpointsResponse>(HandleSetBreakpointsRequest);
        Protocol.AddRequestHandler<SetFunctionBreakpointsArguments, SetFunctionBreakpointsResponse>(HandleSetFunctionBreakpointsRequest);
        Protocol.AddRequestHandler<SetExceptionBreakpointsArguments, SetExceptionBreakpointsResponse>(HandleSetExceptionBreakpointsRequest);
        Protocol.AddRequestHandler<ContinueArguments, ContinueResponse>(HandleContinueRequest);
        Protocol.AddRequestHandler<NextArguments, NextResponse>(HandleNextRequest);
        Protocol.AddRequestHandler<StepInArguments, StepInResponse>(HandleStepInRequest);
        Protocol.AddRequestHandler<StepOutArguments, StepOutResponse>(HandleStepOutRequest);
        Protocol.AddRequestHandler<PauseArguments, PauseResponse>(HandlePauseRequest);
        Protocol.AddRequestHandler<GotoTargetsArguments, GotoTargetsResponse>(HandleGotoTargetsRequest);
        Protocol.AddRequestHandler<GotoArguments, GotoResponse>(HandleGotoRequest);
        Protocol.AddRequestHandler<ThreadsArguments, ThreadsResponse>(HandleThreadsRequest);
        Protocol.AddRequestHandler<StackTraceArguments, StackTraceResponse>(HandleStackTraceRequest);
        Protocol.AddRequestHandler<ScopesArguments, ScopesResponse>(HandleScopesRequest);
        Protocol.AddRequestHandler<VariablesArguments, VariablesResponse>(HandleVariablesRequest);
        Protocol.AddRequestHandler<SetVariableArguments, SetVariableResponse>(HandleSetVariableRequest);
        Protocol.AddRequestHandler<EvaluateArguments, EvaluateResponse>(HandleEvaluateRequest);
        Protocol.AddRequestHandler<ExceptionInfoArguments, ExceptionInfoResponse>(HandleExceptionInfoRequest);
        Protocol.AddRequestHandler<SourceArguments, SourceResponse>(HandleSourceRequest);
        Protocol.AddRequestHandler<CompletionsArguments, CompletionsResponse>(HandleCompletionsRequest);
        Protocol.OnRequestReceived(request => {
            return debugAgent is PipeTransportDebugAgent pipeTransportAgent && pipeTransportAgent.TrySendRequest(request);
        });
    }

    protected override void OnEmergencyStopReceived() {
        debugAgent?.Dispose();
    }
    protected override bool OnTraceMessageReceived() {
        if (debugAgent is PipeTransportDebugAgent)
            return false;
        return debugAgent?.Configuration.Logging.TraceResponse == true;
    }

    private void TargetStopped(StopInfo stop) {
        ResetHandles();
        if (stop.FailedCondition != null)
            ReportFailedCondition(stop.FailedCondition);
        Protocol.SendEvent(new StoppedEvent {
            Reason = stop.Reason.ToStoppedReason(),
            ThreadId = stop.ThreadId,
            AllThreadsStopped = true,
            HitBreakpointIds = stop.HitBreakpointIds,
        });
    }
    private void TargetStopSkipped(StopInfo stop) {
        var message = Resources.MsgBreakpointSkipped;
        if (stop.Location != null)
            message += $" ({session.MapDocumentPath(stop.Location.FilePath)}:{stop.Location.Line})";
        OnDebugDataReceived(message);
    }
    private void TargetExceptionThrown(ExceptionStopInfo exception) {
        ResetHandles();
        var shouldStop = exception.Kind switch {
            ExceptionStopKind.Unhandled => true,
            ExceptionStopKind.UserUnhandled => userUnhandledExceptionsFilter.ShouldStopOnException(exception.TypeName),
            _ => allExceptionsFilter.ShouldStopOnException(exception.TypeName)
        };
        if (!shouldStop) {
            session.Continue();
            return;
        }

        Protocol.SendEvent(new StoppedEvent {
            Reason = StoppedReason.Exception,
            Text = exception.ToDisplayMessage(),
            ThreadId = exception.ThreadId,
            AllThreadsStopped = true,
        });
    }
    private void TargetProcessStarted(int processId) {
        Protocol.SendEvent(new ProcessEvent {
            Name = debugAgent.Configuration.GetApplicationName(),
            SystemProcessId = processId,
            StartMethod = debugAgent is AttachDebugAgent ? ProcessStartMethod.Attach : ProcessStartMethod.Launch,
        });
    }
    private void TargetExited(int? exitCode) {
        var applicationName = debugAgent.Configuration.GetApplicationName();
        if (exitCode.HasValue) {
            OnDebugDataReceived(string.Format(Resources.MsgProgramExited, applicationName, exitCode));
            Protocol.SendEvent(new ExitedEvent { ExitCode = exitCode.Value });
        }
        else {
            OnDebugDataReceived($"The program '{applicationName}' has exited.");
        }
        Protocol.SendEvent(new TerminatedEvent());
    }
    private void TargetDetached() {
        Protocol.SendEvent(new TerminatedEvent());
    }
    private void TargetThreadStarted(int threadId) {
        Protocol.SendEvent(new ThreadEvent { Reason = ThreadEventReason.Started, ThreadId = threadId });
    }
    private void TargetThreadStopped(int threadId) {
        Protocol.SendEvent(new ThreadEvent { Reason = ThreadEventReason.Exited, ThreadId = threadId });
    }
    private void SymbolsRequested(SymbolsRequest request) {
        if (symbolsResolver.HasSymbolServers)
            OnDebugDataReceived(string.Format(Resources.MsgPdbSearching, request.SymbolFileName));
        request.SymbolFilePath = symbolsResolver.FindSymbols(request.SymbolFileName, request.PdbGuid);
    }
    private void AssemblyLoaded(ModuleInfo module) {
        var justMyCode = debugAgent.Configuration.JustMyCode;
        if (debugAgent.Configuration.Logging.ModuleLoad)
            OnDebugDataReceived(module.ToLoadedAssemblyMessage(debugAgent.Configuration.GetApplicationName(), session.ProcessId, justMyCode));
        Protocol.SendEvent(new ModuleEvent { Reason = ModuleEventReason.New, Module = module.ToModule(justMyCode) });
    }
    private void AssemblyUnloaded(ModuleInfo module) {
        Protocol.SendEvent(new ModuleEvent { Reason = ModuleEventReason.Removed, Module = module.ToModule(debugAgent.Configuration.JustMyCode) });
    }
    private void BreakpointStatusChanged(Breakpoint breakpoint) {
        Protocol.SendEvent(new BreakpointEvent { Reason = BreakpointEventReason.Changed, Breakpoint = breakpoint.ToBreakpoint(sourceLinkResolver, session) });
    }
    private void TargetOutput(string output, bool isError) {
        // Print chunks directly, without trimming
        var category = isError ? OutputCategory.Stderr : OutputCategory.Stdout;
        Protocol.SendEvent(new OutputEvent { Category = category, Output = output });
    }
    private void TargetLogPoint(string message) {
        OnOutputDataReceived($"[LogPoint]: {message}");
    }
    private void TargetDebugMessage(string message) {
        OnDebugDataReceived(message);
    }
    private void TerminalLaunchRequested(LaunchRequest launchRequest) {
        if (debugAgent is not LaunchDebugAgent launchDebugAgent)
            throw new InvalidOperationException();

        ArgumentNullException.ThrowIfNull(launchDebugAgent.TerminalLauncher);
        launchRequest.ProcessId = launchDebugAgent.TerminalLauncher.LaunchProgram(launchRequest);
        launchRequest.Resume = launchDebugAgent.TerminalLauncher.ResumeProgram;
    }

    private void ResetHandles() {
        gotoHandles.Reset();
        pagingHandles.Reset();
    }
    private ExceptionFilterOptions? GetExceptionFilterOptions(string filterId) {
        if (filterId == ExceptionsFilter.AllExceptions.Filter)
            return allExceptionsFilter;
        if (filterId == ExceptionsFilter.UserUnhandledExceptions.Filter)
            return userUnhandledExceptionsFilter;
        return null;
    }

    // Requests run under the debugger's lock, off the protocol thread so the debugger can call back into the client meanwhile
    private T InvokeDebugger<T>(Func<Task<T>> handler) {
        return Task.Run(() => session.InvokeAsync(handler)).GetAwaiter().GetResult();
    }
    private T InvokeDebugger<T>(Func<T> handler) {
        return InvokeDebugger(() => Task.FromResult(handler.Invoke()));
    }
    private void InvokeDebugger(Func<Task> handler) {
        InvokeDebugger<bool>(async () => {
            await handler.Invoke().ConfigureAwait(false);
            return true;
        });
    }
    private void InvokeDebugger(Action handler) {
        InvokeDebugger(() => {
            handler.Invoke();
            return true;
        });
    }
}
