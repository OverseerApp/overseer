using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Primitives;

namespace Overseer.Server.Infrastructure;

/// <summary>
/// Caches a response but lets <c>?refresh</c> bypass the lookup. The refreshed response replaces the
/// normal entry rather than being stored under its own key, so later plain requests see it.
/// </summary>
public class RefreshCachePolicy : IOutputCachePolicy
{
  public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellationToken)
  {
    var refreshRequested = context.HttpContext.Request.Query.ContainsKey("refresh");
    context.EnableOutputCaching = true;
    context.AllowCacheLookup = !refreshRequested;
    context.AllowCacheStorage = true;

    // The default policy varies the key by every query value, which would make "?refresh=true" a
    // separate entry and leave the plain one stale.
    context.CacheVaryByRules.QueryKeys = StringValues.Empty;

    return ValueTask.CompletedTask;
  }

  public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;

  public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
