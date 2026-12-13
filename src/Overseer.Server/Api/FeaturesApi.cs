using Overseer.Server.Plugins;

namespace Overseer.Server.Api;

public static class FeaturesApi
{
  public static RouteGroupBuilder MapFeaturesApi(this RouteGroupBuilder builder)
  {
    var group = builder.MapGroup("/features").WithTags("Features").CacheOutput("ColdCache");
    group.RequireAuthorization();

    // AI monitoring is available when a running plugin contributes a failure detection analyzer.
    group.MapGet("/ai-monitoring", (PluginRuntimeManager pluginRuntimeManager) =>
      Results.Ok(
        pluginRuntimeManager.Runtimes.Any(r =>
          r.State == PluginState.Running && r.Manifest.Capabilities.HasFlag(Overseer.Server.Integration.PluginCapabilities.FailureDetectionAnalyzer)
        )
      )
    );

    return builder;
  }
}
