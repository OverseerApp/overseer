using Overseer.Server.Channels;
using Overseer.Server.Integration;

namespace Overseer.Server.Plugins;

/// <summary>
/// Builds in-process plugin contexts. The HTTP client factory is injected rather than resolved here
/// so the certificate-exclusion policy stays in one place.
/// </summary>
public sealed class PluginContextProvider(
  IMachineStatusChannel statusChannel,
  IPluginHttpClientProvider httpClientProvider,
  IPluginDataPathProvider dataPaths
) : IPluginContextProvider
{
  public IPluginContext CreateContext(PluginManifest manifest)
  {
    var descriptor = new PluginDescriptor(manifest.Id, manifest.Name, manifest.Version, manifest.Capabilities);

    return new PluginContext(
      descriptor,
      statusChannel,
      new PluginLogger(manifest.Id),
      new FilePluginSettingsStore(dataPaths.For(manifest.Id)),
      httpClientProvider.Create
    );
  }
}

/// <summary>
/// Per-plugin writable directory, kept outside the install directory so updates can replace it wholesale.
/// </summary>
public interface IPluginDataPathProvider
{
  string For(string pluginId);
}
