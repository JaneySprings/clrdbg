using DotNet.Debugging.Adapter.Symbols;
using DotNet.Debugging.Engine.Enums;
using DotNet.Debugging.Engine.Logging;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private LaunchResponse HandleLaunchRequest(LaunchArguments arguments) {
        return Invoke(() => {
            var configuration = new LaunchConfiguration(arguments.ConfigurationProperties);
            configuration.VerifyMissingProperties();

            if (configuration.Logging.LicenseBanner)
                OnDebugDataReceived(Resources.MsgLicenseBanner);
            if (configuration.LaunchProfile != null)
                OnDebugDataReceived(string.Format(Resources.MsgLaunchProfileApplied, configuration.LaunchProfile.Id, configuration.LaunchSettingsFilePath));
            if (configuration.Logging.EngineLogging)
                DebuggerLoggingService.OnEngineMessage += OnDebugDataReceived;

            sourceLinkResolver = new SourceLinkResolver(configuration.SourceLinkOptions);
            symbolsResolver = new SymbolsResolver(configuration.SymbolOptions);
            debugAgent = configuration.CreateDebugAgent(this);

            if (configuration.Console != ConsoleType.InternalConsole && debugAgent is LaunchDebugAgent launchDebugAgent) {
                var request = launchDebugAgent.CreateRunInTerminalRequest(configuration.Console);
                Protocol.SendRequest(request, failure: error => launchDebugAgent.TerminalLauncher?.Abort(error.Message));
            }
            if (debugAgent is PipeTransportDebugAgent pipeTransportAgent) {
                pipeTransportAgent.SetConfigurationArguments(arguments);
            }

            InvokeDebugger(() => {
                session.JustMyCode = configuration.JustMyCode;
                session.RequireExactSource = configuration.RequireExactSource;
                session.SourceFileMap = configuration.SourceFileMap;
                session.EnableStepFiltering = configuration.EnableStepFiltering;
                session.AllowImplicitFuncEval = configuration.ExpressionEvaluationOptions.AllowImplicitFuncEval;
                session.AllowToString = configuration.ExpressionEvaluationOptions.AllowToString;
            });
            // Breakpoints arrive after this event, the program itself is started on 'ConfigurationDone'
            Protocol.SendEvent(new InitializedEvent());
            return new LaunchResponse();
        });
    }
}