using System.Collections.Concurrent;
using System.Text.Json;
using DotNet.Debugging.Common.Logging;
using DotNet.Debugging.Protocol.Models;

namespace DotNet.Debugging.Protocol;

// The requests of the other side are handled one at a time, in the order they came. Its responses and events are
// delivered as they are read, so their handlers must not wait for anything that comes later in the conversation
public class ProtocolEndpoint {
    private static readonly TimeSpan exitTimeout = TimeSpan.FromSeconds(5);

    private readonly ProtocolConnection connection;
    private readonly ConcurrentDictionary<string, Func<JsonElement?, object>> requestHandlers;
    private readonly ConcurrentDictionary<string, Action<JsonElement?>> eventHandlers;
    private readonly ConcurrentDictionary<int, Action<ProtocolMessage>> pendingRequests;
    private readonly List<Func<ProtocolMessage, bool>> requestCallbacks;
    private readonly List<Action<ProtocolMessage>> eventCallbacks;
    private readonly List<Action<string>> logCallbacks;
    private readonly List<Action<Exception>> unhandledExceptionCallbacks;
    private readonly BlockingCollection<ProtocolMessage> requestQueue;
    private readonly CancellationTokenSource lifetimeTokenSource;
    private readonly TaskCompletionSource exitTaskSource;
    private readonly object eventLock;
    private List<ProtocolMessage>? heldEvents;
    private int lastSequence;
    private int isStarted;

    public bool IsRunning => isStarted != 0 && !exitTaskSource.Task.IsCompleted;

    public ProtocolEndpoint(Stream input, Stream output) {
        connection = new ProtocolConnection(input, output);
        requestHandlers = new ConcurrentDictionary<string, Func<JsonElement?, object>>();
        eventHandlers = new ConcurrentDictionary<string, Action<JsonElement?>>();
        pendingRequests = new ConcurrentDictionary<int, Action<ProtocolMessage>>();
        requestCallbacks = new List<Func<ProtocolMessage, bool>>();
        eventCallbacks = new List<Action<ProtocolMessage>>();
        logCallbacks = new List<Action<string>>();
        unhandledExceptionCallbacks = new List<Action<Exception>>();
        requestQueue = new BlockingCollection<ProtocolMessage>();
        lifetimeTokenSource = new CancellationTokenSource();
        exitTaskSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        eventLock = new object();
    }

    public void AddRequestHandler<TArguments, TResponse>(Func<TArguments, TResponse> handler) where TArguments : RequestArguments, new() where TResponse : class {
        var command = new TArguments().Command;
        requestHandlers[command] = arguments => handler.Invoke(DeserializeArguments<TArguments>(command, arguments));
    }
    public void AddEventHandler<TEvent>(Action<TEvent> handler) where TEvent : DebugEvent, new() {
        eventHandlers[new TEvent().Type] = body => handler.Invoke(ProtocolSerializer.Deserialize<TEvent>(body));
    }
    public void OnRequestReceived(Func<ProtocolMessage, bool> callback) {
        requestCallbacks.Add(callback);
    }
    public void OnEventReceived(Action<ProtocolMessage> callback) {
        eventCallbacks.Add(callback);
    }
    public void OnMessageLogged(Action<string> callback) {
        logCallbacks.Add(callback);
    }
    public void OnUnhandledException(Action<Exception> callback) {
        unhandledExceptionCallbacks.Add(callback);
    }

    public async Task RunAsync() {
        if (Interlocked.Exchange(ref isStarted, 1) != 0)
            throw new InvalidOperationException("The conversation is already running.");

        var dispatchTask = Task.Factory.StartNew(DispatchRequests, TaskCreationOptions.LongRunning);
        _ = Task.Run(ReadMessagesAsync);
        await exitTaskSource.Task.ConfigureAwait(false);

        requestQueue.CompleteAdding();
        lifetimeTokenSource.Cancel();
        foreach (var sequence in pendingRequests.Keys)
            CompleteRequest(sequence, CreateClosedResponse());
        await Task.WhenAny(dispatchTask, Task.Delay(exitTimeout)).ConfigureAwait(false);
    }
    public void Stop() {
        exitTaskSource.TrySetResult();
    }

    public void SendEvent(DebugEvent debugEvent) {
        SendEvent(debugEvent.Type, ProtocolSerializer.Serialize(debugEvent));
    }
    public void SendEvent(ProtocolMessage debugEvent) {
        SendEvent(debugEvent.Event, debugEvent.Body);
    }
    public void SendRequest(RequestArguments arguments, Action<ProtocolException>? failure = null) {
        SendRequest(CreateRequest(arguments), response => {
            if (response.Success != true)
                failure?.Invoke(CreateException(response));
        });
    }
    public void SendRequestSync(RequestArguments arguments) {
        WaitForResponse(CreateRequest(arguments));
    }
    public void SendRequestSync(ProtocolMessage request) {
        WaitForResponse(request);
    }
    public TResponse SendRequestSync<TResponse>(RequestArguments arguments) where TResponse : class, new() {
        var response = WaitForResponse(CreateRequest(arguments));
        try {
            return ProtocolSerializer.Deserialize<TResponse>(response.Body);
        }
        catch (JsonException e) {
            throw new ProtocolException($"The response to the request '{arguments.Command}' is invalid: {e.Message}");
        }
    }
    public void SendRequest(ProtocolMessage request, Action<ProtocolMessage> completion) {
        var sequence = Interlocked.Increment(ref lastSequence);
        pendingRequests[sequence] = completion;
        Send(new ProtocolMessage { Seq = sequence, Type = ProtocolMessage.RequestType, Command = request.Command, Arguments = request.Arguments });
        // The conversation may have ended meanwhile, with nobody left to answer
        if (exitTaskSource.Task.IsCompleted)
            CompleteRequest(sequence, CreateClosedResponse());
    }
    public void SendResponse(ProtocolMessage request, ProtocolMessage response) {
        SendResponse(request, response.Success == true, response.Message, response.Body);
    }

    private async Task ReadMessagesAsync() {
        try {
            while (!exitTaskSource.Task.IsCompleted) {
                ProtocolMessage? message;
                try {
                    message = await connection.ReadAsync(lifetimeTokenSource.Token).ConfigureAwait(false);
                }
                catch (JsonException e) {
                    CurrentSessionLogger.Error($"Invalid message received: {e.Message}");
                    continue;
                }

                if (message == null)
                    break;
                AcceptMessage(message);
            }
        }
        catch (Exception e) {
            RaiseUnhandledException(e);
        }
        finally {
            exitTaskSource.TrySetResult();
        }
    }
    // A response or an event must not wait for the requests in the queue: the handler of one may be waiting for exactly that
    private void AcceptMessage(ProtocolMessage message) {
        Log("<--", message);
        try {
            switch (message.Type) {
                case ProtocolMessage.RequestType:
                    if (!requestQueue.IsAddingCompleted)
                        requestQueue.Add(message);
                    break;
                case ProtocolMessage.ResponseType:
                    if (message.RequestSeq != null)
                        CompleteRequest(message.RequestSeq.Value, message);
                    break;
                case ProtocolMessage.EventType:
                    HandleEvent(message);
                    break;
            }
        }
        catch (Exception e) {
            CurrentSessionLogger.Error(e);
        }
    }
    private void DispatchRequests() {
        try {
            foreach (var request in requestQueue.GetConsumingEnumerable()) {
                if (exitTaskSource.Task.IsCompleted)
                    break;
                HandleRequest(request);
            }
        }
        catch (Exception e) {
            RaiseUnhandledException(e);
        }
    }

    private void HandleRequest(ProtocolMessage request) {
        if (IsAnsweredElsewhere(request))
            return;

        lock (eventLock)
            heldEvents = new List<ProtocolMessage>();
        try {
            if (request.Command == null || !requestHandlers.TryGetValue(request.Command, out var handler))
                throw new ProtocolException($"The request '{request.Command}' is not supported.");

            SendResponse(request, true, null, ProtocolSerializer.Serialize(handler.Invoke(request.Arguments)));
        }
        catch (Exception e) {
            // Only a ProtocolException is an answer written for the user, any other one is a defect that is worth a record
            if (e is not ProtocolException)
                CurrentSessionLogger.Error(e);

            var error = new ErrorResponse { Error = new ErrorMessage { Format = e.Message } };
            SendResponse(request, false, e.Message, ProtocolSerializer.Serialize(error));
        }
        finally {
            lock (eventLock) {
                heldEvents?.ForEach(Send);
                heldEvents = null;
            }
        }
    }
    private bool IsAnsweredElsewhere(ProtocolMessage request) {
        try {
            return requestCallbacks.Any(callback => callback.Invoke(request));
        }
        catch (Exception e) {
            CurrentSessionLogger.Error(e);
            return false;
        }
    }
    private void HandleEvent(ProtocolMessage message) {
        foreach (var callback in eventCallbacks)
            callback.Invoke(message);

        if (message.Event != null && eventHandlers.TryGetValue(message.Event, out var handler))
            handler.Invoke(message.Body);
    }
    private ProtocolMessage WaitForResponse(ProtocolMessage request) {
        var responseSource = new TaskCompletionSource<ProtocolMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        SendRequest(request, responseSource.SetResult);

        var response = responseSource.Task.GetAwaiter().GetResult();
        if (response.Success != true)
            throw CreateException(response);
        return response;
    }
    private void CompleteRequest(int sequence, ProtocolMessage response) {
        if (pendingRequests.TryRemove(sequence, out var completion))
            completion.Invoke(response);
    }

    // What a request brings about is told after its response: a client that hears of a stop before it knows that
    // the step was taken would count the debuggee as running. Output is not held back, it changes nothing
    private void SendEvent(string? type, JsonElement? body) {
        var message = new ProtocolMessage { Type = ProtocolMessage.EventType, Event = type, Body = body };
        lock (eventLock) {
            if (heldEvents != null && type != Events.Output)
                heldEvents.Add(message);
            else
                Send(message);
        }
    }
    private void SendResponse(ProtocolMessage request, bool success, string? message, JsonElement? body) {
        Send(new ProtocolMessage { Type = ProtocolMessage.ResponseType, RequestSeq = request.Seq, Command = request.Command, Success = success, Message = message, Body = body });
        // The one request that is answered and then obeyed: there is nothing left to talk about
        if (request.Command == Commands.Disconnect)
            Stop();
    }
    private void Send(ProtocolMessage message) {
        if (exitTaskSource.Task.IsCompleted)
            return;
        if (message.Seq == 0)
            message.Seq = Interlocked.Increment(ref lastSequence);

        connection.Write(message);
        Log("-->", message);
    }
    private void Log(string direction, ProtocolMessage message) {
        // Output events are left out: the log itself may travel as one
        if (logCallbacks.Count == 0 || message.Event == Events.Output)
            return;

        var text = $"{direction} {message}";
        foreach (var callback in logCallbacks)
            callback.Invoke(text);
    }
    private void RaiseUnhandledException(Exception exception) {
        if (unhandledExceptionCallbacks.Count == 0)
            CurrentSessionLogger.Error(exception);

        foreach (var callback in unhandledExceptionCallbacks)
            callback.Invoke(exception);
    }

    private static TArguments DeserializeArguments<TArguments>(string command, JsonElement? arguments) where TArguments : class, new() {
        try {
            return ProtocolSerializer.Deserialize<TArguments>(arguments);
        }
        catch (JsonException e) {
            throw new ProtocolException($"The arguments of the request '{command}' are invalid: {e.Message}");
        }
    }
    private static ProtocolMessage CreateRequest(RequestArguments arguments) {
        return new ProtocolMessage { Command = arguments.Command, Arguments = ProtocolSerializer.Serialize(arguments) };
    }
    private static ProtocolException CreateException(ProtocolMessage response) {
        return new ProtocolException(response.Message ?? "The request has failed.");
    }
    private static ProtocolMessage CreateClosedResponse() {
        return new ProtocolMessage { Type = ProtocolMessage.ResponseType, Success = false, Message = "The connection is closed." };
    }
}
