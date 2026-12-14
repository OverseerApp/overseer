using System.Diagnostics;
using global::System.Text.Json;
using System.IO.Pipes;
using log4net;
using Overseer.PluginHost.Protocol;

namespace Overseer.Server.Plugins;

/// <summary>
/// Owns one plugin host process: launches it, accepts and authenticates its pipe connection, and
/// watches it so a crash is turned into a restart rather than a server fault.
///
/// A native crash inside a plugin (Emgu.CV / ONNX in PrintGuard, for example) is not catchable in
/// managed code, so the supervisor treats a vanished process as an expected event.
/// </summary>
public sealed class PluginProcessSupervisor(string pluginId, string pluginDirectory, TimeSpan startupTimeout) : IAsyncDisposable
{
  static readonly ILog Log = LogManager.GetLogger(typeof(PluginProcessSupervisor));

  /// <summary>
  /// How long a plugin may go without a heartbeat before it is considered unresponsive.
  /// </summary>
  static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(45);

  /// <summary>
  /// How long a restarted plugin must stay connected before its crashes stop counting toward parking.
  /// </summary>
  static readonly TimeSpan StableInterval = TimeSpan.FromMinutes(5);

  static readonly TimeSpan[] Backoff = [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];

  const int MaxConsecutiveFailures = 5;

  readonly CancellationTokenSource _lifetime = new();
  readonly SemaphoreSlim _startGate = new(1, 1);

  Process? _process;
  NamedPipeServerStream? _pipe;
  JsonRpcConnection? _connection;
  string? _nonce;
  DateTime _lastHeartbeat;
  DateTime _connectedAt;
  int _consecutiveFailures;
  int _restartCount;
  int _generation;
  Task? _watchdogTask;
  CancellationTokenSource? _watchdogCts;
  Task? _acceptTask;
  bool _parked;
  bool _disposed;
  bool _suppressFault;

  public string PluginId { get; } = pluginId;

  public string PluginDirectory { get; } = pluginDirectory;

  public JsonRpcConnection? Connection => _connection;

  /// <summary>
  /// True once restarts have been abandoned; the plugin needs a manual restart.
  /// </summary>
  public bool IsParked => _parked;

  public int RestartCount => _restartCount;

  /// <summary>
  /// Raised when the connection drops. The runtime uses this to mark itself degraded and schedule a restart.
  /// </summary>
  public event Action<string>? ConnectionLost;

  /// <summary>
  /// Launches the host process and returns once the handshake has completed.
  /// </summary>
  public async Task<JsonRpcConnection> StartAsync(CancellationToken cancellationToken = default)
  {
    await _startGate.WaitAsync(cancellationToken);
    try
    {
      if (_connection is not null)
        return _connection;

      var generation = Interlocked.Increment(ref _generation);
      var connectionLostReported = 0;
      void ReportConnectionLost(string reason)
      {
        if (generation != Volatile.Read(ref _generation) || Interlocked.Exchange(ref connectionLostReported, 1) != 0)
          return;

        if (generation == Volatile.Read(ref _generation))
          OnConnectionLost(reason);
      }

      var pipeName = PluginPipes.CreateName(PluginId);
      _nonce = Guid.NewGuid().ToString("N");

      var pipe = PluginPipes.CreateServer(pipeName);
      _pipe = pipe;

      _process = StartHostProcess(pipeName);
      _acceptTask = pipe.WaitForConnectionAsync(_lifetime.Token);

      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
      timeout.CancelAfter(startupTimeout);

      try
      {
        await _acceptTask.WaitAsync(timeout.Token);
      }
      catch (OperationCanceledException)
      {
        // Nobody connected: the process died during startup or could not find the pipe.
        throw new PluginLoadException(PluginId, $"The plugin host did not connect within {startupTimeout.TotalSeconds:0} seconds.");
      }

      // The first frame must be the ready notification carrying our nonce. Anything else means some
      // other local process guessed the pipe name, so refuse it before running any plugin code.
      _connection = new JsonRpcConnection(pipe, pipe);
      var ready = await ReadHandshakeAsync(_connection, timeout.Token);

      if (!string.Equals(ready.Nonce, _nonce, StringComparison.Ordinal))
        throw new PluginLoadException(PluginId, "The plugin host failed the connection handshake.");

      // ReadHandshakeAsync already started the reader; starting it twice would put two readers on the
      // same stream and desynchronize the framing.
      _connection.TransportFailed += reason => ReportConnectionLost($"The plugin connection closed: {reason}");
      _lastHeartbeat = DateTime.UtcNow;
      _connectedAt = _lastHeartbeat;

      // The failure count is not reset here: a plugin that connects and then crashes again would
      // otherwise never back off or get parked. The watchdog resets it once the plugin stays up.
      _watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
      _watchdogTask = Task.Run(() => WatchdogAsync(generation, ReportConnectionLost, _watchdogCts.Token));

      Log.Info($"Started plugin host for '{PluginId}' (pid {_process.Id}).");
      return _connection;
    }
    finally
    {
      _startGate.Release();
    }
  }

  /// <summary>
  /// Asks the host to shut down, then kills it if it lingers.
  /// </summary>
  public async Task StopAsync(CancellationToken cancellationToken = default)
  {
    var connection = _connection;
    if (connection is not null)
    {
      try
      {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await connection.InvokeAsync(RpcMethods.Shutdown, new ShutdownRequest("The server is stopping the plugin."), timeout.Token);
      }
      catch (Exception ex)
      {
        Log.Debug($"Plugin {PluginId} did not acknowledge shutdown: {ex.Message}");
      }
    }

    await TearDownAsync();
  }

  /// <summary>
  /// Called after a crash. Returns false when restarts have been abandoned.
  /// </summary>
  public async Task<bool> RestartAsync(CancellationToken cancellationToken = default)
  {
    if (_parked)
      return false;

    await TearDownAsync();

    // TearDown deliberately silenced fault reporting for the connection it just broke; a fresh
    // attempt reports faults again.
    _suppressFault = false;

    var delay = Backoff[Math.Min(_consecutiveFailures, Backoff.Length - 1)];
    if (delay > TimeSpan.Zero)
    {
      Log.Warn($"Restarting plugin {PluginId} in {delay.TotalSeconds:0}s (failure {_consecutiveFailures + 1}).");
      await Task.Delay(delay, cancellationToken);
    }

    if (++_consecutiveFailures >= MaxConsecutiveFailures)
    {
      _parked = true;
      Log.Error($"Plugin {PluginId} failed {MaxConsecutiveFailures} times in a row and will not be restarted automatically.");
      return false;
    }

    _restartCount++;
    return true;
  }

  /// <summary>
  /// Clears the failure counter so a manual restart starts from a clean slate.
  /// </summary>
  public void ResetBackoff()
  {
    _consecutiveFailures = 0;
    _parked = false;
  }

  public void RecordHeartbeat() => _lastHeartbeat = DateTime.UtcNow;

  Process StartHostProcess(string pipeName)
  {
    var hostPath = LocateHostExecutable();
    var startInfo = new ProcessStartInfo
    {
      FileName = hostPath,
      WorkingDirectory = Path.GetDirectoryName(hostPath),
      UseShellExecute = false,
      RedirectStandardError = true,
      RedirectStandardOutput = false,
      CreateNoWindow = true,
    };

    startInfo.ArgumentList.Add("--pipe");
    startInfo.ArgumentList.Add(pipeName);
    startInfo.ArgumentList.Add("--plugin");
    startInfo.ArgumentList.Add(PluginDirectory);
    startInfo.ArgumentList.Add("--nonce");
    startInfo.ArgumentList.Add(_nonce!);
    startInfo.ArgumentList.Add("--parent-pid");
    startInfo.ArgumentList.Add(Environment.ProcessId.ToString());

    var process = Process.Start(startInfo) ?? throw new PluginLoadException(PluginId, "The plugin host process could not be started.");

    // Surface the child's stderr in the server log; it is the only trace of a plugin that dies
    // before it can report anything itself.
    process.ErrorDataReceived += (_, e) =>
    {
      if (!string.IsNullOrWhiteSpace(e.Data))
        Log.Warn($"[{PluginId}] {e.Data}");
    };
    process.BeginErrorReadLine();

    return process;
  }

  static string LocateHostExecutable()
  {
    var name = OperatingSystem.IsWindows() ? "Overseer.PluginHost.exe" : "Overseer.PluginHost";

    foreach (var candidate in new[]
    {
      Path.Combine(AppContext.BaseDirectory, name),
      Path.Combine(AppContext.BaseDirectory, "Overseer.PluginHost", name),
    })
    {
      if (File.Exists(candidate))
        return candidate;
    }

    throw new PluginLoadException("plugin-host", $"Could not find {name} next to the server assembly.");
  }

  static async Task<ReadyNotification> ReadHandshakeAsync(JsonRpcConnection connection, CancellationToken cancellationToken)
  {
    ReadyNotification? ready = null;
    var tcs = new TaskCompletionSource<ReadyNotification>(TaskCreationOptions.RunContinuationsAsynchronously);

    connection.SetNotificationHandler(message =>
    {
      if (message.Method == RpcMethods.Ready && message.Params is { } p)
        tcs.TrySetResult(p.Deserialize<ReadyNotification>(RpcJson.Options)!);

      return Task.CompletedTask;
    });

    connection.Start();

    using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
    ready = await tcs.Task;
    return ready;
  }

  async Task WatchdogAsync(int generation, Action<string> reportConnectionLost, CancellationToken cancellationToken)
  {
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
    try
    {
      while (await timer.WaitForNextTickAsync(cancellationToken))
      {
        if (generation != Volatile.Read(ref _generation))
          return;

        if (_process is { HasExited: true })
        {
          reportConnectionLost($"The plugin host process exited with code {_process.ExitCode}.");
          return;
        }

        if (_connection is not null && DateTime.UtcNow - _lastHeartbeat > HeartbeatTimeout)
        {
          reportConnectionLost("The plugin stopped responding to heartbeats.");
          return;
        }

        if (_consecutiveFailures > 0 && DateTime.UtcNow - _connectedAt >= StableInterval)
          _consecutiveFailures = 0;
      }
    }
    catch (OperationCanceledException)
    {
      // Normal shutdown.
    }
  }

  void OnConnectionLost(string reason)
  {
    if (_disposed || _suppressFault)
      return;

    Log.Warn($"Plugin {PluginId} lost its connection: {reason}");
    ConnectionLost?.Invoke(reason);
  }

  async Task TearDownAsync()
  {
    // Tearing down breaks the pipe on purpose, so the reader loop must not report it as a crash.
    _suppressFault = true;

    var connection = Interlocked.Exchange(ref _connection, null);
    if (connection is not null)
    {
      try
      {
        await connection.DisposeAsync();
      }
      catch
      {
        // Disposal races with the reader loop.
      }
    }

    var pipe = Interlocked.Exchange(ref _pipe, null);
    pipe?.Dispose();

    // Stop the watchdog for this generation so it cannot report a fault for a connection that was
    // torn down on purpose.
    var watchdog = Interlocked.Exchange(ref _watchdogCts, null);
    if (watchdog is not null)
    {
      await watchdog.CancelAsync();
      watchdog.Dispose();
    }

    var process = Interlocked.Exchange(ref _process, null);
    if (process is not null)
    {
      try
      {
        if (!process.HasExited)
        {
          // The host exits on pipe break, so give it a moment before forcing it.
          using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
          await process.WaitForExitAsync(timeout.Token);
        }
      }
      catch (OperationCanceledException)
      {
        try
        {
          process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
          Log.Warn($"Could not terminate plugin host for {PluginId}: {ex.Message}");
        }
      }

      process.Dispose();
    }
  }

  public async ValueTask DisposeAsync()
  {
    if (_disposed)
      return;

    _disposed = true;
    await _lifetime.CancelAsync();
    await TearDownAsync();
    _lifetime.Dispose();
    _startGate.Dispose();
  }
}
