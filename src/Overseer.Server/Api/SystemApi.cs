using Overseer.Server.Models;
using Overseer.Server.Services;
using Overseer.Server.System;

namespace Overseer.Server.Api
{
  public static class SystemApi
  {
    public static RouteGroupBuilder MapSystemApi(this RouteGroupBuilder builder)
    {
      var group = builder.MapGroup("/system").WithTags("System");
      group.RequireAuthorization();

      group.MapGet("/ping", (IRateLimitingService rateLimiter, HttpContext context) => Results.Ok(new { message = "pong" }));

      // Reporting only: an image cannot replace itself, so there is no install endpoint. Cached so
      // opening the About page repeatedly doesn't spend the container's unauthenticated GitHub rate
      // limit; "?refresh" bypasses the cache.
      group
        .MapGet(
          "/updates",
          async (ISystemManager systemService) =>
          {
            var updateInfo = await systemService.CheckForUpdates();
            return Results.Ok(updateInfo);
          }
        )
        .RequireAuthorization(AccessLevel.Administrator.ToString())
        .CacheOutput("RefreshCache");

      return builder;
    }
  }
}
