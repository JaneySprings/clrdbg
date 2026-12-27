# How a debug session flows through the engine

This page follows a session from the first request to the last through
`DotNet.Debugging.Engine`, naming the component that owns each step. The `ICorDebug`
mechanics themselves are described in [corapi/debugging.md](../corapi/debugging.md);
this page is about what the engine does with them.

## 1. Starting the debuggee

`LaunchAsync`, `Attach` and `AttachRemote` start the debuggee the moment they are called, so
the host calls them once the breakpoints are set: a client sends its breakpoints after the launch
request and expects them bound from the very first line, which is why the adapter starts the
debuggee on `configurationDone` rather than on `launch`.

- **Launch** (`LaunchAsync` → `StartProcess`): the program is created suspended through dbgshim
  (`DebuggeeProcess.Start`), with pipes for its standard streams (forwarded through `OnOutput`).
  `DbgShimHost.AttachAsync` registers for the startup of its runtime and resumes the program, and
  `LaunchAsync` returns: the host is answered as soon as the program runs. The attach itself
  (`Initialize`, `SetManagedHandler`, `DebugActiveProcess`) runs inside dbgshim's startup callback while
  the runtime is still parked in its startup handshake; `OnProcessStarted` is raised from there. A
  program that exits without a runtime having started in its process ends the session with a console
  note and its exit code — see [runtime.md](runtime.md).
- **Launch in a terminal** (`StartProcessInTerminalAsync`): the host has the program created suspended
  in the client's terminal through the `OnTerminalLaunchRequested` event (the adapter's `runInTerminal`
  reverse request) and reports its id in `LaunchRequest.ProcessId` and the way to resume it in
  `LaunchRequest.Resume`; the rest is the launch path above.
- **Attach** (`Attach`): the same registration by pid, without a program to resume. It is answered at
  once too: a target without a runtime yet is attached to when it starts one.
- **Remote attach** (`AttachRemote`, mobile/maccatalyst): `DbgShimHost.CreateRemote` builds an
  `ICorDebug` whose transport listens or connects per `RemoteAttachInfo`; `onListenerReady` lets
  the host launch the on-device app, and the `ICorDebugProcess` arrives later through the
  `CreateProcess` callback (`ProcessHandler`) instead of being returned.

## 2. The callback loop

The runtime raises `ICorDebug` callbacks on its own thread and stays stopped until the debugger
continues. `CorDebugManagedCallback.OnAnyEvent` only queues the callback on a `Channel`;
`ProcessEventQueueAsync` takes the lock and dispatches it to the matching handler in `Handlers/`.
Every handler ends in one of two ways:

- `ContinueProcess()` — the plain `ICorDebugProcess.Continue`, for callbacks that do not stop
  (module loads, thread creation, an unhandled callback kind, or any callback arriving while a
  function evaluation runs);
- raising `OnStopped` / `OnExceptionThrown` and returning, which leaves the debuggee stopped
  until the host calls `Continue()` or `StepAsync()`.

The public `Continue()` additionally clears the variables references and frame ids, as the values
behind them are gone once the debuggee runs (`ClearReferences`), and tolerates
`CORDBG_E_SUPERFLOUS_CONTINUE`.

## 3. Modules and symbols

`ModuleHandler.HandleModuleLoaded` builds a `ModuleInfo` for every `LoadModule` callback:

- `ModuleMetadataReader.TryLoad` reads the PE metadata (from disk, or from the debuggee's memory
  for in-memory modules) and the portable PDB — an external `.pdb` next to the assembly whose
  id matches the CodeView entry, or an embedded one.
- The *user code* heuristic: an assembly the compiler marked `[Debuggable]` with the optimizations disabled
  was built by the user (`IsBuiltWithoutOptimizations`). The JIT flags of the module do not tell: a host can turn
  optimizations off for the whole process, as the Unity editor started in Debug mode does. With `JustMyCode`, such modules with symbols get
  `SetJMCStatus(true)` so the stepper never stops elsewhere — except in their methods that opt out:
  those without sequence points (the compiler's `<Main>` bridge over an async `Main`) and those
  marked `[DebuggerNonUserCode]`, `[DebuggerStepThrough]` or `[DebuggerHidden]`, directly or through
  their type (`GetMethodsMarkedNonUserCode`), are set back to non-user per method
  (`TrySetMethodNotUserCode`), so the runtime raises no user-first-chance exception dispatch in them
  and its steppers pass them.
- `System.Private.CoreLib` creates the `ExpressionEvaluator` (it needs the primitive type classes),
  which is why evaluation is available at every stop.
- `BreakpointManager.BindPending(module)` binds what the new module resolves and `OnBreakpointChanged`
  reports the newly verified breakpoints; a pending `stopAtEntry` places its one-shot breakpoint on
  the entry point's first sequence point (`ModuleMetadataReader.ResolveEntryPoint`: behind the compiler's
  `<Main>` bridge of an async `Main`, in the state machine's `MoveNext`).

`HandleModuleUnloaded` is the counterpart for the `UnloadModule` callback, raised when a collectible
`AssemblyLoadContext` is gone - a plugin host or an editor (Unity) reloading the user's assemblies:
the module leaves the module list, `OnModuleUnloaded` reports it, and `BreakpointManager.Unbind` drops
its bindings, so a breakpoint without any other is `Unbound` until the replacement loads. The runtime
unloads a context only once nothing references it, so the old and the new copy of an assembly may be
loaded side by side for a while: breakpoints are bound in both.

## 4. Breakpoints

`SetBreakpoints(file, requests)` replaces the file's breakpoints; `SetFunctionBreakpoints` replaces
all function breakpoints. Binding (`BreakpointManager.TryBind`) asks every module with symbols to
`ResolveBreakpoint(file, line, column, sourceFileMapper, requireExactSource, out status)`, and binds
it in every module that resolves it (a file compiled into several modules is hit in each):

- `ModuleMetadataReader.FindDocument` matches the document by full path first (the document's path
  translated through `ManagedDebugger.SourceFileMap`, the `sourceFileMap` of the launch configuration), then
  by file name (PDBs built elsewhere) — with `RequireExactSource` (the default) a document whose
  checksum differs from the client's file (edited since the build, another project's same-named
  file) is passed over and reported as `BreakpointStatus.SourceMismatch`; a document without code at
  the line is `BreakpointStatus.NoCode`;
- `SequencePointResolver` picks the sequence point: the one covering the position with the latest
  start (which naturally selects the innermost lambda), the containment rule of
  [breakpoints.md](breakpoints.md) when several start at the same position, and the next line with
  code when none covers it;
- the `ICorDebugFunctionBreakpoint` is created at that IL offset and the `Breakpoint` gets the
  resolved `Line`/`Column`/`EndLine`/`EndColumn` and a `Location` carrying the document's Source Link.

Function breakpoints parse `Namespace.Type<T>.Method<U>(int, string)` into a
`FunctionBreakpointPattern` and bind every matching method of every module, at its first sequence
point; a breakpoint can therefore hold several bindings.

When a breakpoint callback arrives (`BreakpointHandler.HandleBreakpointAsync`) the decisions are
made in this order: continue if an evaluation is running; continue if a step in progress is already
complete and the stepping thread hit the breakpoint (its `StepComplete` callback is queued right
behind and reports the stop; another thread's hit is its own stop); give the
`AsyncStepper` its breakpoints; handle the entry breakpoint; then for a user breakpoint count the
hit and check the hit condition (`BreakpointExtensions.MatchesHitCount`: `3`, `==3`, `>=3`, `<3`,
`%3`) — a hit that does not stop leaves a step in flight alone, an evaluation included: the
condition is evaluated, or a logpoint printed (`OnLogPoint`, `{expression}` placeholders evaluated in
the top frame), with the stepping thread's own stepper suspended for it and re-armed after, and a
step completing on another thread meanwhile held back and reported after it
(`ContinueAfterEvaluation`). Breakpoints resolving to one location share one runtime breakpoint and
are all hit at once; only when one of them stops — a condition that cannot be evaluated stops too,
reported with a `FailedCondition` the adapter turns into a re-reported breakpoint and a debug console
line — is every step disabled and `OnStopped` raised with
`StopReason.Breakpoint` and the ids of the breakpoints that stop ([breakpoints.md](breakpoints.md)).

## 5. Stepping

`StepAsync(threadId, kind)` is handled by `StepController`:

- `CreateStepper` builds an `ICorDebugStepper` that intercepts everything except class initializers
  and security stubs, never stops at unmapped code, honours JMC, and steps the whole *statement*:
  the IL range from the current sequence point to the next (`ModuleMetadataReader.TryGetStepRange`)
  rather than one instruction. Step out is `StepOut()`.
- On `StepComplete` (`TryCompleteStep`) the engine decides whether this is a place to stop: a step
  into a module without symbols steps out again (any other arrival there stops without a location); a
  frame with symbols but no sequence point at the offset (compiler-generated code) keeps stepping into;
  a `DebuggerHidden`/`DebuggerStepThrough` method (and `DebuggerNonUserCode` under Just My Code) is
  stepped through wherever the step landed in it; a step into a property accessor or an operator steps
  out again (`EnableStepFiltering`); a `STEP_CALL` landing in a callee's prolog steps over to its first
  statement; a hidden cleanup region (`using`/`lock` finally, `await using` dispose) is crossed, and so is a
  return from it into the stepped statement; a skipped method returning into the stepped statement resumes
  the step. Otherwise `OnStopped(StopReason.Step)`
  carries the `SourceLocation`. The full decision list is in [stepping.md](stepping.md).

`AsyncStepper` handles `await`: a plain step over an await would run until the method returns to
its caller. Using the async stepping information Roslyn writes to the PDB (yield/resume offsets),
it plants a breakpoint at every *yield* point while the plain stepper runs. If a yield point is
reached the step is cancelled, the builder's task (read from its field, or created through `ObjectIdForDebugger` at a first yield) is captured as the invocation's identity, and a breakpoint is
moved to that await's *resume* point; when that one is hit by the same invocation (the same builder
id — the thread id only stands in when the id cannot be read) an ordinary step resumes from there.
Stepping out of an async method
asks the builder for `SetNotificationForWaitCompletion(true)` and breaks in
`Task.NotifyDebuggerOfWaitCompletion`, from where a step out lands in the resumed caller.

## 6. Stops and exceptions

`OnStopped(StopInfo)` reports breakpoints, steps, the entry stop, `Debugger.Break()` and `Pause`.
`OnStopSkipped(StopInfo)` reports a breakpoint or `Debugger.Break()` reached while a function
evaluation ran, which could not stop and was continued through ([breakpoints.md](breakpoints.md)).
`Pause` is the one stop the engine raises itself: `ICorDebugProcess.Stop` produces no callback, so
after stopping it reports `StopReason.Pause` for the requested thread. A pause is refused while
the process is not running — including the moment right after an attach, when the runtime is
still delivering its synthetic attach callbacks.

Exceptions come through two callbacks, and which one raises the first-chance stop depends on
`JustMyCode` (default on). `Exception` arrives at the raise itself, first chance or unhandled: it
always raises `OnExceptionThrown` with `Unhandled`, but a first-chance one only with Just My Code
*off* — with it on, the first-chance stop is deferred to `Exception2`'s `USER_FIRST_CHANCE`
notification, when the dispatch has reached user code, and every dispatch entering user code stops
again (an exception propagating through an async chain is rethrown at each await, and each rethrow is
a new chance to look at it). An exception that never reaches user code does
not stop at all under Just My Code — the reason a "break on all exceptions" filter stays quiet for one
thrown and caught inside a library. `Exception2` also follows the dispatch for the third kind: a
first-chance notification in a user-code frame marks the thread, and when the catch handler is found
in non-user code for a marked thread the engine raises `UserUnhandled` — an exception that passed
through user code and is about to be swallowed by a library. That is also the only stop an app gets whose
framework catches everything: a MAUI page constructor runs under reflection and a native callback, the
exception is caught there and the app ends itself, and the runtime never calls it unhandled. The adapter
therefore marks the `user-unhandled` filter as on by default. An exception that crosses a native frame on
its way is raised again in the managed caller beyond it; that raise continues the first one, so the stop
still names the module of the original raise, while the thread's frames by then begin at the re-raise and
the throw site is found in the exception's recorded stack trace. The engine tells the continued raise by
the exception object: the module is captured together with the object's address, and a first-chance
notification in a non-user frame for the same object keeps it. Another exception raised there in its
place — the `TypeInitializationException` wrapping a failed type initializer, the `FileLoadException`
wrapping a failed resolve handler — is a raise of its own and names the module it was made in. The
recorded trace leaves out the frames it cannot resolve: a dynamic method has no module, and the stub a
reflection invoke calls its target through is recorded with a nil method token. User code is decided per frame
(`TryClassifyFrame`): a user module's method counts unless it, or its type, is marked
`[DebuggerNonUserCode]` (under Just My Code), `[DebuggerStepThrough]` or `[DebuggerHidden]` — a catch
block in such a method of the user's own assembly is a `UserUnhandled` stop like a library's, the
exception left the code the user is debugging. One catch in user code counts the same way: the catch
the compiler puts around the body of an async entry point or an `async void` method (or lambda). It only
hands the exception to the builder, which rethrows it where no user code can catch it — the synthesized
`<Main>` that waits for the entry point's task, the synchronization context — so the exception is
reported `UserUnhandled` at that catch, while the thread still holds the frames of the dispatch. The
compiler records that handler's IL offset in the PDB's async stepping information for exactly those
methods (`GetAsyncCatchHandlerOffset`), and a `CATCH_HANDLER_FOUND` notification whose handler offset is
that one is the signal; the catch of any other async method stays a user handler — the awaiting code
sees the exception again at its await and may handle it, and if it does not, the chain ends in one of the
recorded handlers anyway. One exception the runtime never reports as unhandled is one leaving managed code
into native frames (an `[UnmanagedCallersOnly]` callback that UIKit, GCD or libc called) in an app that
registered the Objective-C propagation hook (`ObjectiveCMarshal.Initialize`, which .NET for iOS and Mac Catalyst
do at startup): the runtime asks the hook in the first pass, unwinds to the boundary and calls the native function
the hook named — in .NET for iOS one that ends in `abort()` — and sends no unhandled, catch-handler or unwind
callback, only the first-chance ones. The engine does not stop there: the one place it could is the hook's
call in the core library, a stop in optimized code at no GC-safe point, where the runtime refuses
evaluations. In every case the host applies its
filters and calls `Continue()` when it does not want the stop — inside the callback, which the engine
records: a stop the host took abandons any step in flight, a continued exception leaves it running.
The engine does not read that back from `ICorDebugProcess.IsRunning`, which can still report the
process stopped right after a continue issued inside a callback.

## 7. Inspecting state

- `GetThreads` lists the threads announced through `CreateThread` that have managed frames (the
  runtime's own threads — the finalizer, the tiered compilation worker — have none while idle and stay
  out; while the process runs the frames cannot be walked and every thread is listed), names them
  from the managed `Thread._name` field (read directly, no evaluation), and marks the first thread
  as main so the host can label it.
- `GetStackFrames` walks the managed chains of the thread; each `StackFrameInfo` carries the
  `Namespace.Type.Method(params)` signature read from metadata, the module's name and id and the
  `SourceLocation` (with Source Link); internal and native frames are reported by kind. A nested type is
  qualified with its enclosing types, so the state machines of two methods of one name stay apart
  (`Worker.<RunAsync>d__0.MoveNext()`); the compiler's names are otherwise shown as they are. The
  location is the frame's (`GetFrameLocation`): an IP in code the compiler hid is charged to the closest
  visible statement before it, as the runtime's stack traces do — a method awaiting a call sits in the
  hidden code after its await — except inside an exception handler region (the catch around an async
  method's body, a hidden finally), where no statement runs and the frame gets no line. `IsUserCode` tells
  a frame of the user's own code (a user module, no non-user attribute, a line to show) from the rest; the
  adapter marks the rest `subtle` and their sources `deemphasize` under Just My Code, so a client
  de-emphasizes them, focuses the first user frame at a stop and places its exception widget there (the
  widget goes to the first frame whose source is not de-emphasized, and only when that is the focused one). For the thread
  stopped at an exception the list opens with the frames of the exception's recorded stack trace that the
  stack no longer holds (`StackFrameKind.Recorded`): an exception rethrown at an await, or after the
  finally blocks of a handler ran, has unwound the frames of its raise, and without them an unhandled
  exception in an async program would show nothing but the `<Main>` bridge. The runtime records a dispatch
  as it walks the stack, so the trace ends with live frames — the longest tail matching the top of the
  stack by module and method is left out and nothing is listed twice; frames hidden from stack traces and
  frames without a module are skipped as in the trace itself. A recorded frame has a source location
  (the recorded native address mapped back to an IL offset) but no state of its own: its scope holds the
  thread's current exception alone, and an expression evaluated in it runs in the thread's first live
  frame, where `$exception` is what there is to look at and the dead frame's locals are unknown names.
- `GetLocalsReference(frameId)` returns the reference of the frame's scope, zero when there is
  nothing to show. `GetVariablesAsync` then goes through `VariableProvider`:
  the current `$exception`, `this` and the arguments (for lambdas and async methods `this` is the
  generated closure or state machine, whose captured `this` and hoisted locals are listed instead),
  then the IL locals named by the PDB scopes at the current offset — a display class local stands
  for its captured variables, whose copy of a captured parameter replaces the frame's stale slot.
- Expanding a value lists its instance fields and properties, base types included up to
  `Object`/`ValueType`/`Enum`; properties are read by evaluating their getters. Every type shows its
  public members inline plus a `Non-Public members` group when non-public ones exist, and
  statics go into a `Static members` group. A `DebuggerTypeProxy` instance stands in for the
  value's own members with the real ones under `Raw View`; `DebuggerBrowsable(Never)` hides,
  `RootHidden` inlines an array's elements.
- `ValueFormatter` produces the text: escaped strings, `{int[60]}` arrays, enum names and `A | B`
  flags, `int?` nullables, decimals, and `{TypeName}` for objects. Types with a `DebuggerDisplay`
  attribute or a `ToString` override hand back a display string that `VariableProvider` renders
  fragment by fragment through the expression evaluator, each fragment's result formatted like a
  variable's value ([variables.md](variables.md)).
- `SetVariableAsync` (`VariableWriter`) assigns primitives and `null`; `SetNextStatement` moves the
  instruction pointer to the sequence point of a line in the current method.

## 8. Expression evaluation

`EvaluateAsync(expression, frameId)`:

1. `ExpressionCompiler` compiles the expression with the Roslyn expression compiler
   (rebuilt from the Roslyn sources in `DotNet.Debugging.Evaluation`) against metadata blocks built
   from the loaded modules' metadata — one module per assembly identity, preferring the frame's —
   in the frame's method context (locals, hoisted locals, constants from the PDB) or in a type
   context for `DebuggerDisplay` templates. Compiled expressions are cached until a module loads.
2. `CilInterpreter` executes the emitted method: arithmetic, conversions, branches and string
   interpolation run on the host; field reads, array access, allocations and calls go to the
   debuggee through `FuncEvalRunner`, which starts the `ICorDebugEval`, continues the process and
   pumps callbacks until the evaluation completes. The debugger intrinsics the compiler emits
   (`CreateVariable`, `GetObjectByAlias`, `GetException`) are handled in the interpreter.
3. The result is materialized as a debuggee value; an `EvaluationResult` owns the strong handle that
   keeps a reference result alive, and `EvaluateAsync` keeps it (`KeepHandle`) when the value is
   expandable, so the variables reference can release it later.

Breakpoint conditions, logpoints and `DebuggerDisplay`/`ToString` values use the same path, with
errors turned into a breakpoint stop carrying the failed condition, a logpoint placeholder left as
is, or an error-marked variable rather than a failed request.

## 9. Source Link

`ModuleMetadataReader` reads the Source Link custom debug information of the PDB
(`SourceLinkMap`: document path patterns to URLs, the longest matching pattern wins) and every
`SourceLocation` carries the URL of its document when there is one. That is all the engine does
with it. The adapter reports a document that does not exist locally with its PDB path, the URL
(`vsSourceLinkInfo`) and a `sourceReference` — a handle the `SourceLinkResolver` keeps per URL for
the whole session, when `sourceLinkOptions` allow the URL. Nothing is downloaded during the stack
trace: the client asks for the content with the `source` request when it opens the document
(`SourceHandler`), the resolver downloads it once and serves it from memory afterwards. Breakpoints
and jumps in such a document come back with the PDB path, which the engine resolves as usual.

## 10. Ending a session

`Terminate` stops a running process (`Terminate` needs it synchronized), terminates it and
disposes; `Disconnect(terminateDebuggee: false)` stops it and detaches, leaving it running.
`Dispose` releases the module metadata, deactivates every breakpoint, abandons the steppers, clears
the references, unsubscribes from the callbacks and completes the event queue — draining it by hand
because the event loop is waiting for the very lock `Dispose` runs under — and kills a process the
engine launched itself when terminating.
