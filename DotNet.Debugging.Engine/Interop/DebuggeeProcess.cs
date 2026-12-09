using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DotNet.Debugging.CorApi;

namespace DotNet.Debugging.Engine.Interop;

// A program started the way dbgshim means a debugger to start one: created suspended, so the debugger can register for
// the startup of its runtime before anything of the program runs, and resumed after that
public sealed partial class DebuggeeProcess {
    // STD_INPUT_HANDLE of Windows, the output and the error stream follow at -11 and -12
    private const int StandardInputHandle = -10;
    private const int InterruptedError = 4;
    // FIOCLEX: the descriptor is closed in a process that is started from this one
    private static readonly nuint closeOnExecute = OperatingSystem.IsLinux() ? 0x5451u : 0x20006601u;
    private static readonly object creationLock = new object();

    public int Id { get; }
    // Lets a program run that was created suspended, null for one that runs already
    public Action? Resume { get; }
    public StreamWriter? StandardInput { get; private set; }
    public StreamReader? StandardOutput { get; private set; }
    public StreamReader? StandardError { get; private set; }
    // Completes when the program has ended, with its exit code where the system tells it
    public Task<int?> Exited { get; }

    private DebuggeeProcess(int id, Action? resume, Task<int?> exited) {
        Id = id;
        Resume = resume;
        Exited = exited;
    }

    // 'redirectStreams' makes pipes of the program's standard streams. Otherwise it shares the ones of this process,
    // which is what a program started for a terminal needs
    public static DebuggeeProcess Start(string program, IEnumerable<string> arguments, string? workingDirectory, IDictionary<string, string> environment, bool redirectStreams) {
        var commandLine = string.Join(' ', arguments.Prepend(program).Select(Quote));
        if (!redirectStreams)
            return Create(commandLine, workingDirectory, environment);

        // On Windows the program gets copies of the handles with the settings of the originals, and only inheritable
        // ones reach the processes it starts itself. Elsewhere the standard descriptors are inherited as they are
        var inheritability = OperatingSystem.IsWindows() ? HandleInheritability.Inheritable : HandleInheritability.None;
        var pipes = new[] {
            new AnonymousPipeServerStream(PipeDirection.Out, inheritability),
            new AnonymousPipeServerStream(PipeDirection.In, inheritability),
            new AnonymousPipeServerStream(PipeDirection.In, inheritability),
        };
        // dbgshim gives the new process the standard streams this process has at that moment: for that moment they are the pipes
        lock (creationLock) {
            var saved = new nint[pipes.Length];
            for (var index = 0; index < pipes.Length; index++)
                saved[index] = SwapStandardStream(index, pipes[index].ClientSafePipeHandle.DangerousGetHandle());
            try {
                var debuggee = Create(commandLine, workingDirectory, environment);
                // The program shares the console of this process, and with it the code pages of its streams
                debuggee.StandardInput = new StreamWriter(pipes[0], Console.InputEncoding) { AutoFlush = true };
                debuggee.StandardOutput = new StreamReader(pipes[1], Console.OutputEncoding);
                debuggee.StandardError = new StreamReader(pipes[2], Console.OutputEncoding);
                return debuggee;
            }
            finally {
                for (var index = 0; index < pipes.Length; index++) {
                    RestoreStandardStream(index, saved[index]);
                    pipes[index].DisposeLocalCopyOfClientHandle();
                }
            }
        }
    }
    // A program that exists already: one to attach to, or one another process has created suspended for this debugger,
    // which 'resume' asks to let it run. Throws when there is no such process
    public static DebuggeeProcess Find(int processId, Action? resume = null) {
        return new DebuggeeProcess(processId, resume, WaitForExitAsync(processId));
    }

    public void Kill() {
        // Once the program has ended, its id may belong to another process
        if (Exited.IsCompleted)
            return;
        try {
            using var process = Process.GetProcessById(Id);
            process.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) {
            // It has ended meanwhile
        }
    }

    private static DebuggeeProcess Create(string commandLine, string? workingDirectory, IDictionary<string, string> environment) {
        // Elsewhere than on Windows dbgshim starts the program in the directory of this process when the given one is not there
        if (workingDirectory != null && !Directory.Exists(workingDirectory))
            throw new DirectoryNotFoundException($"The working directory '{workingDirectory}' does not exist");

        // A launch that gives no variables passes none: the program inherits the environment as it is
        var environmentBlock = environment.Count == 0 ? IntPtr.Zero : Marshal.StringToHGlobalAnsi(GetEnvironmentBlock(environment));
        try {
            var result = DbgShim.CreateProcessForLaunch(commandLine, true, environmentBlock, workingDirectory, out var processId, out var resumeHandle);
            if (result != Cor.S_OK)
                throw new InvalidOperationException($"The program could not be started: {Marshal.GetExceptionForHR(result)?.Message} ({commandLine})");

            // Elsewhere than on Windows the exit of a child is told to its parent alone, and only once: it is waited for here
            var id = (int)processId;
            return new DebuggeeProcess(id, () => ResumeProcess(resumeHandle), OperatingSystem.IsWindows() ? WaitForExitAsync(id) : WaitForChildAsync(id));
        }
        finally {
            Marshal.FreeHGlobal(environmentBlock);
        }
    }
    private static void ResumeProcess(nint resumeHandle) {
        Marshal.ThrowExceptionForHR(DbgShim.ResumeProcess(resumeHandle));
        _ = DbgShim.CloseResumeHandle(resumeHandle);
    }
    // dbgshim takes one command line. An argument is quoted only when it has to be: a program that reads its command
    // line by itself (cmd /c) takes the quotes for part of it. A quote inside is written as \" for every system, what
    // differs is the backslashes in front of it: Windows wants those doubled, the parser dbgshim brings to the other
    // systems takes them as they are. Backslashes at the end stay outside the quotes, where both read them as they are
    private static string Quote(string argument) {
        if (argument.Length > 0 && !argument.Any(symbol => char.IsWhiteSpace(symbol) || symbol == '"'))
            return argument;

        var body = argument.TrimEnd('\\');
        var tail = argument.Substring(body.Length);
        body = OperatingSystem.IsWindows() ? Regex.Replace(body, "(\\\\*)\"", "$1$1\\\"") : body.Replace("\"", "\\\"");
        return $"\"{body}\"{tail}";
    }
    // The environment of this process with the given variables on top, in the form dbgshim takes it: 'name=value' entries
    // that each end with a zero character. dbgshim hands the block on as text of the system's code page, which on
    // Windows has not every letter
    private static string GetEnvironmentBlock(IDictionary<string, string> environment) {
        var variables = new SortedDictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
            variables[(string)variable.Key] = (string?)variable.Value ?? string.Empty;
        foreach (var (name, value) in environment)
            variables[name] = value;
        return string.Concat(variables.Select(variable => $"{variable.Key}={variable.Value}\0"));
    }
    // Returns what the stream was, for 'RestoreStandardStream'
    private static nint SwapStandardStream(int index, nint stream) {
        if (OperatingSystem.IsWindows()) {
            var handle = GetStdHandle(StandardInputHandle - index);
            SetStdHandle(StandardInputHandle - index, stream);
            return handle;
        }
        // The copy is not for the new process: of the streams it gets only what is at the standard numbers
        var copy = Duplicate(index);
        _ = Control(copy, closeOnExecute);
        _ = Duplicate(stream.ToInt32(), index);
        return copy;
    }
    private static void RestoreStandardStream(int index, nint saved) {
        if (OperatingSystem.IsWindows()) {
            SetStdHandle(StandardInputHandle - index, saved);
            return;
        }
        _ = Duplicate(saved.ToInt32(), index);
        _ = Close(saved.ToInt32());
    }
    // The process is opened before this returns, so one that is not there or may not be touched fails the caller
    // and not the task
    private static Task<int?> WaitForExitAsync(int processId) {
        var process = Process.GetProcessById(processId);
        // Windows tells the exit code to a handle that was opened while the process lived, another system to the parent alone
        if (OperatingSystem.IsWindows())
            _ = process.SafeHandle;
        return WaitForExitAsync(process);
    }
    private static async Task<int?> WaitForExitAsync(Process process) {
        using (process) {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return OperatingSystem.IsWindows() ? process.ExitCode : null;
        }
    }
    private static Task<int?> WaitForChildAsync(int processId) {
        return Task.Factory.StartNew<int?>(() => {
            int result, status;
            do {
                result = WaitForChild(processId, out status, 0);
            } while (result == -1 && Marshal.GetLastPInvokeError() == InterruptedError);

            // Nothing is known when the debugging interface of the runtime, which waits for the same child, was told first
            if (result != processId)
                return null;
            // The exit status, or the signal that ended the program the way a shell tells it
            var signal = status & 0x7f;
            return signal == 0 ? (status >> 8) & 0xff : 128 + signal;
        }, TaskCreationOptions.LongRunning);
    }

    [LibraryImport("libc", EntryPoint = "dup")]
    private static partial int Duplicate(int descriptor);
    [LibraryImport("libc", EntryPoint = "dup2")]
    private static partial int Duplicate(int descriptor, int target);
    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);
    [LibraryImport("libc", EntryPoint = "ioctl")]
    private static partial int Control(int descriptor, nuint request);
    [LibraryImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static partial int WaitForChild(int processId, out int status, int options);
    [LibraryImport("kernel32")]
    private static partial nint GetStdHandle(int standardHandle);
    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int standardHandle, nint handle);
}
