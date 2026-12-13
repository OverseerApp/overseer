using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Overseer.Server.Channels;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Machines;
using Overseer.Server.Plugins;
using Overseer.Server.Plugins.Sources;

namespace Overseer.PluginHost.Tests;

public sealed class PluginManagerTests : IDisposable
{
  readonly string _root = Path.Combine(Path.GetTempPath(), "overseer-plugin-manager-tests", Guid.NewGuid().ToString("N"));
  readonly FakeSource _source = new();
  readonly RestartMonitoringChannel _restartMonitoring = new();
  readonly FakeMachineManager _machines = new();
  readonly PluginRuntimeManager _runtimeManager;
  readonly PluginManager _manager;

  public PluginManagerTests()
  {
    var paths = new PluginPathResolver(_root, Path.Combine(_root, ".data"));
    _runtimeManager = new PluginRuntimeManager(paths, new FakeRuntimeFactory());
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

    public int RegistryCalls { get; private set; }

    public void Add(string id, string name, string version, byte[] package, string? sha256 = null)
    {
      _entries.Add(new PluginRegistryEntry(id, name, null, null, null, null, null));
      var checksum = sha256 ?? Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
      // Tags carry a "v" prefix on GitHub; installed manifests do not.
      _releases[id] = (new PluginRelease(id, $"v{version}", new Uri($"https://example.test/{id}.zip"), checksum), package);
    }

    public Task<IReadOnlyList<PluginRegistryEntry>> GetRegistryAsync(CancellationToken cancellationToken = default)
    {
      RegistryCalls++;
      return Task.FromResult<IReadOnlyList<PluginRegistryEntry>>(_entries);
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

    public IReadOnlyList<MachineTypeDescriptor> GetMachineTypes() => [new MachineTypeDescriptor { Name = $"{manifest.Id}.printer" }];

    public Task<IMachineProvider> CreateProviderAsync(string machineType, Machine machine, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<IMachineConfigurationProvider?> CreateConfigurationProviderAsync(string machineType, CancellationToken cancellationToken = default) =>
      Task.FromResult<IMachineConfigurationProvider?>(null);

    public Task<IFailureDetectionAnalyzer?> CreateFailureDetectionAnalyzerAsync(CancellationToken cancellationToken = default) =>
      Task.FromResult<IFailureDetectionAnalyzer?>(null);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  sealed class FakeHttpClientFactory : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new();
  }

  sealed class FakeMachineManager : IMachineManager
  {
    readonly List<Machine> _machines = [];

    public void Add(int id, string name, string machineType) => _machines.Add(new Machine { Id = id, Name = name, MachineType = machineType });

    public IReadOnlyList<Machine> GetMachines(bool maskSensitiveData = false) => [.. _machines];

    public Machine GetMachine(int id) => _machines.Single(m => m.Id == id);

    public Machine? DeleteMachine(int machineId)
    {
      var machine = _machines.SingleOrDefault(m => m.Id == machineId);
      if (machine is not null)
        _machines.Remove(machine);
      return machine;
    }

    public IDictionary<string, IEnumerable<Overseer.Server.Models.MachineMetadata>> GetMachineMetadata() => throw new NotSupportedException();

    public Task<Machine> CreateMachine(Machine machine) => throw new NotSupportedException();

    public Task<Machine> UpdateMachine(Machine machine) => throw new NotSupportedException();

    public void SortMachines(List<int> sortOrder) => throw new NotSupportedException();

    public Task EnableMonitoring(int machineId) => throw new NotSupportedException();

    public Task DisableMonitoring(int machineId) => throw new NotSupportedException();
  }

  sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
  {
    public string EnvironmentName { get; set; } = environmentName;
    public string ApplicationName { get; set; } = "Overseer.Server";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
  }
}
