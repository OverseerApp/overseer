using Overseer.Server.Plugins;
using Overseer.Server.System;

namespace Overseer.Server.Api;

public static class FeaturesApi
{
  public static RouteGroupBuilder MapFeaturesApi(this RouteGroupBuilder builder)
  {
    var group = builder.MapGroup("/features").WithTags("Features").CacheOutput("ColdCache");
    group.RequireAuthorization();

    // AI monitoring is available when any loaded plugin contributes a failure detection analyzer.
    group.MapGet("/ai-monitoring", (PluginRuntimeManager pluginRuntimeManager) =>
      Results.Ok(pluginRuntimeManager.Runtimes.Any(r => r.Manifest.Capabilities.HasFlag(Overseer.Server.Integration.PluginCapabilities.FailureDetectionAnalyzer)))
    );

    group.MapGet("/auto-update", (ISystemManager systemService) => Results.Ok(systemService.CanAutoUpdate()));

    return builder;
  }
}
