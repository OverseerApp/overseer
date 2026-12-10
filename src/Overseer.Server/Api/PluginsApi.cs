using Overseer.Server.Models;
using Overseer.Server.Plugins;
using Overseer.Server.Plugins.Models;

namespace Overseer.Server.Api;

public static class PluginsApi
{
  public static RouteGroupBuilder MapPluginsApi(this RouteGroupBuilder builder)
  {
    var group = builder.MapGroup("plugins").WithTags("Plugins");

    group.RequireAuthorization(AccessLevel.Administrator.ToString());

    group.MapGet("/", (IPluginManager pluginManager) => pluginManager.GetRegistryItems()).CacheOutput("RefreshCache");

    group.MapPost("/", async (PluginRegistryItem item, IPluginManager pluginManager) => await pluginManager.InstallPlugin(item));

    group.MapDelete("/{pluginName}", (string pluginName, IPluginManager pluginManager) => pluginManager.UninstallPlugin(pluginName));

    // Installed plugins report their own runtime state, including why a load failed.
    group.MapGet("/installed", (IPluginManager pluginManager) => pluginManager.GetInstalledPlugins());

    group.MapPost("/{pluginId}/restart", async (string pluginId, IPluginManager pluginManager) =>
      await pluginManager.RestartPlugin(pluginId) ? Results.Ok() : Results.NotFound()
    );

    return builder;
  }
}
