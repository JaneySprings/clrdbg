# Process lifecycle and the callback loop

`ManagedDebugger` owns three native objects — the `ICorDebug` obtained from dbgshim, the
`ICorDebugProcess` it debugs and the `CorDebugManagedCallback` the runtime reports into — plus,
for a launch, the `System.Diagnostics.Process` it started. This page covers how those come to
exist, how the runtime's callbacks reach the engine, and how a session ends.
The request-by-request walk-through is in [debugging.md](debugging.md).

## 1. Obtaining the process

All three start paths — `LaunchAsync`, `AttachAsync` and `AttachRemote` — start the debuggee when
called; the host calls them after the client has sent its breakpoints (the adapter's `configurationDone`).

### Local processes: `DbgShimHost.AttachAsync`

Attaching to a local process — launched or not — goes through dbgshim's runtime-startup
notification rather than a direct `ICorDebug` creation:

```
RegisterForRuntimeStartup(pid, &OnRuntimeStartup)   ── registration (synchronous)
DebuggeeProcess.Resume()                             ── a launched debuggee, created suspended
        │  runtime starts, dbgshim's helper thread invokes
        ▼
OnRuntimeStartup(ICorDebug*)  [UnmanagedCallersOnly]
    Initialize(); SetManagedHandler(callbacks); process = DebugActiveProcess(pid)
    completion.SetResult()                           ── or SetException: nothing may escape the callback
        │
        ▼
await completion; UnregisterForRuntimeStartup(token)
```

These details are load-bearing:

- **The attach happens inside the callback.** dbgshim lets the parked runtime continue the moment the
  callback returns. On Unix the runtime then marks itself debugger-attached and blocks until the
  debugger continues, so a late `DebugActiveProcess` would still work — but on Windows nothing holds it,
  and a short program can be exiting by the time a post-callback attach reaches it (`E_ACCESSDENIED`).
  Attaching while the runtime is still in its startup handshake works everywhere.
- **A launched program is created suspended.** `DebuggeeProcess.Start` creates it through dbgshim's
  `CreateProcessForLaunch`, the way dbgshim means a debugger to: nothing of the program runs until
  `ResumeProcess`. `DbgShimHost.AttachAsync` resumes it at the point where the startup of its runtime can
  no longer be missed. On macOS and Linux that is right after the registration
  (`RegisterForRuntimeStartup`). On Windows dbgshim looks into a process the moment it is registered for,
  and one that has not run yet has nothing to look into — Windows says so in a way dbgshim tries again on,
  Wine in a way it gives up on — so there the event the runtime signals at startup is taken first
  (`GetStartupNotificationEvent`), the program is resumed, and the registration is made when the event
  has come: the runtime waits for the debugger from then on. Nothing is put into the program's
  environment and nothing is sent to it: a process the program starts is not touched in any way. The
  completion source of the registration runs its continuation asynchronously so the engine never
  continues on dbgshim's helper thread, which `Unregister` waits for.
- **Neither a launch nor an attach waits for the runtime.** `LaunchAsync` and `Attach` return once the
  registration is under way; the wait for the startup report runs in the background
  (`WaitForRuntimeAsync`), so the session can be stopped at any time. A host may start its runtime late
  (godot), and a program may never start one in its own process: a native program, a host that cannot
  find its framework, a script that only starts the real program. A program of that kind, launched or
  attached to, runs undebugged, and when it exits the session ends with a console note, the exit code
  where it is known and the usual `OnExited`: the engine watches the process itself until its runtime is
  attached to, after that the runtime's own exit event ends the session. An attach that fails while the
  program goes on running is told through `OnDetached`. Nobody holds the lock while
  the runtime is awaited, so the startup callback takes it itself (`AttachToRuntime`): requests stay out
  during the attach and the runtime's first events are handled only once it is in place.
  `OnProcessStarted` is raised there, so it means "the debugger is attached". A target somebody started
  with `DOTNET_DefaultDiagnosticPortSuspend` is not resumed by the debugger: it is attached to when a
  diagnostics tool has let its runtime go.
- **What dbgshim's creation leaves to the debugger.** `CreateProcessForLaunch` takes one command line
  and one environment block and gives the new process the standard streams its creator has at that
  moment, so `DebuggeeProcess` does three things around it. It swaps the standard streams of the
  debugger's process for pipes while the program is created (under a lock; the copies it keeps of the
  real ones are closed to the new process) — the adapter's protocol streams are not affected, .NET
  opens them on duplicates. It quotes the arguments that need it for the parser on the other side: `\"`
  for a quote everywhere, backslashes in front of one doubled only on Windows, trailing backslashes
  outside the quotes. And on macOS and Linux it waits for the child itself (`waitpid` on a thread of its own):
  there the exit of a child is told to its parent once, and the runtime's debugging interface waits for
  the same child — when that one is told first, the exit code is not known. Three smaller things follow
  what `System.Diagnostics.Process` does: the pipes are read and written in the code pages of the
  console the program shares with the debugger, a working directory that does not exist fails the launch
  (dbgshim would start the program in the debugger's directory on macOS and Linux), and a process to
  watch is opened before the request is answered, so an attach to a process that is not there fails at
  once.
- **Windows: two settings and two limits.** The adapter sets the code pages of its console to UTF-8
  when it starts, so a program launched for the debug console writes and reads every letter; without a
  console (under Wine) there is nothing to set and the program writes in the system's code page, which
  is then what the pipes are read in. The pipe handles are inheritable: the program gets copies of the
  debugger's standard handles with the settings of the originals, and only inheritable ones reach the
  processes it starts itself. The limits come with dbgshim's creation and are left as they are: the
  environment block is handed on in the system's ANSI code page, so a variable loses the letters that
  page does not have (the inherited ones too), and a program of the GUI subsystem (WPF, WinForms)
  started through its `.exe` gets no standard streams, so what it writes to the console is not captured
  — started through its `.dll` the host is a console program and it is.
- **A terminal launch creates the program in the terminal.** `TerminalHost` runs in the client's
  terminal, creates the program suspended there (it shares the terminal's streams), reports its id and
  waits; the debugger registers for the runtime and tells the host to resume
  (`LaunchRequest.Resume`). The exit code of such a program is not the debugger's to ask for on macOS
  and Linux, where it is another process's child.

Only one registration can be in flight (a static slot); a second concurrent attach throws.

A **terminal launch** (`ConsoleType.IntegratedTerminal`/`ExternalTerminal`) asks the host to start
the program through the `OnTerminalLaunchRequested` event — off the request thread, as the adapter's
implementation blocks on the client's `runInTerminal` response — and attaches to the pid the
subscriber sets on the `LaunchRequest`, the same way.

### Remote processes: `DbgShimHost.CreateRemote`

Mobile and maccatalyst targets have no local pid. `RegisterForRuntimeStartupRemotePort(address, port,
platform, isServer, mscordbiPath, assembliesPath)` returns an `ICorDebug` whose transport already
listens (or connects) on the given port using the target-matched `libmscordbi`. The engine sets the
managed handler, invokes `onListenerReady` — the adapter launches the on-device app with the
`CORECLR_REMOTE_DEBUGGER_*` environment that makes its profiler connect back — and calls
`DebugActiveProcess(0)`, which is expected to throw: the `ICorDebugProcess` arrives through the
`CreateProcess` callback instead (`ProcessHandler.HandleProcessCreated`), and only then is `ProcessId`
known.

`assembliesPath` is the `;` separated list the adapter composes from the launch's `assetsPath` and the folder of
the host library. Module paths reported by the device are mapped into those folders by file name, so the engine reads
metadata and symbols from the local copy of the bundle; `docs/remote/README.md` says what `assetsPath` must point to
on each platform and how a wrong folder shows up in the log.

### Debuggee output

A launched process has stdout/stderr redirected. Two background pumps (`PumpOutputAsync`, one per
stream) forward whatever `ReadAsync` returns through `OnOutput` as raw chunks — deliberately neither
split into lines nor newline-terminated: an unterminated prompt such as `Enter name: ` has to reach the
client before the debuggee blocks on reading the answer, and a line-based pump would hold it back until
the newline that only arrives after the user has answered. Whatever a pump throws is logged rather than
taking the adapter down. Attached processes keep their own console.

## 2. The callback loop

```
runtime thread ──► CorDebugManagedCallback.OnAnyEvent ──► Channel<CorDebugManagedCallbackEventArgs>
                                                                   │
   ProcessEventQueueAsync:  WaitToReadAsync ─► lock ─► TryRead ─► DispatchEventAsync ─► unlock
   InvokeAsync(request):    lock ─► drain queue (DispatchEventAsync each) ─► request ─► unlock
   FuncEvalRunner:          (lock held) Continue ─► WaitForEvalEventAsync: DispatchEventAsync until EvalComplete/EvalException
```

- The runtime raises callbacks on its own thread and stays stopped until the debugger continues.
  The engine does nothing on that thread but queue the event.
- The background loop dispatches one event at a time under the `SemaphoreSlim`. A request
  (`InvokeAsync`) takes the same lock and first drains whatever is queued, so the state it inspects
  is current — a stop that has happened is never reported after the request that should have seen it.
- `DispatchEventAsync` routes by event type (`Handlers/`); every handler finishes either with
  `ContinueProcess()` (the debuggee keeps running) or by raising `OnStopped`/`OnExceptionThrown`
  (the debuggee stays stopped). `EvalComplete`/`EvalException` are not continued: the evaluation that
  started them is waiting for them. Any other callback kind is continued unchanged.
- A handler that throws is logged and, if the process is stopped, continued — a broken handler must
  not leave the debuggee hung.
- While a function evaluation runs (`IsEvaluating`), `WaitForEvalEventAsync` keeps dispatching the
  callbacks that arrive — module loads, thread creation, but also breakpoints and exceptions hit by
  the evaluated code, which `BreakpointHandler`/`ExceptionHandler` continue straight away (a user's
  breakpoint or a `Debugger.Break()` is reported as skipped through `OnStopSkipped` first).

The lock is the only synchronization in the engine. The managers are plain dictionaries, and the
rule that follows from "everything runs under the lock, sometimes across an `await`" is: objects
obtained from `ICorDebug` before an `await` (frames, non-handle values) are stale after it, because
the await may have continued the debuggee.

## 3. Stopping and continuing

| Operation | What happens |
|---|---|
| `ContinueProcess()` (internal) | `ICorDebugProcess.Continue(false)`, nothing else. Used by handlers and internal re-steps. |
| `Continue()` | Clears the variables references (releasing their debuggee handles) and frame ids, then continues, tolerating `CORDBG_E_SUPERFLOUS_CONTINUE`. |
| `StepAsync(threadId, kind)` | Sets the step up (`StepController`), clears references, continues. See [stepping.md](stepping.md). |
| `Pause(threadId)` | `ICorDebugProcess.Stop(0)` and a synthetic `OnStopped(StopReason.Pause)`: `Stop` produces no callback. The stop names the requested thread when it has managed frames, else the first thread that has (an idle Android main thread sits in Java and is not listed). Refused with an exception when `IsRunning` is false — including the moment right after an attach, when the runtime still reports itself stopped while delivering its synthetic attach callbacks; the state clears in a moment and the client can ask again. |

`IsRunning` is `ICorDebugProcess.IsRunning`, with a failed read counting as not running.

## 4. Threads

`CreateThread`/`ExitThread` maintain the `threads` dictionary (the first thread a launched runtime announces is the main thread; after an attach, which
announces the existing threads in the runtime's own order, the main thread is told by its id: the process id on
Linux and Android, the lowest id on Apple platforms; a local Windows attach announces them in an arbitrary order
and its ids say nothing, so the system is asked for the oldest thread of the process), and `GetThread(id)` answers from it: `ICorDebugThread` objects stay valid until the thread
exits, and `ICorDebugProcess.GetThread` is not implemented by the remote (mobile) transport.
`GetThreads` lists the dictionary's threads that have managed frames (`HasManagedFrames`): the
runtime's own threads — the finalizer, the tiered compilation worker — have none while idle, whether
or not they raised `CreateThread` (the process enumerates some that never did), and a client could
show nothing for them; while the process runs the frames cannot be walked, and every thread is
listed. Thread names are read without running code, from the managed `Thread._name` field of the thread
object. `ThreadInfo.IsMain` lets the host label an unnamed main thread.

## 5. Exit and disposal

`ExitProcess` reports `OnExited` with the exit code of a launched process — the runtime is shutting
down, so the engine waits up to two seconds for the OS process to finish before reading it. The code is
null when the engine cannot read it: a process attached to or started in a terminal is not its child,
and a remote debuggee's exit is its agent's connection dropping, which an app that crashed could not
precede with anything. The adapter then reports the exit without an `exited` event, and a host that
needs the code sees it is unknown rather than 0. Nothing is continued afterwards.

`Terminate()` stops a running process first (`ICorDebugProcess.Terminate` requires a synchronized
process), terminates it and disposes. `Disconnect(terminateDebuggee: false)` stops and detaches.
`Dispose` then, in order: releases the module metadata readers, deactivates every breakpoint
(`BreakpointManager.Clear`, stopping at `CORDBG_E_PROCESS_TERMINATED`), drops the entry breakpoint,
abandons the steppers, clears the references, unsubscribes from the callbacks and completes the
event queue — draining it by hand, because the event loop is blocked on the very lock `Dispose`
runs under and exits once that lock is released — detaches, and kills the launched process when
terminating.
