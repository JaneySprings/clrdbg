using System.IO.Pipes;
using System.Text.Json;
using DotNet.Debugging.Common.Extensions;
using DotNet.Debugging.Engine.Interop;

namespace DotNet.Debugging.Adapter.Terminal;

public static class TerminalHost {
    private const int ConnectionTimeoutMs = 10000;

    public static int Run(string connectionPath) {
        return SafeExtensions.Invoke(1, () => {
            using var pipe = new NamedPipeClientStream(".", connectionPath, PipeDirection.InOut);
            pipe.Connect(ConnectionTimeoutMs);

            var reader = new StreamReader(pipe);
            var writer = new StreamWriter(pipe) { AutoFlush = true };
            var requestLine = reader.ReadLine();
            var request = requestLine == null ? null : JsonSerializer.Deserialize<TerminalLaunchRequest>(requestLine);
            if (request == null || string.IsNullOrEmpty(request.Program))
                return 1;

            try {
                // Created suspended: the debugger registers for the runtime of the program first, then says to let it run
                var process = DebuggeeProcess.Start(request.Program, request.Arguments, request.WorkingDirectory, request.Environment, redirectStreams: false);
                writer.WriteLine(JsonSerializer.Serialize(new TerminalLaunchResponse() { ProcessId = process.Id }));
                if (reader.ReadLine() == null) {
                    process.Kill();
                    return 1;
                }
                process.Resume?.Invoke();
                return process.Exited.GetAwaiter().GetResult() ?? 0;
            }
            catch (Exception ex) {
                writer.WriteLine(JsonSerializer.Serialize(new TerminalLaunchResponse() { Error = ex.Message }));
                return 1;
            }
        });
    }
}
