using DotNet.Debugging.Common.Interop;
using DotNet.Debugging.Common.Logging;
using DotNet.Debugging.Protocol;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public abstract class Session : IProcessLogger {
    private readonly CurrentClassLogger logger;

    public ProtocolEndpoint Protocol { get; }

    protected Session(Stream input, Stream output) {
        Console.SetError(TextWriter.Null);
        Console.SetOut(TextWriter.Null);
        Console.SetIn(TextReader.Null);

        logger = new CurrentClassLogger(nameof(DebugSession));
        Protocol = new ProtocolEndpoint(input, output);
        Protocol.OnMessageLogged(LogMessage);
        Protocol.OnUnhandledException(LogError);
    }

    public T Invoke<T>(Func<T> handler) {
        try {
            return handler.Invoke();
        }
        catch (Exception ex) {
            if (ex is ProtocolException)
                throw;
            CurrentSessionLogger.Error($"[Handled] {ex.ToString()}");
            throw new ProtocolException(ex.Message);
        }
    }

    protected abstract void OnEmergencyStopReceived();
    protected abstract bool OnTraceMessageReceived();
    public void OnOutputDataReceived(string stdout) {
        SendMessageEvent(OutputCategory.Stdout, stdout);
    }
    public void OnErrorDataReceived(string stderr) {
        SendMessageEvent(OutputCategory.Stderr, stderr);
    }
    public void OnDebugDataReceived(string debug) {
        SendMessageEvent(OutputCategory.Console, debug);
    }
    public void OnImportantDataReceived(string message) {
        SendMessageEvent(OutputCategory.Important, message);
    }

    private void SendMessageEvent(OutputCategory category, string message) {
        Protocol.SendEvent(new OutputEvent { Category = category, Output = message.Trim() + Environment.NewLine });
    }
    private void LogMessage(string message) {
        logger.Debug(message);
        if (OnTraceMessageReceived())
            OnDebugDataReceived(message);
    }
    private void LogError(Exception exception) {
        logger.Error(exception);
        OnEmergencyStopReceived();
    }
}