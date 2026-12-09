using System.Text;
using DotNet.Debugging.Adapter.Terminal;
using DotNet.Debugging.Common;

namespace DotNet.Debugging.Adapter;

public class Program {
    public const string ConnectionOption = "--connection=";
    public const string PauseForDebuggerOption = "--pauseAdapterForDebugger";

    private static async Task<int> Main(string[] args) {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        Localizer.Init();

        foreach (var arg in args) {
            if (arg.StartsWith(ConnectionOption, StringComparison.OrdinalIgnoreCase))
                return TerminalHost.Run(arg.Substring(ConnectionOption.Length));
            if (arg.StartsWith(PauseForDebuggerOption, StringComparison.OrdinalIgnoreCase)) {
                while (!System.Diagnostics.Debugger.IsAttached)
                    Thread.Sleep(500);
            }
        }

        if (OperatingSystem.IsWindows() && Console.OutputEncoding.CodePage != 0)
            Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);

        var debugSession = new DebugSession(Console.OpenStandardInput(), Console.OpenStandardOutput());
        await debugSession.Protocol.RunAsync();
        return 0;
    }
}
