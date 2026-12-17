using System.IO.Compression;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Overseer.Server.Channels;
using Overseer.Server.Data;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Machines;
using Overseer.Server.Models;
using Overseer.Server.Plugins;
using Overseer.Server.Plugins.Sources;

namespace Overseer.PluginHost.Tests;

public sealed class PluginManagerTests : IDisposable
{
  readonly string _root = Path.Combine(Path.GetTempPath(), "overseer-plugin-manager-tests", Guid.NewGuid().ToString("N"));
  readonly FakeSource _source = new();
  readonly RestartMonitoringChannel _restartMonitoring = new();
  readonly FakeMachineManager _machines;
  readonly PluginRuntimeManager _runtimeManager;
  readonly PluginManager _manager;

  public PluginManagerTests()
  {
    var paths = new PluginPathResolver(_root, Path.Combine(_root, ".data"));
    _runtimeManager = new PluginRuntimeManager(paths, new FakeRuntimeFactory());
    _machines = new FakeMachineManager(_restartMonitoring);
    _manager = new PluginManager(_source, _runtimeManager, paths, new MachineProviderManager(_runtimeManager), _machines, _restartMonitoring);
  }

  public void Dispose()
  {
    if (Directory.Exists(_root))
      Directory.Delete(_root, true);
  }

  [Fact]
  public async Task RegistryItemsMatchInstalledPluginsByIdAndIgnoreTheTagPrefix()
  {
    // Installed under its display name, as older versions did.
    WriteInstalled("OctoPrint", "overseer.octoprint", "1.0.0");
    WriteInstalled("overseer.sideloaded", "overseer.sideloaded", "0.1.0");
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.octoprint", "1.0.0"));

    var items = (await _manager.GetRegistryItems()).ToList();

    var octoprint = Assert.Single(items, i => i.Id == "overseer.octoprint");
    Assert.True(octoprint.IsInstalled);
    Assert.False(octoprint.IsUpdateAvailable);
    Assert.True(octoprint.IsAvailableInRegistry);

    var sideloaded = Assert.Single(items, i => i.Id == "overseer.sideloaded");
    Assert.False(sideloaded.IsAvailableInRegistry);
  }

  [Fact]
  public async Task InstallAndUninstallRestartMonitoringWithoutAServerRestart()
  {
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.octoprint", "1.0.0"));

    var subscriber = Guid.NewGuid();
    var installRefresh = _restartMonitoring.ReadAsync(subscriber);
    Assert.True(await _manager.InstallPlugin("overseer.octoprint"));
    Assert.True(await installRefresh.WaitAsync(TimeSpan.FromSeconds(5)));

    var uninstallRefresh = _restartMonitoring.ReadAsync(subscriber);
    Assert.True(await _manager.UninstallPlugin("overseer.octoprint"));
    Assert.True(await uninstallRefresh.WaitAsync(TimeSpan.FromSeconds(5)));
  }

  [Fact]
  public async Task UninstallRemovesOnlyTheMachinesThatUseThePlugin()
  {
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.octoprint", "1.0.0"));
    _source.Add("overseer.moonraker", "Moonraker", "1.0.0", Package("overseer.moonraker", "1.0.0"));
    Assert.True(await _manager.InstallPlugin("overseer.octoprint"));
    Assert.True(await _manager.InstallPlugin("overseer.moonraker"));
    _machines.Add(1, "Prusa", "overseer.octoprint.printer");
    _machines.Add(2, "Voron", "overseer.moonraker.printer");

    Assert.Equal([1], _manager.GetMachinesUsingPlugin("overseer.octoprint").Select(m => m.Id));
    Assert.True(await _manager.UninstallPlugin("overseer.octoprint"));

    Assert.Equal([2], _machines.GetMachines().Select(m => m.Id));
  }

  [Fact]
  public async Task UninstallWithMachinesQueuesExactlyOneMonitoringRestart()
  {
    // Deleting the plugin's machines and dropping its providers each want a monitoring restart. The
    // restart service handles every queued signal without coalescing, so two dispatches would stop and
    // start every remaining printer twice.
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.octoprint", "1.0.0"));
    _source.Add("overseer.moonraker", "Moonraker", "1.0.0", Package("overseer.moonraker", "1.0.0"));
    Assert.True(await _manager.InstallPlugin("overseer.octoprint"));
    Assert.True(await _manager.InstallPlugin("overseer.moonraker"));
    _machines.Add(1, "Prusa", "overseer.octoprint.printer");
    _machines.Add(2, "Prusa Mini", "overseer.octoprint.printer");
    _machines.Add(3, "Voron", "overseer.moonraker.printer");

    var drain = DrainRestartSignalsAsync();
    Assert.True(await _manager.UninstallPlugin("overseer.octoprint"));

    Assert.Equal(1, await drain);
  }

  [Fact]
  public async Task UninstallWithoutMachinesQueuesExactlyOneMonitoringRestart()
  {
    // With no machines to delete, the provider-cache step still owes the single restart.
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.octoprint", "1.0.0"));
    Assert.True(await _manager.InstallPlugin("overseer.octoprint"));

    var drain = DrainRestartSignalsAsync();
    Assert.True(await _manager.UninstallPlugin("overseer.octoprint"));

    Assert.Equal(1, await drain);
  }

  /// <summary>
  /// Subscribes and counts restart signals until the channel goes quiet, so a duplicate dispatch is
  /// observed rather than missed. The subscriber must be registered before the action being measured,
  /// because the channel only broadcasts to subscribers that already exist.
  /// </summary>
  Task<int> DrainRestartSignalsAsync()
  {
    var subscriber = Guid.NewGuid();
    // Started synchronously, not inside the task below: ReadAsync registers the subscriber before its
    // first await, and the channel only broadcasts to subscribers that already exist when it writes.
    var pending = _restartMonitoring.ReadAsync(subscriber);

    return Task.Run(async () =>
    {
      var count = 0;
      while (true)
      {
        // The first signal must arrive; after that, keep draining until a quiet window proves there
        // is no second one.
        var timeout = count == 0 ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(250);
        try
        {
          await pending.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
          return count;
        }

        count++;
        pending = _restartMonitoring.ReadAsync(subscriber);
      }
    });
  }

  [Fact]
  public async Task UninstallRemovesTheMachinesOfAPluginThatIsNotRunning()
  {
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.octoprint", "1.0.0"));
    Assert.True(await _manager.InstallPlugin("overseer.octoprint"));
    _machines.Add(1, "Prusa", "overseer.octoprint.printer");

    // A faulted or stopped plugin cannot report its machine types; the types recorded at load are used.
    await _runtimeManager.UnloadAsync("overseer.octoprint");

    Assert.True(await _manager.UninstallPlugin("overseer.octoprint"));
    Assert.Empty(_machines.GetMachines());
  }

  [Fact]
  public async Task MachineListMasksPropertiesMissingFromPluginMetadata()
  {
    var pluginDirectory = Path.Combine(_root, "overseer.octoprint");
    WriteInstalled("overseer.octoprint", "overseer.octoprint", "1.0.0");
    await _runtimeManager.LoadDirectoryAsync(pluginDirectory);

    var machine = new Machine { Id = 1, Name = "Printer", MachineType = "overseer.octoprint.printer" };
    machine.SetProperty("Url", "http://printer.local");
    machine.SetProperty("Password", "known-secret");
    machine.SetProperty("PluginSecret", "unlisted-secret");

    using var context = new FakeDataContext(machine);
    var machineManager = new MachineManager(context, new MachineProviderManager(_runtimeManager), _restartMonitoring);

    var result = Assert.Single(machineManager.GetMachines(maskSensitiveData: true));

    Assert.Equal("http://printer.local", result.GetProperty<string>("Url"));
    var password = result.GetProperty<string>("Password");
    var pluginSecret = result.GetProperty<string>("PluginSecret");
    Assert.NotNull(password);
    Assert.NotNull(pluginSecret);
    Assert.All(password, character => Assert.Equal('*', character));
    Assert.All(pluginSecret, character => Assert.Equal('*', character));
  }

  [Theory]
  [InlineData("***************", "unlisted-secret")]
  [InlineData("replacement-secret", "replacement-secret")]
  public async Task UpdatingMachinePreservesMaskedUnknownPropertiesBeforeConfiguring(string submittedSecret, string expectedSecret)
  {
    var pluginDirectory = Path.Combine(_root, "overseer.octoprint");
    WriteInstalled("overseer.octoprint", "overseer.octoprint", "1.0.0");
    var runtime = Assert.IsType<FakeRuntime>(await _runtimeManager.LoadDirectoryAsync(pluginDirectory));

    var stored = new Machine { Id = 1, Name = "Printer", MachineType = "overseer.octoprint.printer" };
    stored.SetProperty("PluginSecret", "unlisted-secret");
    stored.SetProperty("Password", "known-secret");
    stored.SetProperty("Url", "old-url");
    using var context = new FakeDataContext(stored);
    var manager = new MachineManager(context, new MachineProviderManager(_runtimeManager), _restartMonitoring);

    var update = new Machine { Id = 1, Name = "Updated", MachineType = stored.MachineType };
    update.SetProperty("PluginSecret", submittedSecret);
    update.SetProperty("Password", "************");
    update.SetProperty("Url", "***");
    update.SetProperty("NewProperty", "***");

    var result = await manager.UpdateMachine(update);

    Assert.NotNull(runtime.ConfiguredMachine);
    Assert.Equal(expectedSecret, runtime.ConfiguredMachine.GetProperty<string>("PluginSecret"));
    Assert.Equal("known-secret", runtime.ConfiguredMachine.GetProperty<string>("Password"));
    Assert.Equal("***", runtime.ConfiguredMachine.GetProperty<string>("Url"));
    Assert.Equal("***", runtime.ConfiguredMachine.GetProperty<string>("NewProperty"));
    Assert.NotNull(context.RepositoryInstance.UpdatedMachine);
    Assert.Equal(expectedSecret, context.RepositoryInstance.UpdatedMachine.GetProperty<string>("PluginSecret"));
    Assert.Equal("known-secret", context.RepositoryInstance.UpdatedMachine.GetProperty<string>("Password"));
    // Returned machine has sensitive/unknown properties masked while persisted machine keeps raw secrets.
    Assert.All(result.GetProperty<string>("Password")!, c => Assert.Equal('*', c));
    Assert.All(result.GetProperty<string>("PluginSecret")!, c => Assert.Equal('*', c));
  }

  [Fact]
  public async Task DeletingMachineStopsCachedProviderAndDispatchesMonitoringRestart()
  {
    var pluginDirectory = Path.Combine(_root, "overseer.octoprint");
    WriteInstalled("overseer.octoprint", "overseer.octoprint", "1.0.0");
    var runtime = Assert.IsType<FakeRuntime>(await _runtimeManager.LoadDirectoryAsync(pluginDirectory));

    var stored = new Machine { Id = 1, Name = "Printer", MachineType = "overseer.octoprint.printer" };
    stored.SetProperty("Password", "secret");
    using var context = new FakeDataContext(stored);
    var providerManager = new MachineProviderManager(_runtimeManager);
    var provider = await providerManager.GetProviderAsync(stored);
    Assert.NotNull(provider);

    var subscriber = Guid.NewGuid();
    var restartSignal = _restartMonitoring.ReadAsync(subscriber);
    var manager = new MachineManager(context, providerManager, _restartMonitoring);

    var deleted = await manager.DeleteMachine(1);

    Assert.NotNull(deleted);
    Assert.All(deleted.GetProperty<string>("Password")!, c => Assert.Equal('*', c));
    Assert.True(context.RepositoryInstance.WasDeleted);
    Assert.True(await restartSignal.WaitAsync(TimeSpan.FromSeconds(5)));
    Assert.Empty(providerManager.GetProviders());
    await WaitUntilStopped(runtime.LastProvider!);
  }

  [Fact]
  public async Task DeletingSeveralMachinesDispatchesASingleMonitoringRestart()
  {
    // Deleting a plugin's machines used to queue one restart per machine, and the restart service
    // processes every signal without coalescing, so N machines meant N full stop/start cycles.
    var machines = Enumerable.Range(1, 4).Select(i => new Machine { Id = i, Name = $"Printer {i}", MachineType = "overseer.octoprint.printer" });
    using var context = new MultiMachineDataContext(machines);
    var manager = new MachineManager(context, new MachineProviderManager(_runtimeManager), _restartMonitoring);

    var subscriber = Guid.NewGuid();
    var firstRestart = _restartMonitoring.ReadAsync(subscriber);

    var removed = await manager.DeleteMachines([1, 2, 3, 4]);

    Assert.Equal(4, removed);
    Assert.Equal(4, context.RepositoryInstance.DeleteCount);
    Assert.True(await firstRestart.WaitAsync(TimeSpan.FromSeconds(5)));

    // No second signal: the batch must not queue another restart behind the first.
    Assert.False(await SignalArrivesAsync(subscriber));
  }

  [Fact]
  public async Task DeletingNoMachinesDoesNotDispatchARestart()
  {
    using var context = new MultiMachineDataContext([new Machine { Id = 1, Name = "Printer", MachineType = "overseer.octoprint.printer" }]);
    var manager = new MachineManager(context, new MachineProviderManager(_runtimeManager), _restartMonitoring);

    var subscriber = Guid.NewGuid();

    Assert.Equal(0, await manager.DeleteMachines([99]));
    Assert.False(await SignalArrivesAsync(subscriber));
  }

  /// <summary>
  /// True when a restart signal reaches the subscriber within a short grace period.
  /// </summary>
  async Task<bool> SignalArrivesAsync(Guid subscriber)
  {
    var read = _restartMonitoring.ReadAsync(subscriber);
    return await Task.WhenAny(read, Task.Delay(TimeSpan.FromMilliseconds(250))) == read;
  }

  [Fact]
  public async Task MachineMetadataPreservesPropertyOptions()
  {
    var pluginDirectory = Path.Combine(_root, "overseer.octoprint");
    WriteInstalled("overseer.octoprint", "overseer.octoprint", "1.0.0");
    await _runtimeManager.LoadDirectoryAsync(pluginDirectory);

    var metadata = _runtimeManager.GetMachineMetadata()["overseer.octoprint.printer"];
    var urlMeta = Assert.Single(metadata, m => m.PropertyName == "Url");
    Assert.Equal(["http://a", "http://b"], urlMeta.Options!);
  }

  static async Task WaitUntilStopped(FakeMachineProvider provider)
  {
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (!provider.Disposed)
      await Task.Delay(20, cts.Token);
  }

  [Fact]
  public async Task InstallPlacesThePluginUnderItsIdAndReplacesALegacyDirectory()
  {
    WriteInstalled("OctoPrint", "overseer.octoprint", "1.0.0");
    _source.Add("overseer.octoprint", "OctoPrint", "1.1.0", Package("overseer.octoprint", "1.1.0"));

    Assert.True(await _manager.InstallPlugin("overseer.octoprint"));

    Assert.False(Directory.Exists(Path.Combine(_root, "OctoPrint")));
    Assert.Equal("1.1.0", PluginManifestReader.TryRead(Path.Combine(_root, "overseer.octoprint"))?.Version);
    Assert.False(Directory.Exists(Path.Combine(_root, ".staging")) && Directory.EnumerateFileSystemEntries(Path.Combine(_root, ".staging")).Any());
  }

  [Fact]
  public async Task InstallRejectsAPackageWhoseChecksumDoesNotMatchTheSource()
  {
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.octoprint", "1.0.0"), sha256: new string('0', 64));

    Assert.False(await _manager.InstallPlugin("overseer.octoprint"));
    Assert.False(Directory.Exists(Path.Combine(_root, "overseer.octoprint")));
  }

  [Fact]
  public async Task InstallRejectsAPackageThatClaimsAnotherPluginsId()
  {
    WriteInstalled("overseer.moonraker", "overseer.moonraker", "1.0.0");
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.moonraker", "1.0.0"));

    Assert.False(await _manager.InstallPlugin("overseer.octoprint"));
    Assert.Equal("1.0.0", PluginManifestReader.TryRead(Path.Combine(_root, "overseer.moonraker"))?.Version);
    Assert.False(Directory.Exists(Path.Combine(_root, "overseer.octoprint")));
  }

  [Fact]
  public async Task InstallRejectsAPackageWithEntriesOutsideTheInstallDirectory()
  {
    _source.Add("overseer.octoprint", "OctoPrint", "1.0.0", Package("overseer.octoprint", "1.0.0", ("../../escaped.txt", "x")));

    Assert.False(await _manager.InstallPlugin("overseer.octoprint"));
    Assert.False(File.Exists(Path.Combine(_root, "escaped.txt")));
    Assert.False(Directory.Exists(Path.Combine(_root, "overseer.octoprint")));
  }

  [Fact]
  public async Task AFailedUpdateRestoresAndReloadsThePreviousCopy()
  {
    WriteInstalled("OctoPrint", "overseer.octoprint", "1.0.0");
    // Something else occupies the target directory, so the new package cannot be moved into place.
    WriteInstalled("overseer.octoprint", "someone.else", "9.9.9");
    _source.Add("overseer.octoprint", "OctoPrint", "1.1.0", Package("overseer.octoprint", "1.1.0"));

    Assert.False(await _manager.InstallPlugin("overseer.octoprint"));

    Assert.Equal("1.0.0", PluginManifestReader.TryRead(Path.Combine(_root, "OctoPrint"))?.Version);
    var installed = Assert.Single(_manager.GetInstalledPlugins(), p => p.Id == "overseer.octoprint");
    Assert.Equal(PluginState.Running, installed.State);
  }

  [Fact]
  public async Task PluginsWithNonConformingIdsAreListedAndCanBeUninstalled()
  {
    WriteInstalled("legacy", "My Printer", "1.0.0");

    Assert.Contains(_manager.GetInstalledPlugins(), p => p.Id == "My Printer");
    Assert.True(await _manager.UninstallPlugin("My Printer"));
    Assert.False(Directory.Exists(Path.Combine(_root, "legacy")));
  }

  [Theory]
  [InlineData("..")]
  [InlineData("../overseer.octoprint")]
  [InlineData(".data")]
  public async Task InvalidIdsAreRejectedBeforeTouchingTheSourceOrDisk(string id)
  {
    Assert.False(await _manager.InstallPlugin(id));
    Assert.False(await _manager.UninstallPlugin(id));
    Assert.Equal(0, _source.RegistryCalls);
  }

  [Fact]
  public async Task ConcurrentMutationsAreSerializedAcrossManagerInstances()
  {
    _source.AddWithoutRelease("overseer.octoprint");
    _source.RegistryDelay = TimeSpan.FromMilliseconds(100);

    var paths = new PluginPathResolver(_root, Path.Combine(_root, ".data"));
    var secondManager = new PluginManager(
      _source,
      _runtimeManager,
      paths,
      new MachineProviderManager(_runtimeManager),
      _machines,
      _restartMonitoring
    );

    await Task.WhenAll(_manager.InstallPlugin("overseer.octoprint"), secondManager.InstallPlugin("overseer.octoprint"));

    Assert.Equal(1, _source.MaxConcurrentRegistryCalls);
  }

  [Theory]
  [InlineData("Development", typeof(HttpPluginSource))]
  [InlineData("Production", typeof(GitHubPluginSource))]
  public void TheDevSourceIsOnlyHonouredInDevelopment(string environment, Type expected)
  {
    var configuration = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Plugins:Source"] = "Dev", ["Plugins:SourceUrl"] = "http://localhost:9100" })
      .Build();

    var source = PluginSourceFactory.Create(configuration, new FakeHostEnvironment(environment), new FakeHttpClientFactory());

    Assert.IsType(expected, source);
  }

  [Theory]
  [InlineData("ftp://localhost:9100")]
  [InlineData("file:///C:/plugins")]
  public void UnsupportedDevSourceSchemesFallBackToGitHub(string url)
  {
    var configuration = new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> { ["Plugins:Source"] = "Dev", ["Plugins:SourceUrl"] = url })
      .Build();

    var source = PluginSourceFactory.Create(configuration, new FakeHostEnvironment("Development"), new FakeHttpClientFactory());

    Assert.IsType<GitHubPluginSource>(source);
  }

  void WriteInstalled(string directoryName, string id, string version)
  {
    var directory = Path.Combine(_root, directoryName);
    Directory.CreateDirectory(directory);
    File.WriteAllText(Path.Combine(directory, "plugin.json"), Manifest(id, version));
  }

  static string Manifest(string id, string version) =>
    $$"""{ "id": "{{id}}", "name": "{{id}}", "version": "{{version}}", "entry": "Plugin.dll", "entryType": "Plugin.Entry", "contract": { "min": "2.0.0" } }""";

  static byte[] Package(string manifestId, string version, params (string Path, string Content)[] extra)
  {
    using var buffer = new MemoryStream();
    using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
    {
      foreach (var (path, content) in extra.Prepend(("plugin.json", Manifest(manifestId, version))).Append(("Plugin.dll", "not really")))
      {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), Encoding.UTF8);
        writer.Write(content);
      }
    }

    return buffer.ToArray();
  }

  sealed class FakeSource : IPluginSource
  {
    readonly List<PluginRegistryEntry> _entries = [];
    readonly Dictionary<string, (PluginRelease Release, byte[] Package)> _releases = new(StringComparer.OrdinalIgnoreCase);
    int _activeRegistryCalls;
    int _maxConcurrentRegistryCalls;

    public int RegistryCalls { get; private set; }

    public TimeSpan RegistryDelay { get; set; }

    public int MaxConcurrentRegistryCalls => Volatile.Read(ref _maxConcurrentRegistryCalls);

    public void Add(string id, string name, string version, byte[] package, string? sha256 = null)
    {
      _entries.Add(new PluginRegistryEntry(id, name, null, null, null, null, null));
      var checksum = sha256 ?? Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
      // Tags carry a "v" prefix on GitHub; installed manifests do not.
      _releases[id] = (new PluginRelease(id, $"v{version}", new Uri($"https://example.test/{id}.zip"), checksum), package);
    }

    public void AddWithoutRelease(string id) => _entries.Add(new PluginRegistryEntry(id, id, null, null, null, null, null));

    public async Task<IReadOnlyList<PluginRegistryEntry>> GetRegistryAsync(CancellationToken cancellationToken = default)
    {
      RegistryCalls++;
      var activeCalls = Interlocked.Increment(ref _activeRegistryCalls);
      int maxCalls;
      while (activeCalls > (maxCalls = Volatile.Read(ref _maxConcurrentRegistryCalls)))
      {
        if (Interlocked.CompareExchange(ref _maxConcurrentRegistryCalls, activeCalls, maxCalls) == maxCalls)
          break;
      }

      try
      {
        if (RegistryDelay > TimeSpan.Zero)
          await Task.Delay(RegistryDelay, cancellationToken);

        return _entries;
      }
      finally
      {
        Interlocked.Decrement(ref _activeRegistryCalls);
      }
    }

    public Task<PluginRelease?> GetLatestReleaseAsync(PluginRegistryEntry entry, CancellationToken cancellationToken = default) =>
      Task.FromResult(_releases.TryGetValue(entry.Id, out var r) ? r.Release : null);

    public Task<Stream> OpenPackageAsync(PluginRelease release, CancellationToken cancellationToken = default) =>
      Task.FromResult<Stream>(new MemoryStream(_releases[release.PluginId].Package));
  }

  sealed class FakeRuntimeFactory : IPluginRuntimeFactory
  {
    public IPluginRuntime Create(string pluginDirectory) => new FakeRuntime(PluginManifestReader.TryRead(pluginDirectory)!);
  }

  sealed class FakeRuntime(PluginManifest manifest) : IPluginRuntime
  {
    public PluginManifest Manifest => manifest;
    public PluginState State { get; private set; } = PluginState.NotLoaded;
    public string? StatusMessage => null;
    public Machine? ConfiguredMachine { get; private set; }
    public FakeMachineProvider? LastProvider { get; private set; }

    public Task LoadAsync(CancellationToken cancellationToken = default)
    {
      State = PluginState.Running;
      return Task.CompletedTask;
    }

    public Task UnloadAsync(CancellationToken cancellationToken = default)
    {
      State = PluginState.NotLoaded;
      return Task.CompletedTask;
    }

    public IReadOnlyList<MachineTypeDescriptor> GetMachineTypes() =>
    [
      new MachineTypeDescriptor
      {
        Name = $"{manifest.Id}.printer",
        Properties =
        [
          new MachinePropertyDescriptor { PropertyName = "Url", IsSensitive = false, Options = ["http://a", "http://b"] },
          new MachinePropertyDescriptor { PropertyName = "Password", IsSensitive = true },
        ],
      },
    ];

    public Task<IMachineProvider> CreateProviderAsync(string machineType, Machine machine, CancellationToken cancellationToken = default)
    {
      LastProvider = new FakeMachineProvider(machineType);
      return Task.FromResult<IMachineProvider>(LastProvider);
    }

    public Task<IMachineConfigurationProvider?> CreateConfigurationProviderAsync(string machineType, CancellationToken cancellationToken = default) =>
      Task.FromResult<IMachineConfigurationProvider?>(new FakeConfigurationProvider(machineType, machine => ConfiguredMachine = machine));

    public Task<IFailureDetectionAnalyzer?> CreateFailureDetectionAnalyzerAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult<IFailureDetectionAnalyzer?>(null);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  sealed class FakeConfigurationProvider(string machineType, Action<Machine> onConfigure) : IMachineConfigurationProvider
  {
    public string MachineType => machineType;

    public Task<Machine> ConfigureAsync(Machine machine, CancellationToken cancellationToken = default)
    {
      onConfigure(machine);
      return Task.FromResult(machine);
    }
  }

  sealed class FakeHttpClientFactory : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new();
  }

  sealed class FakeMachineProvider(string machineType) : IMachineProvider
  {
    public string MachineType => machineType;
    public bool Stopped { get; private set; }
    public bool Disposed { get; private set; }

    public ValueTask StartAsync(Machine machine, int intervalMs, IMachineStatusSink sink, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
      Stopped = true;
      return ValueTask.CompletedTask;
    }

    public ValueTask PauseJobAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask ResumeJobAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    public ValueTask CancelJobAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
      Disposed = true;
      return ValueTask.CompletedTask;
    }
  }

  sealed class FakeMachineManager : IMachineManager
  {
    readonly List<Machine> _machines = [];
    readonly RestartMonitoringChannel _restartMonitoring;

    public FakeMachineManager(RestartMonitoringChannel restartMonitoring) => _restartMonitoring = restartMonitoring;

    public void Add(int id, string name, string machineType) => _machines.Add(new Machine { Id = id, Name = name, MachineType = machineType });

    public IReadOnlyList<Machine> GetMachines(bool maskSensitiveData = false) => [.. _machines];

    public Machine GetMachine(int id) => _machines.Single(m => m.Id == id);

    public Task<Machine?> DeleteMachine(int machineId)
    {
      var machine = _machines.SingleOrDefault(m => m.Id == machineId);
      if (machine is not null)
        _machines.Remove(machine);
      return Task.FromResult(machine);
    }

    public async Task<int> DeleteMachines(IReadOnlyCollection<int> machineIds)
    {
      var removed = 0;
      foreach (var id in machineIds)
      {
        var machine = _machines.SingleOrDefault(m => m.Id == id);
        if (machine is not null)
        {
          _machines.Remove(machine);
          removed++;
        }
      }

      // Mirrors the real MachineManager: the whole batch queues one restart, and callers rely on that.
      if (removed > 0)
        await _restartMonitoring.Dispatch();

      return removed;
    }

    public IDictionary<string, IEnumerable<Overseer.Server.Models.MachineMetadata>> GetMachineMetadata() => throw new NotSupportedException();

    public Task<Machine> CreateMachine(Machine machine) => throw new NotSupportedException();

    public Task<Machine> UpdateMachine(Machine machine) => throw new NotSupportedException();

    public void SortMachines(List<int> sortOrder) => throw new NotSupportedException();

    public Task EnableMonitoring(int machineId) => throw new NotSupportedException();

    public Task DisableMonitoring(int machineId) => throw new NotSupportedException();
  }

  sealed class FakeDataContext(Machine machine) : IDataContext
  {
    public FakeMachineRepository RepositoryInstance { get; } = new(machine);

    public IRepository<T> Repository<T>()
      where T : class =>
      typeof(T) == typeof(Machine)
        ? (IRepository<T>)(object)RepositoryInstance
        : throw new NotSupportedException();

    public IValueStore ValueStore() => throw new NotSupportedException();

    public void Dispose() { }
  }

  sealed class FakeMachineRepository(Machine machine) : IRepository<Machine>
  {
    public Machine? UpdatedMachine { get; private set; }
    public bool WasDeleted { get; private set; }

    public IReadOnlyList<Machine> GetAll() => WasDeleted ? [] : [machine];

    public IReadOnlyList<Machine> Filter(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();

    public Machine GetById(int id) => !WasDeleted && id == machine.Id ? machine : null!;

    public Machine Get(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();

    public void Create(Machine entity) => throw new NotSupportedException();

    public void Update(Machine entity) => UpdatedMachine = entity;

    public void Update(IEnumerable<Machine> entities) => throw new NotSupportedException();

    public void Delete(int id)
    {
      if (id == machine.Id)
        WasDeleted = true;
    }

    public void Delete(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();

    public void DeleteAll() => throw new NotSupportedException();

    public bool Exist(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();

    public int Count() => throw new NotSupportedException();

    public int Count(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();
  }

  /// <summary>
  /// Repository holding several machines so a batch delete can be observed, including how many times a
  /// delete was issued.
  /// </summary>
  sealed class MultiMachineRepository(IEnumerable<Machine> machines) : IRepository<Machine>
  {
    readonly List<Machine> _machines = [.. machines];

    public int DeleteCount { get; private set; }

    public IReadOnlyList<Machine> GetAll() => [.. _machines];

    public IReadOnlyList<Machine> Filter(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();

    public Machine GetById(int id) => _machines.SingleOrDefault(m => m.Id == id)!;

    public Machine Get(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();

    public void Create(Machine entity) => throw new NotSupportedException();

    public void Update(Machine entity) => throw new NotSupportedException();

    public void Update(IEnumerable<Machine> entities) => throw new NotSupportedException();

    public void Delete(int id)
    {
      var machine = _machines.SingleOrDefault(m => m.Id == id);
      if (machine is null)
        return;

      _machines.Remove(machine);
      DeleteCount++;
    }

    public void Delete(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();

    public void DeleteAll() => throw new NotSupportedException();

    public bool Exist(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();

    public int Count() => _machines.Count;

    public int Count(Expression<Func<Machine, bool>> predicate) => throw new NotSupportedException();
  }

  sealed class MultiMachineDataContext(IEnumerable<Machine> machines) : IDataContext
  {
    public MultiMachineRepository RepositoryInstance { get; } = new(machines);

    public IRepository<T> Repository<T>()
      where T : class =>
      typeof(T) == typeof(Machine)
        ? (IRepository<T>)(object)RepositoryInstance
        : throw new NotSupportedException();

    public IValueStore ValueStore() => throw new NotSupportedException();

    public void Dispose() { }
  }

  sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
  {
    public string EnvironmentName { get; set; } = environmentName;
    public string ApplicationName { get; set; } = "Overseer.Server";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
  }
}
