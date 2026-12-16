using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Overseer.Server.Integration;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Models;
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
  public async Task ConfigurationProviderOverseerExceptionCrossesThePipeIntact()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    var configProvider = await runtime.CreateConfigurationProviderAsync("TestPrinter");
    Assert.NotNull(configProvider);

    var exception = await Assert.ThrowsAsync<OverseerException>(
      () => configProvider!.ConfigureAsync(new Machine { Id = 1, Name = "invalid-config", MachineType = "TestPrinter" })
    );

    Assert.Equal("invalid_request", exception.Message);
    Assert.NotNull(exception.Properties);
  }

  [Fact]
  public async Task RejectedSelfSignedCertificateIsReturnedAsCertificateException()
  {
    using var server = new SelfSignedHttpsServer();
    var runtime = await CreateRuntime(new RejectCertificates());
    await using var _ = runtime;

    var configProvider = await runtime.CreateConfigurationProviderAsync("TestPrinter");
    Assert.NotNull(configProvider);

    var machine = new Machine { Id = 1, Name = "request-url", MachineType = "TestPrinter" };
    machine.SetProperty("Url", server.Url);

    var exception = await Assert.ThrowsAsync<OverseerException>(() => configProvider!.ConfigureAsync(machine));

    Assert.Equal("certificate_exception", exception.Message);
    var details = Assert.IsType<CertificateDetails>(exception.Properties);
    Assert.Equal(server.Thumbprint.ToLowerInvariant(), details.Thumbprint);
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
    Assert.Equal(1, runtime.GetHealth().RestartCount);

    // And the restarted plugin still works.
    var healthy = await runtime.CreateProviderAsync("TestPrinter", new Machine { Id = 11, Name = "Fine", MachineType = "TestPrinter" });
    var sink = new CollectingSink();
    await healthy.StartAsync(new Machine { Id = 11, Name = "Fine", MachineType = "TestPrinter" }, 1000, sink);
    Assert.Equal(11, (await sink.WaitForStatus()).MachineId);
  }

  [Fact]
  public async Task ProvidersRunningWhenThePluginCrashesAreStartedAgainInTheNewProcess()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    var machine = new Machine { Id = 21, Name = "crash-on-pause", MachineType = "TestPrinter" };
    var provider = await runtime.CreateProviderAsync("TestPrinter", machine);
    var sink = new CollectingSink();
    await provider.StartAsync(machine, 1000, sink);
    await sink.WaitForStatus();

    await Assert.ThrowsAnyAsync<Exception>(async () => await provider.PauseJobAsync());

    // The machine is reported offline while the plugin is down, then reports again from the new
    // process without anyone restarting monitoring.
    await WaitUntil(() =>
    {
      var states = sink.States();
      var offline = states.LastIndexOf(MachineState.Offline);
      return Task.FromResult(offline >= 0 && states.Skip(offline + 1).Contains(MachineState.Operational));
    });
    Assert.True(runtime.GetHealth().RestartCount > 0);

    // The provider the caller already holds talks to the new process.
    await provider.ResumeJobAsync();
    await provider.StopAsync();
  }

  [Fact]
  public async Task AnalyzersRunningWhenThePluginCrashesAreStartedAgainInTheNewProcess()
  {
    var runtime = await CreateRuntime();
    await using var _ = runtime;

    var analyzer = await runtime.CreateFailureDetectionAnalyzerAsync();
    Assert.NotNull(analyzer);
    const string url = "http://example.invalid/stream";

    // Job sentinels start the analyzer before every frame; that must not reset the plugin's analyzer.
    await analyzer!.StartAsync(url);
    Assert.Null(await analyzer.AnalyzeAsync());
    await analyzer.StartAsync(url);
    Assert.NotNull(await analyzer.AnalyzeAsync());

    // Crash the process through a provider while the analyzer is running.
    var machine = new Machine { Id = 22, Name = "crash-on-pause", MachineType = "TestPrinter" };
    var provider = await runtime.CreateProviderAsync("TestPrinter", machine);
    await provider.StartAsync(machine, 1000, new CollectingSink());
    await Assert.ThrowsAnyAsync<Exception>(async () => await provider.PauseJobAsync());

    await WaitUntil(() => Task.FromResult(runtime.GetHealth() is { State: PluginState.Running, RestartCount: > 0 }));

    // The new process knows the analyzer: a fresh one reports no verdict for its first frame, where an
    // unknown analyzer id would fail the request.
    await WaitUntil(async () =>
    {
      try
      {
        return await analyzer.AnalyzeAsync() is null;
      }
      catch
      {
        // The old connection is gone and the restored one may not be up yet.
        return false;
      }
    });
    Assert.NotNull(await analyzer.AnalyzeAsync());

    await analyzer.DisposeAsync();
  }

  static async Task<OutOfProcessPluginRuntime> CreateRuntime(ICertificateExceptionNotifier? certificateNotifier = null)
  {
    Assert.True(Directory.Exists(TestPluginDirectory), $"The test plugin was not staged in {TestPluginDirectory}. Build the test project first.");

    var runtime = new OutOfProcessPluginRuntime(
      TestPluginDirectory,
      new FilePluginSettingsStore(Path.Combine(Path.GetTempPath(), $"overseer-test-{Guid.NewGuid():N}")),
      certificateNotifier ?? new AlwaysTrustCertificates()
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

  sealed class RejectCertificates : ICertificateExceptionNotifier
  {
    public bool IsExcluded(string thumbprint) => false;
  }

  sealed class SelfSignedHttpsServer : IDisposable
  {
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stopping = new();
    readonly X509Certificate2 _certificate;
    readonly Task _serveTask;

    public SelfSignedHttpsServer()
    {
      using var key = RSA.Create(2048);
      var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
      var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
      subjectAlternativeNames.AddDnsName("localhost");
      request.CertificateExtensions.Add(subjectAlternativeNames.Build());
      using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
      _certificate = X509CertificateLoader.LoadPkcs12(
        certificate.Export(X509ContentType.Pfx),
        (string?)null,
        X509KeyStorageFlags.UserKeySet
      );

      _listener.Start();
      Url = $"https://localhost:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
      _serveTask = ServeAsync();
    }

    public string Url { get; }
    public string Thumbprint => _certificate.Thumbprint;

    async Task ServeAsync()
    {
      try
      {
        using var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
        using var stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsServerAsync(
          new SslServerAuthenticationOptions { ServerCertificate = _certificate },
          _stopping.Token
        );
        using (var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true))
        {
          while (await reader.ReadLineAsync(_stopping.Token) is { Length: > 0 }) { }
        }

        await stream.WriteAsync(
          Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"),
          _stopping.Token
        );
      }
      catch (Exception exception) when (exception is IOException or System.Security.Authentication.AuthenticationException)
      {
        // The client aborts the TLS handshake after rejecting the self-signed certificate.
      }
      catch (SocketException) when (_stopping.IsCancellationRequested)
      {
      }
      catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
      {
      }
    }

    public void Dispose()
    {
      _stopping.Cancel();
      _listener.Stop();
      _serveTask.GetAwaiter().GetResult();
      _certificate.Dispose();
      _stopping.Dispose();
    }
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

    public List<MachineState> States()
    {
      lock (_gate)
        return [.. _statuses.Select(s => s.State)];
    }

    public async Task<MachineStatus> WaitForStatus()
    {
      await _signal.WaitAsync(TimeSpan.FromSeconds(30));

      lock (_gate)
        return _statuses[^1];
    }
  }
}
