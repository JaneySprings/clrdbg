using System.Runtime.InteropServices;
using System.Threading.Channels;
using DotNet.Debugging.CorApi;
using DotNet.Debugging.CorApi.Extensions;
using DotNet.Debugging.Engine.Breakpoints;
using DotNet.Debugging.Engine.Enums;
using DotNet.Debugging.Engine.Evaluation;
using DotNet.Debugging.Engine.Extensions;
using DotNet.Debugging.Engine.Interop;
using DotNet.Debugging.Engine.Logging;
using DotNet.Debugging.Engine.Metadata;
using DotNet.Debugging.Engine.Models;
using DotNet.Debugging.Engine.Stepping;
using DotNet.Debugging.Engine.Variables;

namespace DotNet.Debugging.Engine;

// An ICorDebug based debugger for .NET (Core) processes. Every request and every runtime callback is handled
// under one lock, in the order they arrive, so the debuggee state a request sees is never stale
public partial class ManagedDebugger {
    internal const string CoreLibraryName = "System.Private.CoreLib.dll";

    private readonly CorDebugManagedCallback callbacks;
    private readonly Channel<CorDebugManagedCallbackEventArgs> eventQueue;
    private readonly SemaphoreSlim syncLock;
    // Keyed by the runtime's module object: the COM wrappers are one per object for as long as they are held,
    // which a base address is not a substitute for - a dynamic module has none
    private readonly Dictionary<ICorDebugModule, ModuleInfo> modules;
    private readonly Dictionary<int, ICorDebugThread> threads;
    // Threads whose current exception was thrown in, or passed through, user code
    private readonly HashSet<int> exceptionThreads;
    private readonly Dictionary<int, ExceptionStopKind> exceptionStopKinds;
    // The module each thread's current exception is attributed to, captured at the raise: the stop
    // happens later in the dispatch, when the thread's frames no longer show it
    private readonly Dictionary<int, string?> exceptionModules;
    // The address of the exception object that attribution was captured for, to tell its raise repeated from another one's
    private readonly Dictionary<int, ulong> exceptionAddresses;
    private readonly BreakpointManager breakpointManager;
    private readonly VariableManager variableManager;
    private readonly VariableProvider variableProvider;
    private readonly FrameReferenceManager frameReferenceManager;
    private readonly StepController stepController;
    private ICorDebug? corDebug;
    private ICorDebugProcess? process;
    private DebuggeeProcess? launchedProcess;
    private Task launchedProcessOutput;
    private CancellationTokenSource? startupCancellation;
    private StreamWriter? standardInput;
    private ExpressionEvaluator? evaluator;
    private ICorDebugFunctionBreakpoint? entryPointBreakpoint;
    private bool stopAtEntryPending;
    // An exception stop is being reported and the subscriber has not continued it (yet)
    private bool isExceptionStopPending;
    private int? exceptionStopThreadId;
    private bool isRemoteAttach;
    private int? mainThreadId;
    private int? oldestThreadId;
    private int nextModuleId;
    private SourceFileMapper sourceFileMapper;

    public bool JustMyCode { get; set; } = true;
    // A source file matched by name alone (PDBs built from a different location) must also match the PDB's content checksum
    public bool RequireExactSource { get; set; } = true;
    // 'sourceFileMap': where the client has the sources of a module built elsewhere, keyed by the compile-time directory
    // its PDB document paths start with. Applied when a breakpoint's file is looked up, and by 'MapDocumentPath'
    public IReadOnlyDictionary<string, string> SourceFileMap {
        get => sourceFileMapper.Map;
        set => sourceFileMapper = new SourceFileMapper(value);
    }
    // 'Step over properties and operators': a step never stops inside an accessor or an operator method
    public bool EnableStepFiltering { get; set; } = true;
    // Whether the debugger runs code in the debuggee on its own (getters, displays, ToString,
    // proxies, calls in expressions); off, listed properties are lazy (VariableInfo.IsLazy) and calls are refused
    public bool AllowImplicitFuncEval { get; set; } = true;
    // 'allowToString': whether a ToString override formats a value; off, the value shows as its type name in braces
    public bool AllowToString { get; set; } = true;
    // Whether ICorDebug reports the debuggee as executing. A state that cannot be read counts as not running
    public bool IsRunning => process != null && process.TryIsRunning(out var isRunning) == Cor.S_OK && isRunning;
    public int ProcessId { get; private set; }

    internal FuncEvalRunner FuncEval { get; }
    internal IReadOnlyCollection<ModuleInfo> Modules => modules.Values;
    // Incremented whenever a module is loaded or its metadata changes, so everything derived from the module set can detect staleness
    internal int ModulesVersion { get; private set; }
    internal bool IsEvaluating => FuncEval.IsRunning;

    public event Action<StopInfo>? OnStopped;
    public event Action<StopInfo>? OnStopSkipped;
    public event Action<ExceptionStopInfo>? OnExceptionThrown;
    public event Action<int?>? OnExited;
    // The debugger has let go of a program it could not attach to, which goes on running
    public event Action? OnDetached;
    public event Action<int>? OnProcessStarted;
    public event Action<int>? OnThreadStarted;
    public event Action<int>? OnThreadExited;
    public event Action<ModuleInfo>? OnModuleLoaded;
    public event Action<ModuleInfo>? OnModuleUnloaded;
    // A module without symbols next to it: the subscriber may locate the PDB and set 'SymbolFilePath'
    public event Action<SymbolsRequest>? OnSymbolsRequested;
    // A launch with a terminal console: the subscriber starts the debuggee in the client's terminal and sets 'ProcessId'
    public event Action<LaunchRequest>? OnTerminalLaunchRequested;
    // Output text of a launched debuggee, 'true' for stderr
    public event Action<string, bool>? OnOutput;
    public event Action<string>? OnLogPoint;
    public event Action<string>? OnDebugMessage;
    public event Action<Breakpoint>? OnBreakpointChanged;

    public ManagedDebugger() {
        callbacks = new CorDebugManagedCallback();
        eventQueue = Channel.CreateUnbounded<CorDebugManagedCallbackEventArgs>(new UnboundedChannelOptions { SingleWriter = true });
        syncLock = new SemaphoreSlim(1, 1);
        modules = new Dictionary<ICorDebugModule, ModuleInfo>(ReferenceEqualityComparer.Instance);
        threads = new Dictionary<int, ICorDebugThread>();
        exceptionThreads = new HashSet<int>();
        exceptionStopKinds = new Dictionary<int, ExceptionStopKind>();
        exceptionModules = new Dictionary<int, string?>();
        exceptionAddresses = new Dictionary<int, ulong>();
        breakpointManager = new BreakpointManager();
        sourceFileMapper = new SourceFileMapper(new Dictionary<string, string>());
        variableManager = new VariableManager();
        variableProvider = new VariableProvider(this, variableManager);
        frameReferenceManager = new FrameReferenceManager();
        stepController = new StepController(this);
        launchedProcessOutput = Task.CompletedTask;
        FuncEval = new FuncEvalRunner(WaitForEvalEventAsync);

        callbacks.OnAnyEvent += QueueEvent;
        _ = Task.Run(ProcessEventQueueAsync);
    }

    // Runs a request under the debugger's lock, once the runtime callbacks queued so far have been handled
    public async Task<T> InvokeAsync<T>(Func<Task<T>> action) {
        await syncLock.WaitAsync();
        try {
            while (eventQueue.Reader.TryRead(out var callbackEvent))
                await DispatchEventAsync(callbackEvent);
            return await action();
        }
        finally {
            syncLock.Release();
        }
    }

    // The debuggee runs from the moment it is started, so the host starts it once the breakpoints are set:
    // a client sends them only after its launch or attach request and expects them bound from the first line
    public async Task LaunchAsync(LaunchRequest launchRequest) {
        DebuggerLoggingService.LogMessage($"Launching program: {launchRequest.Program} {string.Join(' ', launchRequest.Arguments)}");
        EnsureNotStarted();
        stopAtEntryPending = launchRequest.StopAtEntry;
        // The program is created suspended and resumed where the startup of its runtime cannot be missed any more,
        // so the attach lands before any managed code runs
        launchedProcess = launchRequest.Console == ConsoleType.InternalConsole ? StartProcess(launchRequest) : await StartProcessInTerminalAsync(launchRequest);
        DebuggerLoggingService.LogMessage($"Process created suspended with PID: {launchedProcess.Id}");
        AttachWhenRuntimeStarts(launchedProcess);
    }
    public void Attach(int processId) {
        DebuggerLoggingService.LogMessage($"Attaching to process: {processId}");
        EnsureNotStarted();
        AttachWhenRuntimeStarts(DebuggeeProcess.Find(processId));
    }
    // The transport is set up first, 'onListenerReady' then lets the host launch the on-device app so it can connect back,
    // and the attach is initiated last
    public void AttachRemote(RemoteAttachInfo attachInfo, Action? onListenerReady = null) {
        DebuggerLoggingService.LogMessage($"Attaching to remote target on {attachInfo.Address}:{attachInfo.Port} ({attachInfo.Platform})");
        EnsureNotStarted();
        isRemoteAttach = true;
        corDebug = DbgShimHost.CreateRemote(attachInfo);
        corDebug.SetManagedHandler(callbacks);
        onListenerReady?.Invoke();
        try {
            // No ICorDebugProcess comes back here, it arrives through the CreateProcess callback instead
            corDebug.DebugActiveProcess(0, false);
        }
        catch (Exception ex) {
            DebuggerLoggingService.LogMessage($"DebugActiveProcess(0) threw as expected for a remote attach: {ex.Message}");
        }
        DebuggerLoggingService.LogMessage($"Debugger listening on port {attachInfo.Port}, awaiting the connection from the debuggee");
    }

    public void Continue() {
        ArgumentNullException.ThrowIfNull(process);
        isExceptionStopPending = false;
        ClearReferences();
        var result = process.TryContinue(false);
        if (result == Cor.CORDBG_E_SUPERFLOUS_CONTINUE)
            return;
        Marshal.ThrowExceptionForHR(result);
    }
    // Refused when the process cannot be stopped rather than skipped: the caller is told the program stopped, so it has to have stopped.
    // For a short while after an attach has landed ICorDebug reports the process as not running while the debuggee is plainly still
    // executing - it is working through the synthetic attach events. The state clears in a moment, so a client that wants the pause can ask again
    public void Pause(int threadId) {
        if (process == null || !IsRunning)
            throw new InvalidOperationException("The program is not running, so it cannot be paused: it has either stopped already or has not finished starting");

        process.Stop(0);
        stepController.Disable();
        // Stopping the process raises no callback, the stop is reported here
        OnStopped?.Invoke(new StopInfo(GetPausedThreadId(threadId), StopReason.Pause));
    }
    // The thread a pause is reported on: the one asked for when the client can show it. A thread without managed frames
    // is not listed (an idle Android main thread sits in Java), so another one with frames stands in for it
    private int GetPausedThreadId(int requestedThreadId) {
        try {
            if (threads.TryGetValue(requestedThreadId, out var requested) && requested.HasManagedFrames())
                return requestedThreadId;
            foreach (var (threadId, thread) in threads) {
                if (thread.HasManagedFrames())
                    return threadId;
            }
        }
        catch (Exception ex) {
            DebuggerLoggingService.LogError("Error choosing the paused thread", ex);
        }
        return threads.ContainsKey(requestedThreadId) ? requestedThreadId : threads.Keys.FirstOrDefault(requestedThreadId);
    }
    // A line of console input collected by the client, written to the standard input of a launched program while it
    // runs: also before its runtime has started, and for a program that never starts one
    public bool WriteStandardInput(string text) {
        if (standardInput == null || process != null && !IsRunning)
            return false;
        try {
            standardInput.WriteLine(text);
            standardInput.Flush();
            return true;
        }
        catch (Exception ex) {
            DebuggerLoggingService.LogMessage($"Failed to write to the debuggee's standard input: {ex.Message}");
            return false;
        }
    }
    public async Task StepAsync(int threadId, StepKind kind) {
        DebuggerLoggingService.LogMessage($"Step {kind} on thread {threadId}");
        var thread = GetThread(threadId);
        await stepController.StepAsync(thread, kind);
        ClearReferences();
        ContinueProcess();
    }
    public void Terminate() {
        DebuggerLoggingService.LogMessage("Terminate");
        if (process != null) {
            try {
                StopBeforeShutdown("terminating");
                process.Terminate(0);
            }
            catch (Exception ex) {
                DebuggerLoggingService.LogError("Error terminating the process", ex);
            }
        }
        Dispose(killLaunchedProcess: true);
    }
    public void Disconnect(bool terminateDebuggee) {
        DebuggerLoggingService.LogMessage($"Disconnect (terminate: {terminateDebuggee})");
        if (terminateDebuggee) {
            Terminate();
            return;
        }
        StopBeforeShutdown("detaching");
        Dispose(killLaunchedProcess: false);
    }
    // Terminate and Detach need the process synchronized, on a running one they fail with CORDBG_E_PROCESS_NOT_SYNCHRONIZED
    private void StopBeforeShutdown(string action) {
        if (process == null || !IsRunning)
            return;
        var result = process.TryStop(0);
        if (result != Cor.S_OK && result != Cor.CORDBG_E_PROCESS_TERMINATED)
            DebuggerLoggingService.LogMessage($"Error stopping the process before {action}: 0x{result:X8}");
    }

    public List<Breakpoint> SetBreakpoints(string filePath, List<BreakpointRequest> requests) {
        DebuggerLoggingService.LogMessage($"SetBreakpoints: {filePath}, lines: {string.Join(", ", requests.Select(it => it.Line))}");
        return breakpointManager.SetBreakpoints(filePath, requests, Modules, sourceFileMapper, RequireExactSource);
    }
    public List<Breakpoint> SetFunctionBreakpoints(List<FunctionBreakpointRequest> requests) {
        DebuggerLoggingService.LogMessage($"SetFunctionBreakpoints: {string.Join(", ", requests.Select(it => it.Name))}");
        return breakpointManager.SetFunctionBreakpoints(requests, Modules);
    }

    // The threads announced through 'CreateThread' that run managed code: the runtime's own (the finalizer, the tiered
    // compilation worker) have no managed frames while idle and a client could show nothing for them
    public List<ThreadInfo> GetThreads() {
        var result = new List<ThreadInfo>();
        if (process == null)
            return result;
        try {
            foreach (var (threadId, thread) in threads) {
                if (!thread.HasManagedFrames())
                    continue;
                result.Add(new ThreadInfo(threadId, thread.GetManagedName(), threadId == mainThreadId));
            }
        }
        catch (Exception ex) {
            DebuggerLoggingService.LogError("Error getting threads", ex);
        }
        return result;
    }
    public List<StackFrameInfo> GetStackFrames(int threadId) {
        var result = new List<StackFrameInfo>();
        var thread = threads.GetValueOrDefault(threadId);
        if (thread == null)
            return result;

        // At an exception stop the frames the exception's recorded trace holds beyond the live ones come first
        var frames = thread.GetManagedFrames().ToList();
        result.AddRange(GetRecordedExceptionFrames(threadId, frames));
        var depth = 0;
        foreach (var frame in frames) {
            var frameId = frameReferenceManager.GetOrCreate(threadId, depth++);
            result.Add(CreateStackFrameInfo(frameId, frame));
        }
        return result;
    }
    // The variables reference of the frame's locals, zero when the frame has nothing to show; a recorded frame has no
    // locals anymore, only the thread's exception
    public int GetLocalsReference(int frameId) {
        var reference = frameReferenceManager.Get(frameId);
        if (reference == null)
            return 0;
        if (reference.IsRecorded)
            return GetCurrentException(reference.ThreadId) == null ? 0 : variableProvider.CreateExceptionScopeReference(reference.ThreadId, GetLiveFrameDepth(reference.ThreadId));
        if (GetFrame(reference.ThreadId, reference.Depth) is not ICorDebugILFrame frame)
            return 0;
        if (frame.GetLocalVariables().Length == 0 && frame.GetArguments().Length == 0 && GetCurrentException(reference.ThreadId) == null)
            return 0;
        return variableProvider.CreateScopeReference(reference.ThreadId, reference.Depth);
    }
    // One page of the listing, starting at 'start' and holding at most 'count' variables
    public Task<VariablePage> GetVariablesAsync(int variablesReference, int start, int count) {
        return variableProvider.GetVariablesAsync(variablesReference, start, count);
    }
    // A variable, a field or an element takes a primitive value or 'null', a property any expression its setter is invoked with
    public Task<VariableInfo> SetVariableAsync(int variablesReference, string name, string value) {
        return variableProvider.SetVariableAsync(variablesReference, name, value);
    }
    public async Task<VariableInfo> EvaluateAsync(string expression, int frameId) {
        DebuggerLoggingService.LogMessage($"Evaluate: {expression}");
        var reference = frameReferenceManager.Get(frameId) ?? throw new InvalidOperationException("The frame id does not exist");
        // A recorded frame is gone: the expression runs in the thread's first live frame, where '$exception' is available
        // and the dead frame's locals are unknown names
        var frameDepth = reference.IsRecorded ? GetLiveFrameDepth(reference.ThreadId) : reference.Depth;
        var context = new EvaluationContext(GetThread(reference.ThreadId), reference.ThreadId, frameDepth);
        using var result = await GetEvaluator().EvaluateAsync(expression, context);
        if (result.Error != null)
            throw new EvaluationException(result.Error);

        var variable = await variableProvider.CreateVariableAsync(expression, result.Value!, reference.ThreadId, reference.Depth, expression);
        // A value with children stays alive behind its variables reference
        if (variable.VariablesReference != 0)
            result.KeepHandle();
        return variable;
    }
    public async Task<ExceptionInfo> GetExceptionInfoAsync(int threadId) {
        var exception = GetCurrentException(threadId) ?? throw new InvalidOperationException("No current exception on the thread");
        var kind = exceptionStopKinds.GetValueOrDefault(threadId, ExceptionStopKind.FirstChance);
        // The frames of the raise are gone by the time of the stop, the module was captured back then
        var moduleName = exceptionModules.GetValueOrDefault(threadId);
        var details = await ReadExceptionDetailsAsync(exception, threadId);
        var innerException = await GetInnerExceptionAsync(exception, threadId);
        return new ExceptionInfo(details.TypeName, details.Message, details.StackTrace, kind, moduleName, innerException);
    }
    // The frame dependent parts (type name, recorded trace) are read before the property evaluation, which neuters the frames
    private async Task<InnerExceptionInfo> ReadExceptionDetailsAsync(ICorDebugValue exception, int threadId) {
        var typeName = ValueFormatter.Format(exception, false).TypeName;
        var stackTrace = GetExceptionStackTrace(exception);
        var message = await GetExceptionPropertyAsync(exception, threadId, "Message") ?? string.Empty;
        return new InnerExceptionInfo(typeName, message, stackTrace);
    }
    // The exception wrapped by the reported one, null without one. An AggregateException contributes its first inner, the property's value
    private async Task<InnerExceptionInfo?> GetInnerExceptionAsync(ICorDebugValue exception, int threadId) {
        var inner = await FuncEval.GetPropertyValueAsync(exception, GetThread(threadId), "InnerException");
        try {
            if (inner == null || (inner is ICorDebugReferenceValue reference && reference.IsNull()))
                return null;
            return await ReadExceptionDetailsAsync(inner, threadId);
        }
        finally {
            if (inner is ICorDebugHandleValue handle)
                handle.TryDispose();
        }
    }
    private async Task<string?> GetExceptionPropertyAsync(ICorDebugValue exception, int threadId, string propertyName) {
        var value = await FuncEval.GetPropertyValueAsync(exception, GetThread(threadId), propertyName) ?? throw new InvalidOperationException($"The exception property '{propertyName}' returned no value");
        try {
            if (value is ICorDebugReferenceValue reference && reference.IsNull())
                return null;
            var display = await variableProvider.FormatValueAsync(value, threadId, 0, escapeStrings: false, createProxy: false);
            return display.Value;
        }
        finally {
            if (value is ICorDebugHandleValue handle)
                handle.TryDispose();
        }
    }
    // Moves the instruction pointer of the thread's active frame to the given line ('Set Next Statement')
    public void SetNextStatement(int threadId, string filePath, int line) {
        var thread = GetThread(threadId);
        if (thread.GetActiveFrame() is not ICorDebugILFrame frame)
            throw new InvalidOperationException("The active frame is not an IL frame");

        var function = frame.GetFunction();
        var module = GetModule(function.GetModule());
        var resolved = module.MetadataReader.ResolveBreakpoint(filePath, line, null, sourceFileMapper, RequireExactSource, out _)
            ?? throw new InvalidOperationException($"No executable code found at {Path.GetFileName(filePath)}:{line}");
        if (resolved.MethodToken != function.GetToken())
            throw new InvalidOperationException("The next statement must be within the current method");

        try {
            frame.SetIP(resolved.ILOffset);
        }
        catch (Exception ex) {
            throw new InvalidOperationException($"Cannot set the next statement: {ex.Message}");
        }
        // Frames and values are neutered by SetIP
        ClearReferences();
    }

    // The client's path of a document: 'SourceLocation.FilePath' is the path recorded in the PDB, this is where the
    // client has the file by 'SourceFileMap'. Reads no debuggee state, so any thread may call it
    public string MapDocumentPath(string documentPath) {
        return sourceFileMapper.ToLocalPath(documentPath);
    }

    // Threads come from the 'CreateThread' callbacks rather than 'ICorDebugProcess.GetThread', which the remote (mobile) transport does not implement
    internal ICorDebugThread GetThread(int threadId) {
        return threads.GetValueOrDefault(threadId) ?? throw new InvalidOperationException($"Thread '{threadId}' not found");
    }
    // Frames are re-obtained from the thread every time, the ICorDebugFrame objects are neutered by any continue
    // The depth of the thread's first IL frame, zero when it has none
    private int GetLiveFrameDepth(int threadId) {
        var depth = 0;
        foreach (var frame in GetThread(threadId).GetManagedFrames()) {
            if (frame is ICorDebugILFrame)
                return depth;
            depth++;
        }
        return 0;
    }
    internal ICorDebugFrame GetFrame(int threadId, int depth) {
        return GetThread(threadId).GetManagedFrames().ElementAt(depth);
    }
    internal ICorDebugILFrame GetILFrame(int threadId, int depth) {
        if (GetFrame(threadId, depth) is not ICorDebugILFrame frame)
            throw new InvalidOperationException("The frame is not an IL frame");
        return frame;
    }
    // A module is known once its metadata could be read, which is what everything asking for it needs
    internal ModuleInfo GetModule(ICorDebugModule module) {
        return FindModule(module) ?? throw new InvalidOperationException($"The metadata of the module '{module.GetName()}' is not available");
    }
    internal ModuleInfo? FindModule(ICorDebugModule module) {
        return modules.GetValueOrDefault(module);
    }
    internal ICorDebugValue? GetCurrentException(int threadId) {
        var thread = threads.GetValueOrDefault(threadId);
        if (thread == null)
            return null;
        thread.TryGetCurrentException(out var exception);
        return exception;
    }
    internal SourceLocation? GetSourceLocation(ICorDebugFrame? frame) {
        if (frame is not ICorDebugILFrame ilFrame)
            return null;
        var function = ilFrame.GetFunction();
        var module = FindModule(function.GetModule());
        if (module == null || !module.HasSymbols)
            return null;
        return module.MetadataReader.GetSourceLocation(function.GetToken(), ilFrame.GetIP().pnOffset);
    }
    internal ExpressionEvaluator GetEvaluator() {
        return evaluator ?? throw new InvalidOperationException("Expressions cannot be evaluated before the runtime has loaded");
    }
    // Dispatches the callbacks arriving while a func eval runs, until its completion callback
    internal async Task<CorDebugManagedCallbackEventArgs> WaitForEvalEventAsync() {
        var reader = eventQueue.Reader;
        while (await reader.WaitToReadAsync()) {
            if (!reader.TryRead(out var callbackEvent))
                continue;
            await DispatchEventAsync(callbackEvent);
            if (callbackEvent is EvalCompleteCorDebugManagedCallbackEventArgs or EvalExceptionCorDebugManagedCallbackEventArgs)
                return callbackEvent;
        }
        throw new EvaluationException("The debugger stopped processing runtime events before the evaluation completed");
    }

    private void QueueEvent(object? sender, CorDebugManagedCallbackEventArgs callbackEvent) {
        eventQueue.Writer.TryWrite(callbackEvent);
    }
    private async Task ProcessEventQueueAsync() {
        var reader = eventQueue.Reader;
        try {
            while (await reader.WaitToReadAsync()) {
                await syncLock.WaitAsync();
                try {
                    // A request may have drained the queue while this waited for the lock
                    if (reader.TryRead(out var callbackEvent))
                        await DispatchEventAsync(callbackEvent);
                }
                finally {
                    syncLock.Release();
                }
            }
        }
        catch (Exception ex) {
            DebuggerLoggingService.LogError("Critical failure processing the runtime event queue, no further events will be processed", ex);
        }
    }
    private async Task DispatchEventAsync(CorDebugManagedCallbackEventArgs callbackEvent) {
        try {
            DebuggerLoggingService.LogMessage($"Event: {callbackEvent.Describe()}");
            switch (callbackEvent) {
                case LogMessageCorDebugManagedCallbackEventArgs logMessage:
                    HandleLogMessage(logMessage);
                    break;
                case CreateProcessCorDebugManagedCallbackEventArgs processCreated:
                    HandleProcessCreated(processCreated);
                    break;
                case ExitProcessCorDebugManagedCallbackEventArgs processExited:
                    HandleProcessExited(processExited);
                    break;
                case CreateThreadCorDebugManagedCallbackEventArgs threadCreated:
                    HandleThreadCreated(threadCreated);
                    break;
                case ExitThreadCorDebugManagedCallbackEventArgs threadExited:
                    HandleThreadExited(threadExited);
                    break;
                case LoadModuleCorDebugManagedCallbackEventArgs moduleLoaded:
                    HandleModuleLoaded(moduleLoaded);
                    break;
                case UnloadModuleCorDebugManagedCallbackEventArgs moduleUnloaded:
                    HandleModuleUnloaded(moduleUnloaded);
                    break;
                case LoadClassCorDebugManagedCallbackEventArgs classLoaded:
                    HandleClassLoaded(classLoaded);
                    break;
                case BreakpointCorDebugManagedCallbackEventArgs breakpoint:
                    await HandleBreakpointAsync(breakpoint);
                    break;
                case StepCompleteCorDebugManagedCallbackEventArgs stepComplete:
                    HandleStepComplete(stepComplete);
                    break;
                case BreakCorDebugManagedCallbackEventArgs breakEvent:
                    HandleBreak(breakEvent);
                    break;
                case ExceptionCorDebugManagedCallbackEventArgs exception:
                    HandleException(exception);
                    break;
                case Exception2CorDebugManagedCallbackEventArgs exception:
                    HandleExceptionDispatch(exception);
                    break;
                case EvalCompleteCorDebugManagedCallbackEventArgs:
                case EvalExceptionCorDebugManagedCallbackEventArgs:
                    // The evaluation that started it is waiting for it and continues on its own
                    break;
                default:
                    ContinueProcess();
                    break;
            }
        }
        catch (Exception ex) {
            DebuggerLoggingService.LogError($"Error handling {callbackEvent.GetType().Name}", ex);
            // A failing recovery continue is logged rather than thrown: an exception here would end the event loop
            if (process != null && process.TryIsRunning(out var isRunning) == Cor.S_OK && !isRunning) {
                var result = process.TryContinue(false);
                if (result != Cor.S_OK)
                    DebuggerLoggingService.LogMessage($"The process could not be continued after the failed handler: 0x{result:X8}");
            }
        }
    }

    private DebuggeeProcess StartProcess(LaunchRequest launchRequest) {
        var debuggee = DebuggeeProcess.Start(launchRequest.Program, launchRequest.Arguments, launchRequest.WorkingDirectory, launchRequest.Environment, redirectStreams: true);
        standardInput = debuggee.StandardInput;
        launchedProcessOutput = Task.WhenAll(
            Task.Run(() => PumpOutputAsync(debuggee.StandardOutput!, isError: false)),
            Task.Run(() => PumpOutputAsync(debuggee.StandardError!, isError: true)));
        return debuggee;
    }
    private async Task<DebuggeeProcess> StartProcessInTerminalAsync(LaunchRequest launchRequest) {
        var handler = OnTerminalLaunchRequested ?? throw new InvalidOperationException("Launching in a terminal requires an 'OnTerminalLaunchRequested' subscriber");
        // The handler blocks on the client's response, which must not happen on the thread dispatching requests
        await Task.Run(() => handler.Invoke(launchRequest));
        var processId = launchRequest.ProcessId ?? throw new InvalidOperationException("The terminal launch did not provide the id of the started process");
        var resume = launchRequest.Resume ?? throw new InvalidOperationException("The terminal launch did not provide the way to resume the started process");
        return DebuggeeProcess.Find(processId, resume);
    }
    // The caller is answered as soon as the registration is made. The runtime is attached to when it starts, which a host
    // may do late and a program that only starts the real one never does: until then the session can be stopped like any
    // other
    private void AttachWhenRuntimeStarts(DebuggeeProcess debuggee) {
        var cancellation = new CancellationTokenSource();
        startupCancellation = cancellation;
        var registration = DbgShimHost.AttachAsync(debuggee.Id, target => AttachToRuntime(target, debuggee.Id, cancellation.Token), debuggee.Resume, cancellation.Token);
        _ = Task.Run(() => WaitForRuntimeAsync(debuggee, registration, cancellation.Token));
    }
    // A program ends the session when it exits without its runtime having been attached to: it is not a .NET program,
    // its host could not start a runtime, or it only starts the real program in another process
    private async Task WaitForRuntimeAsync(DebuggeeProcess debuggee, Task registration, CancellationToken cancellationToken) {
        var reason = "The program has exited without starting a .NET runtime in its process, so there was nothing to debug.";
        try {
            if (await Task.WhenAny(registration, debuggee.Exited) == registration) {
                await registration;
                DebuggerLoggingService.LogMessage($"Attached to process: {debuggee.Id}");
                return;
            }
            // What the program printed last comes before the news of its exit
            await Task.WhenAny(launchedProcessOutput, Task.Delay(2000, cancellationToken));
        }
        catch (OperationCanceledException) {
            return;
        }
        catch (Exception ex) {
            DebuggerLoggingService.LogError("The attach to the program failed", ex);
            reason = $"The debugger could not attach to the program: {ex.Message}";
        }

        await syncLock.WaitAsync();
        try {
            // The session may have ended meanwhile, and a runtime that did start ends it with its own exit event
            if (cancellationToken.IsCancellationRequested || process != null)
                return;

            // A failed attach leaves a launched program running, or waiting for the debugger: that one is ended.
            // A program that was only attached to goes on
            if (debuggee == launchedProcess)
                debuggee.Kill();
            var hasExited = debuggee.Exited.Wait(2000);
            Dispose(killLaunchedProcess: false);
            OnDebugMessage?.Invoke(reason);
            if (hasExited)
                OnExited?.Invoke(debuggee.Exited.Result);
            else
                OnDetached?.Invoke();
        }
        finally {
            syncLock.Release();
        }
    }
    // Runs inside dbgshim's runtime startup callback, while the debuggee's runtime is still parked in its startup handshake.
    // Nobody holds the lock for the runtime to start, so the callback takes it: requests stay out meanwhile, and the
    // runtime's first events are handled once the attach is in place. A session that ends cancels the wait
    private void AttachToRuntime(ICorDebug target, int processId, CancellationToken cancellationToken) {
        syncLock.Wait(cancellationToken);
        try {
            cancellationToken.ThrowIfCancellationRequested();
            target.Initialize();
            target.SetManagedHandler(callbacks);
            corDebug = target;
            process = target.DebugActiveProcess(processId, false);
            ProcessId = processId;
            OnProcessStarted?.Invoke(processId);
        }
        finally {
            syncLock.Release();
        }
    }
    // A debugger drives one debuggee: a second start would replace the native objects of the first
    private void EnsureNotStarted() {
        if (corDebug != null || startupCancellation != null)
            throw new InvalidOperationException("The debugger is already attached to a debuggee");
    }
    // The debuggee's output is forwarded in raw chunks rather than lines, so an unterminated prompt such as
    // 'Enter name: ' reaches the client before the debuggee blocks on reading the answer. The pump runs on a
    // background thread: whatever it throws is logged here rather than taking the adapter down
    private async Task PumpOutputAsync(StreamReader reader, bool isError) {
        var buffer = new char[4096];
        try {
            while (true) {
                var read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read <= 0)
                    return;
                OnOutput?.Invoke(new string(buffer, 0, read), isError);
            }
        }
        catch (Exception ex) {
            DebuggerLoggingService.LogMessage($"Stopped reading the debuggee output: {ex.Message}");
        }
    }

    private void ContinueProcess() {
        ArgumentNullException.ThrowIfNull(process);
        process.Continue(false);
    }
    // Variables and frames are only valid until the debuggee runs again, and so is the exception stop they belong to
    private void ClearReferences() {
        variableManager.Clear();
        frameReferenceManager.Clear();
        exceptionStopThreadId = null;
    }
    private void Dispose(bool killLaunchedProcess) {
        // First of all: the startup callback must not attach to a debugger that is going away
        startupCancellation?.Cancel();
        startupCancellation = null;

        foreach (var module in modules.Values)
            module.Dispose();
        modules.Clear();

        breakpointManager.Clear();
        ClearEntryPointBreakpoint();
        stopAtEntryPending = false;
        exceptionThreads.Clear();
        exceptionStopKinds.Clear();
        exceptionModules.Clear();
        exceptionAddresses.Clear();
        stepController.Disable();
        threads.Clear();
        ClearReferences();

        // No further callbacks are dispatched. The event loop waits for the lock held here, so the queue is
        // drained by hand and the loop exits once the lock is released. The queue is already completed
        // when the debuggee exited on its own
        callbacks.OnAnyEvent -= QueueEvent;
        eventQueue.Writer.TryComplete();
        while (eventQueue.Reader.TryRead(out _)) { }

        process?.TryDetach();
        process = null;
        corDebug = null;
        evaluator = null;

        if (killLaunchedProcess)
            launchedProcess?.Kill();
        launchedProcess = null;
        standardInput = null;
    }
    private int? GetExitCode() {
        if (launchedProcess != null && launchedProcess.Exited.Wait(2000))
            return launchedProcess.Exited.Result;
        return null;
    }

    private StackFrameInfo CreateStackFrameInfo(int frameId, ICorDebugFrame frame) {
        if (frame is ICorDebugILFrame ilFrame) {
            var function = ilFrame.GetFunction();
            var module = GetModule(function.GetModule());
            var info = new StackFrameInfo(frameId, StackFrameKind.Managed, function.GetDisplayName(module.MetadataReader.PeMetadataReader));
            info.ModuleName = module.Name;
            info.ModuleId = module.Id;
            if (module.HasSymbols)
                info.Location = module.MetadataReader.GetFrameLocation(function.GetToken(), ilFrame.GetIP().pnOffset);
            // A frame without a line (compiler generated code, a method without sequence points) is not the user's code either
            info.IsUserCode = info.Location != null && IsUserCodeMethod(module, function.GetToken());
            return info;
        }
        if (frame is ICorDebugInternalFrame internalFrame)
            return new StackFrameInfo(frameId, StackFrameKind.Internal, internalFrame.GetDisplayName());
        return new StackFrameInfo(frameId, StackFrameKind.Native, "[Native Frame]");
    }
}
