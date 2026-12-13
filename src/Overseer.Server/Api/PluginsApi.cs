using Microsoft.AspNetCore.OutputCaching;
using Overseer.Server.Models;
using Overseer.Server.Plugins;

namespace Overseer.Server.Api;

public static class PluginsApi
{
  /// <summary>
  /// Output cache tag for the plugin list, evicted whenever plugins change.
  /// </summary>
  public const string CacheTag = "plugins";

  public static RouteGroupBuilder MapPluginsApi(this RouteGroupBuilder builder)
  {
    var group = builder.MapGroup("plugins").WithTags("Plugins");

    group.RequireAuthorization(AccessLevel.Administrator.ToString());

    group.MapGet("/", (IPluginManager pluginManager) => pluginManager.GetRegistryItems()).CacheOutput("RefreshCache");

    // Only the id is accepted: which package to download and its checksum are resolved server side
    // from the plugin source, so a caller cannot point the server at an arbitrary package.
    group.MapPost(
      "/{pluginId}",
      async (string pluginId, IPluginManager pluginManager, IOutputCacheStore cache) =>
        await ChangingPlugins(cache, () => pluginManager.InstallPlugin(pluginId))
    );

    group.MapDelete(
      "/{pluginId}",
      async (string pluginId, IPluginManager pluginManager, IOutputCacheStore cache) =>
        await ChangingPlugins(cache, () => pluginManager.UninstallPlugin(pluginId))
    );

    // Lets the UI warn which machines an uninstall will remove.
    group.MapGet("/{pluginId}/machines", (string pluginId, IPluginManager pluginManager) => pluginManager.GetMachinesUsingPlugin(pluginId));

    // Installed plugins report their own runtime state, including why a load failed.
    group.MapGet("/installed", (IPluginManager pluginManager) => pluginManager.GetInstalledPlugins());

    group.MapPost(
      "/{pluginId}/restart",
      async (string pluginId, IPluginManager pluginManager, IOutputCacheStore cache) =>
        await ChangingPlugins(cache, () => pluginManager.RestartPlugin(pluginId)) ? Results.Ok() : Results.NotFound()
    );

    // Health is separate from /installed because the UI polls it on its own cadence: an out of
    // process plugin can be Running, Degraded (crashed, restarting) or parked after repeated crashes.
    group.MapGet("/{pluginId}/health", (string pluginId, PluginRuntimeManager runtimeManager) =>
    {
      var runtime = runtimeManager.Find(pluginId);
      return runtime is null ? Results.NotFound() : Results.Ok(runtime.GetHealth());
    });

    return builder;
  }

  /// <summary>
  /// Runs a plugin change and drops the cached plugin list afterwards, whatever the outcome: even a
  /// failed install can leave a plugin on disk in a faulted state the list must show.
  /// </summary>
  static async Task<bool> ChangingPlugins(IOutputCacheStore cache, Func<Task<bool>> change)
  {
    try
    {
      return await change();
    }
    finally
    {
      await cache.EvictByTagAsync(CacheTag, CancellationToken.None);
    }
  }
}
