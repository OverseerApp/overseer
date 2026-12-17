using Overseer.Server.Integration;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;

namespace TestPlugin;

/// <summary>
/// A deliberately simple plugin used by the out-of-process host tests. It exercises the parts of the
/// contract the wire has to carry: machine types, a provider that publishes statuses, settings
/// round-trips, logging, and a failure detection analyzer.
/// </summary>
public sealed class TestPlugin : IOverseerPlugin
{
  public const string MachineTypeName = "TestPrinter";

  /// <summary>
  /// Starting a provider for a machine with this name kills the process outright.
  /// </summary>
  public const string CrashMachineName = "crash-me";

  /// <summary>
  /// Pausing a provider for a machine with this name kills the process, after the provider started fine.
  /// </summary>
  public const string CrashOnPauseMachineName = "crash-on-pause";

  IPluginContext? _context;

  public volatile bool Started;

  public PluginDescriptor Initialize(IPluginContext context)
  {
    _context = context;
    return new PluginDescriptor(
      "test-plugin",
      "Test Plugin",
      "1.0.0",
      PluginCapabilities.MachineProvider | PluginCapabilities.FailureDetectionAnalyzer
    );
  }

  public ValueTask StartAsync(CancellationToken cancellationToken = default)
  {
    Started = true;
    _context?.Logs.Info("Test plugin started.");
    return ValueTask.CompletedTask;
  }

  public ValueTask StopAsync(CancellationToken cancellationToken = default)
  {
    Started = false;
    return ValueTask.CompletedTask;
  }

  public IReadOnlyList<MachineTypeDescriptor> GetMachineTypes() =>
    [
      new MachineTypeDescriptor
      {
        Name = MachineTypeName,
        Properties = [new MachinePropertyDescriptor { PropertyName = "Url", DisplayName = "URL", IsRequired = true }],
      },
    ];

  public IMachineProvider? CreateProvider(string machineType) =>
    machineType == MachineTypeName ? new TestProvider(_context!) : null;

  public IMachineConfigurationProvider? CreateConfigurationProvider(string machineType) =>
    machineType == MachineTypeName ? new TestConfigurationProvider(_context!) : null;

  public IFailureDetectionAnalyzer? CreateFailureDetectionAnalyzer() => new TestAnalyzer();

  public ValueTask DisposeAsync() => ValueTask.CompletedTask;

  sealed class TestProvider(IPluginContext context) : IMachineProvider
  {
    IMachineStatusSink? _sink;
    int _machineId;
    string? _machineName;

    public string MachineType => MachineTypeName;

    public async ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default)
    {
      // An uncatchable crash is the class of failure process isolation exists for.
      if (machine.Name == CrashMachineName)
        Environment.FailFast("test plugin crashing on purpose");

      _sink = sink;
      _machineId = machine.Id;
      _machineName = machine.Name;

      // Prove the marshalled settings store works before reporting anything.
      await context.Settings.SetAsync("started-for", machine.Id, cancellationToken);
      var roundTrip = await context.Settings.GetAsync("started-for", 0, cancellationToken);

      var status = new MachineStatus
      {
        MachineId = machine.Id,
        State = MachineState.Operational,
        Progress = 42,
      };

      if (roundTrip == machine.Id)
        status.Temperatures[0] = new MachineTemperatureStatus { HeaterIndex = 0, Actual = 210, Target = 210 };

      await sink.PublishAsync(status, cancellationToken);
    }

    public ValueTask StopAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask PauseJobAsync(CancellationToken cancellationToken = default)
    {
      if (_machineName == CrashOnPauseMachineName)
        Environment.FailFast("test plugin crashing on purpose");

      return PublishAsync(MachineState.Paused, cancellationToken);
    }

    public ValueTask ResumeJobAsync(CancellationToken cancellationToken = default) => PublishAsync(MachineState.Operational, cancellationToken);

    public ValueTask CancelJobAsync(CancellationToken cancellationToken = default) => PublishAsync(MachineState.Offline, cancellationToken);

    ValueTask PublishAsync(MachineState state, CancellationToken cancellationToken) =>
      _sink is null
        ? ValueTask.CompletedTask
        : _sink.PublishAsync(new MachineStatus { MachineId = _machineId, State = state }, cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  sealed class TestConfigurationProvider(IPluginContext context) : IMachineConfigurationProvider
  {
    public string MachineType => MachineTypeName;

    public async Task<Machine> ConfigureAsync(Machine machine, CancellationToken cancellationToken = default)
    {
      if (machine.Name == "invalid-config")
        throw new OverseerException("invalid_request", new { field = "Url" });

      if (machine.Name == "request-url")
      {
        using var client = context.CreateHttpClient();
        using var response = await client.GetAsync(machine.GetProperty<string>("Url"), cancellationToken);
        response.EnsureSuccessStatusCode();
      }

      machine.SetProperty("configured", true);
      return machine;
    }
  }

  sealed class TestAnalyzer : IFailureDetectionAnalyzer
  {
    int _frames;

    public ValueTask StartAsync(string url, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask StopAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public Task<FailureDetectionAnalysisResult?> AnalyzeAsync(CancellationToken cancellationToken = default)
    {
      _frames++;

      // Returns null for the first frame so the "no verdict yet" path is exercised too.
      if (_frames == 1)
        return Task.FromResult<FailureDetectionAnalysisResult?>(null);

      return Task.FromResult<FailureDetectionAnalysisResult?>(
        new FailureDetectionAnalysisResult
        {
          IsFailureDetected = _frames >= 3,
          ConfidenceScore = 0.9,
          FailureReason = _frames >= 3 ? "the test analyzer decided the print failed" : null,
        }
      );
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
