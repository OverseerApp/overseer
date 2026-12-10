using Overseer.Server.Integration;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Plugins;

namespace Overseer.PluginHost.Tests;

/// <summary>
/// Drives the real <see cref="OutOfProcessPluginRuntime"/> against a real plugin host process
/// loading a real plugin assembly. This is the only test that proves the whole chain works: process
/// launch, handshake, contract check, RPC, marshalled settings, and status routing.
/// </summary>
public class OutOfProcessPluginRuntimeTests
{
  static readonly string TestPluginDirectory = Path.Combine(AppContext.BaseDirectory, "test-plugins", "test-plugin");

  [Fact]
  public async Task LoadStartsTheHostAndReportsThePluginsMachineTypes()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    Assert.Equal(PluginState.Running, runtime.State);

    var machineTypes = runtime.GetMachineTypes();
    var type = Assert.Single(machineTypes);
    Assert.Equal("TestPrinter", type.Name);
    Assert.True(type.Properties.Any(p => p.PropertyName == "Url"));
  }

  [Fact]
  public async Task StartingAProviderDeliversTheStatusThePluginPublished()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    var provider = await runtime.CreateProviderAsync("TestPrinter", new Machine { Id = 7, Name = "Printer", MachineType = "TestPrinter" });
    var sink = new CollectingSink();

    await provider.StartAsync(new Machine { Id = 7, Name = "Printer", MachineType = "TestPrinter" }, 1000, sink);

    var status = await sink.WaitForStatus();
    Assert.Equal(7, status.MachineId);
    Assert.Equal(MachineState.Operational, status.State);
    Assert.Equal(42, status.Progress);

    // The plugin only fills temperatures when its settings round-trip through the server succeeded,
    // so this asserts the host->server settings request worked.
    Assert.Equal(210, Assert.Contains(0, status.Temperatures).Actual);
  }

  [Fact]
  public async Task JobCommandsReachThePlugin()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    var machine = new Machine { Id = 3, Name = "Printer", MachineType = "TestPrinter" };
    var provider = await runtime.CreateProviderAsync("TestPrinter", machine);
    var sink = new CollectingSink();
    await provider.StartAsync(machine, 1000, sink);
    await sink.WaitForStatus();

    await provider.PauseJobAsync();
    Assert.Equal(MachineState.Paused, (await sink.WaitForStatus()).State);

    await provider.ResumeJobAsync();
    Assert.Equal(MachineState.Operational, (await sink.WaitForStatus()).State);

    await provider.CancelJobAsync();
    Assert.Equal(MachineState.Offline, (await sink.WaitForStatus()).State);
  }

  [Fact]
  public async Task ConfigurationProviderReturnsTheMachineThePluginConfigured()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    var configProvider = await runtime.CreateConfigurationProviderAsync("TestPrinter");
    Assert.NotNull(configProvider);

    var machine = await configProvider!.ConfigureAsync(new Machine { Id = 1, MachineType = "TestPrinter" });

    Assert.True(machine.GetProperty<bool>("configured"));
  }

  [Fact]
  public async Task AnalyzerReturnsVerdictsAcrossThePipe()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    var analyzer = await runtime.CreateFailureDetectionAnalyzerAsync();
    Assert.NotNull(analyzer);

    await analyzer!.StartAsync("http://example.invalid/stream");

    // The test plugin reports no verdict for the first frame.
    Assert.Null(await analyzer.AnalyzeAsync());

    Assert.False((await analyzer.AnalyzeAsync())!.IsFailureDetected);

    var failure = await analyzer.AnalyzeAsync();
    Assert.True(failure!.IsFailureDetected);
    Assert.Equal("the test analyzer decided the print failed", failure.FailureReason);

    await analyzer.StopAsync();
  }

  [Fact]
  public async Task UnknownMachineTypesAreRejected()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    await Assert.ThrowsAsync<PluginLoadException>(
      () => runtime.CreateProviderAsync("NoSuchType", new Machine { Id = 1, MachineType = "NoSuchType" })
    );
  }

  [Fact]
  public async Task UnloadStopsTheHostProcess()
  {
    var runtime = await CreateRuntime();

    await runtime.UnloadAsync();

    Assert.Equal(PluginState.NotLoaded, runtime.State);

    // A runtime that was unloaded can be loaded again, which only works if the previous host
    // process and pipe were released.
    var reloaded = await CreateRuntime();
    await using var _ = reloaded;
    Assert.Equal(PluginState.Running, reloaded.State);
  }

  [Fact]
  public async Task APluginThatCrashesTakesOnlyItselfDownAndIsRestarted()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    var machine = new Machine { Id = 9, Name = "crash-me", MachineType = "TestPrinter" };
    var provider = await runtime.CreateProviderAsync("TestPrinter", machine);

    // Environment.FailFast inside the plugin kills the host process; the call must fail, not hang.
    await Assert.ThrowsAnyAsync<Exception>(async () => await provider.StartAsync(machine, 1000, new CollectingSink()));

    // The runtime notices and brings a fresh process back up.
    await WaitUntil(async () =>
    {
      var health = runtime.GetHealth();
      return health.State == PluginState.Running && health.RestartCount > 0;
    });

    // And the restarted plugin still works.
    var healthy = await runtime.CreateProviderAsync("TestPrinter", new Machine { Id = 11, Name = "Fine", MachineType = "TestPrinter" });
    var sink = new CollectingSink();
    await healthy.StartAsync(new Machine { Id = 11, Name = "Fine", MachineType = "TestPrinter" }, 1000, sink);
    Assert.Equal(11, (await sink.WaitForStatus()).MachineId);
  }

  static async Task<OutOfProcessPluginRuntime> CreateRuntime()
  {
    Assert.True(Directory.Exists(TestPluginDirectory), $"The test plugin was not staged in {TestPluginDirectory}. Build the test project first.");

    var runtime = new OutOfProcessPluginRuntime(
      TestPluginDirectory,
      new FilePluginSettingsStore(Path.Combine(Path.GetTempPath(), $"overseer-test-{Guid.NewGuid():N}")),
      new AlwaysTrustCertificates()
    );

    await runtime.LoadAsync();
    return runtime;
  }

  static async Task WaitUntil(Func<Task<bool>> condition)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    while (!await condition())
      await Task.Delay(200, timeout.Token);
  }

  sealed class AlwaysTrustCertificates : ICertificateExceptionNotifier
  {
    public bool IsExcluded(string thumbprint) => true;
  }

  /// <summary>
  /// Collects statuses so a test can await the one it expects instead of sleeping.
  /// </summary>
  sealed class CollectingSink : IMachineStatusSink
  {
    readonly SemaphoreSlim _signal = new(0);
    readonly List<MachineStatus> _statuses = [];
    readonly Lock _gate = new();

    public ValueTask PublishAsync(MachineStatus status, CancellationToken cancellationToken = default)
    {
      lock (_gate)
        _statuses.Add(status);

      _signal.Release();
      return ValueTask.CompletedTask;
    }

    public async Task<MachineStatus> WaitForStatus()
    {
      await _signal.WaitAsync(TimeSpan.FromSeconds(30));

      lock (_gate)
        return _statuses[^1];
    }
  }
}
