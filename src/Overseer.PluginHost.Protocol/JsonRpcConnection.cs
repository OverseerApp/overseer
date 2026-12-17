using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Overseer.Server.Integration.Common;

namespace Overseer.PluginHost.Protocol;

/// <summary>
/// Multiplexes JSON-RPC over a single duplex stream. Either side may call the other, and either side
/// may fire notifications, so requests are correlated by id and dispatched on background tasks.
/// Notifications are delivered in the order they arrived.
///
/// A single reader task owns the inbound stream; writes are serialized behind a gate.
/// </summary>
public sealed class JsonRpcConnection(Stream input, Stream output, Action<string>? onTransportError = null) : IAsyncDisposable
{
  readonly SemaphoreSlim _writeGate = new(1, 1);
  readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcMessage>> _pending = [];
  readonly Dictionary<string, Func<JsonRpcMessage, Task<object?>>> _handlers = new(StringComparer.Ordinal);

  // Notifications carry state (status frames) whose order matters, so they are delivered one at a
  // time by a single worker instead of racing each other on the thread pool.
  readonly Channel<JsonRpcMessage> _notifications = Channel.CreateUnbounded<JsonRpcMessage>(
    new UnboundedChannelOptions { SingleReader = true, SingleWriter = true }
  );
  Func<JsonRpcMessage, Task>? _notificationHandler;
  CancellationTokenSource _lifetime = new();
  Task? _readerTask;
  Task? _notificationTask;
  int _idCounter;
  int _disposed;

  /// <summary>
  /// Raised when the transport breaks or the peer vanishes. The argument explains why.
  /// </summary>
  public event Action<string>? TransportFailed;

  public CancellationToken ConnectionToken => _lifetime.Token;

  public void RegisterHandler(string method, Func<JsonRpcMessage, Task<object?>> handler) => _handlers[method] = handler;

  public void SetNotificationHandler(Func<JsonRpcMessage, Task> handler) => _notificationHandler = handler;

  public void Start()
  {
    _notificationTask = Task.Run(DispatchNotificationsAsync);
    _readerTask = Task.Run(ReadLoopAsync);
  }

  public async Task<JsonElement> InvokeAsync(string method, object? @params, CancellationToken cancellationToken = default)
  {
    var id = Interlocked.Increment(ref _idCounter).ToString(System.Globalization.CultureInfo.InvariantCulture);
    var tcs = new TaskCompletionSource<JsonRpcMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
    _pending[id] = tcs;

    try
    {
      await SendAsync(
        new JsonRpcMessage { Id = id, Method = method, Params = @params is null ? null : JsonSerializer.SerializeToElement(@params, RpcJson.Options) },
        cancellationToken
      );

      using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
      var response = await tcs.Task;

      if (response.Error is not null)
      {
        if (response.Error.Code == RpcErrorCodes.OverseerError)
          throw new OverseerException(response.Error.Message, response.Error.Data);

        throw new RpcRemoteException(response.Error.Code, response.Error.Message, response.Error.Data);
      }

      return response.Result ?? default;
    }
    finally
    {
      _pending.TryRemove(id, out _);
    }
  }

  public Task NotifyAsync(string method, object? @params, CancellationToken cancellationToken = default) =>
    SendAsync(
      new JsonRpcMessage { Method = method, Params = @params is null ? null : JsonSerializer.SerializeToElement(@params, RpcJson.Options) },
      cancellationToken
    );

  async Task SendAsync(JsonRpcMessage message, CancellationToken cancellationToken)
  {
    var json = JsonSerializer.Serialize(message, RpcJson.Options);
    await _writeGate.WaitAsync(cancellationToken);
    try
    {
      await WireFraming.WriteTextAsync(output, json, cancellationToken);
    }
    finally
    {
      _writeGate.Release();
    }
  }

  async Task ReadLoopAsync()
  {
    var reason = "The connection closed.";
    try
    {
      while (true)
      {
        var frame = await WireFraming.ReadAsync(input, _lifetime.Token);
        if (frame is null)
          break;

        JsonRpcMessage message;
        try
        {
          message = JsonSerializer.Deserialize<JsonRpcMessage>(frame, RpcJson.Options) ?? throw new WireProtocolException("Empty frame.");
        }
        catch (JsonException ex)
        {
          reason = $"Malformed frame: {ex.Message}";
          break;
        }

        if (message.IsResponse)
        {
          if (_pending.TryRemove(message.Id!, out var tcs))
            tcs.TrySetResult(message);
        }
        else if (message.IsRequest)
        {
          // Dispatch each request on its own task so a slow handler cannot stall the reader.
          _ = Task.Run(() => HandleRequestAsync(message));
        }
        else if (message.IsNotification)
        {
          _notifications.Writer.TryWrite(message);
        }
      }
    }
    catch (OperationCanceledException)
    {
      reason = "The connection was cancelled.";
    }
    catch (Exception ex)
    {
      reason = ex.Message;
    }

    _notifications.Writer.TryComplete();

    // Fail everything outstanding so callers do not hang forever.
    foreach (var pending in _pending)
      pending.Value.TrySetException(new IOException($"The plugin connection was lost: {reason}"));

    _pending.Clear();
    TransportFailed?.Invoke(reason);
    onTransportError?.Invoke(reason);
  }

  async Task DispatchNotificationsAsync()
  {
    try
    {
      await foreach (var message in _notifications.Reader.ReadAllAsync(_lifetime.Token))
      {
        var handler = _notificationHandler;
        if (handler is null)
          continue;

        try
        {
          await handler(message);
        }
        catch
        {
          // A failing handler must not stop delivery of the notifications behind it.
        }
      }
    }
    catch (OperationCanceledException)
    {
      // The connection is being disposed.
    }
  }

  async Task HandleRequestAsync(JsonRpcMessage message)
  {
    JsonRpcMessage response;
    try
    {
      if (!_handlers.TryGetValue(message.Method!, out var handler))
        throw new WireProtocolException($"Unknown method '{message.Method}'.");

      var result = await handler(message);
      response = new JsonRpcMessage { Id = message.Id, Result = JsonSerializer.SerializeToElement(result, RpcJson.Options) };
    }
    catch (Exception ex)
    {
      if (FindOverseerException(ex) is { } overseerEx)
      {
        response = new JsonRpcMessage
        {
          Id = message.Id,
          Error = new JsonRpcError
          {
            Code = RpcErrorCodes.OverseerError,
            Message = overseerEx.Message,
            Data = SerializeErrorData(overseerEx),
          },
        };
      }
      else
      {
        response = new JsonRpcMessage
        {
          Id = message.Id,
          Error = new JsonRpcError { Code = RpcErrorCodes.InternalError, Message = ex.Message },
        };
      }
    }

    try
    {
      await SendAsync(response, _lifetime.Token);
    }
    catch
    {
      // The transport is gone; the reader loop will report it.
    }
  }

  /// <summary>
  /// Serializes the structured properties carried by an <see cref="OverseerException"/>, or
  /// <see langword="null"/> when they cannot be serialized.
  /// </summary>
  /// <remarks>
  /// This runs inside the handler's catch block, so a throw here would escape before any response was
  /// written: request handlers run as unobserved tasks, so the caller's call would wait forever on a
  /// connection that is still open. Properties are supplementary, so dropping them is always better than
  /// swallowing the error itself.
  /// </remarks>
  static JsonElement? SerializeErrorData(OverseerException overseerEx)
  {
    if (overseerEx.Properties is null)
      return null;

    try
    {
      return JsonSerializer.SerializeToElement(overseerEx.Properties, RpcJson.Options);
    }
    catch
    {
      // Cyclic object graphs throw JsonException and an unset JsonElement throws InvalidOperationException;
      // neither is worth enumerating, because anything that fails to serialize must not be allowed to
      // propagate from here. Return the Overseer error with no data rather than no error at all.
      return null;
    }
  }

  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref _disposed, 1) != 0)
      return;

    await _lifetime.CancelAsync();

    try
    {
      if (_readerTask is not null)
        await _readerTask;

      if (_notificationTask is not null)
        await _notificationTask;
    }
    catch
    {
      // Shutdown races with the reader; nothing useful to do.
    }

    _lifetime.Dispose();
    _writeGate.Dispose();
  }

  static OverseerException? FindOverseerException(Exception ex)
  {
    for (Exception? current = ex; current is not null; current = current.InnerException)
    {
      if (current is OverseerException overseerEx)
        return overseerEx;
    }

    return null;
  }
}

/// <summary>
/// Thrown when the peer returns a JSON-RPC error.
/// </summary>
public sealed class RpcRemoteException(int code, string message, JsonElement? data) : Exception(message)
{
  public int Code { get; } = code;

  public new JsonElement? Data { get; } = data;
}
