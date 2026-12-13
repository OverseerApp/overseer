using Overseer.Server.Integration;
using Overseer.Server.Plugins;

namespace Overseer.PluginHost.Tests;

/// <summary>
/// Contract negotiation happens before any plugin code runs, so a plugin built for a different
/// contract must be refused rather than loaded and allowed to misbehave.
/// </summary>
public class ContractNegotiationTests
{
  [Fact]
  public void APluginRequiringANewerContractIsRejected()
  {
    var manifest = new PluginManifest
    {
      Id = "future",
      Name = "Future",
      Version = "1.0.0",
      Entry = "Future.dll",
      EntryType = "Future.Plugin",
      Contract = new PluginContractRange(Min: "99.0.0"),
    };

    Assert.False(manifest.IsCompatibleWith(Version.Parse(PluginContract.Version)));
  }

  [Fact]
  public void APartialMaxVersionIsTreatedAsAPrefixBound()
  {
    var manifest = new PluginManifest
    {
      Id = "current",
      Name = "Current",
      Version = "1.0.0",
      Entry = "Current.dll",
      EntryType = "Current.Plugin",
      Contract = new PluginContractRange(Min: "2.0.0", Max: "2"),
    };

    Assert.True(manifest.IsCompatibleWith(Version.Parse("2.0.0")));
    Assert.True(manifest.IsCompatibleWith(Version.Parse("2.7.1")));
    Assert.False(manifest.IsCompatibleWith(Version.Parse("3.0.0")));
  }

  [Fact]
  public async Task LoadingADirectoryWithAnIncompatibleManifestFailsWithoutStartingAProcess()
  {
    var directory = Path.Combine(Path.GetTempPath(), $"overseer-incompatible-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);

    try
    {
      File.WriteAllText(
        Path.Combine(directory, "plugin.json"),
        """
        {
          "id": "incompatible",
          "name": "Incompatible",
          "version": "1.0.0",
          "entry": "Incompatible.dll",
          "entryType": "Incompatible.Plugin",
          "contract": { "min": "99.0.0" }
        }
        """
      );

      var runtime = new OutOfProcessPluginRuntime(
        directory,
        new FilePluginSettingsStore(Path.Combine(directory, "data")),
        new AlwaysTrustCertificates()
      );

      await Assert.ThrowsAsync<PluginLoadException>(() => runtime.LoadAsync());
      Assert.Equal(PluginState.Incompatible, runtime.State);
      Assert.False(string.IsNullOrWhiteSpace(runtime.StatusMessage));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  [Fact]
  public async Task LoadingADirectoryWithoutAManifestFails()
  {
    var directory = Path.Combine(Path.GetTempPath(), $"overseer-nomanifest-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);

    try
    {
      var runtime = new OutOfProcessPluginRuntime(
        directory,
        new FilePluginSettingsStore(Path.Combine(directory, "data")),
        new AlwaysTrustCertificates()
      );

      await Assert.ThrowsAsync<PluginLoadException>(() => runtime.LoadAsync());
      Assert.Equal(PluginState.Incompatible, runtime.State);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  sealed class AlwaysTrustCertificates : ICertificateExceptionNotifier
  {
    public bool IsExcluded(string thumbprint) => true;
  }
}
