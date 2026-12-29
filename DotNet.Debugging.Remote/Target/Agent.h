#pragma once

// Starts the agent's thread: it creates an ICorDebug from the app's own mscordbi, reaches the host and attaches the
// debugger to this process (see Agent.cpp)
void StartAgentThread();
// Holds the calling thread, the one starting the runtime, until the debugger has stopped the process or the time limit
// is over, so that no managed code runs ahead of the attach
void HoldStartup();
// Ends the hold: the debugger has stopped the process, or the agent cannot attach
void ReleaseStartup();
