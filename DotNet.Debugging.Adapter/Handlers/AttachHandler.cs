using DotNet.Debugging.Adapter.Symbols;
using DotNet.Debugging.Engine.Logging;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Adapter;

public partial class DebugSession {
    private AttachResponse HandleAttachRequest(AttachArguments arguments) {
        return Invoke(() => {
            var configuration = new AttachConfiguration(arguments.ConfigurationProperties);
            configuration.VerifyMissingProperties();

            if (configuration.Logging.LicenseBanner)
                OnDebugDataReceived(Resources.MsgLicenseBanner);
            if (configuration.Logging.EngineLogging)
                DebuggerLoggingService.OnEngineMessage += OnDebugDataReceived;

            debugAgent = configuration.CreateDebugAgent(this);
            sourceLinkResolver = new SourceLinkResolver(configuration.SourceLinkOptions);
            symbolsResolver = new SymbolsResolver(configuration.SymbolOptions);

            if (debugAgent is PipeTransportDebugAgent pipeTransportAgent)
                pipeTransportAgent.SetConfigurationArguments(arguments);

            InvokeDebugger(() => {
                session.JustMyCode = configuration.JustMyCode;
                session.RequireExactSource = configuration.RequireExactSource;
                session.SourceFileMap = configuration.SourceFileMap;
                session.EnableStepFiltering = configuration.EnableStepFiltering;
                session.AllowImplicitFuncEval = configuration.ExpressionEvaluationOptions.AllowImplicitFuncEval;
                session.AllowToString = configuration.ExpressionEvaluationOptions.AllowToString;
            });
            // Breakpoints arrive after this event, the attach itself is made on 'ConfigurationDone'
            Protocol.SendEvent(new InitializedEvent());
            return new AttachResponse();
        });
    }
}