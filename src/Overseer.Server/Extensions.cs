using System.Net;
using System.Reflection;
using System.Security.Claims;
using log4net;
using Microsoft.AspNetCore.Diagnostics;
using Octokit;
using Overseer.Server.Channels;
using Overseer.Server.Data;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Common;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Machines;
using Overseer.Server.Models;
using Overseer.Server.Notifications;
using Overseer.Server.Plugins;
using Overseer.Server.Services;
using Overseer.Server.System;
using Overseer.Server.Users;
using Machine = Overseer.Server.Integration.Machines.Machine;

namespace Overseer.Server;

public static class Extensions
{
  static readonly ILog Log = LogManager.GetLogger("Overseer.Server");

  public static void DoNotAwait(this Task _) { }

  /// <summary>
  /// Will return all non-abstract class types that are assignable to the base type
  /// that exist within the assembly for that type
  /// </summary>
  public static IReadOnlyList<Type> GetAssignableTypes(this Type baseType)
  {
    IEnumerable<Type> types;

    try
    {
      types = baseType.Assembly.GetTypes();
    }
    catch (ReflectionTypeLoadException ex)
    {
      types = ex.Types.Where(t => t != null)!;
    }

    return [.. types.Where(type => baseType.IsAssignableFrom(type) && type.IsClass && !type.IsAbstract)];
  }

  public static void AddOrReplace<TKey, TValue>(this IDictionary<TKey, TValue> dictionary, TKey key, TValue value)
  {
    if (!dictionary.TryAdd(key, value))
    {
      dictionary[key] = value;
    }
  }

  public static IServiceCollection AddOverseerDependencies(this IServiceCollection services, IDataContext context)
  {
    services.AddHttpClient();
    services.AddSingleton(context);

    // Plugin plumbing. The runtime manager owns every loaded plugin and is the only seam the rest of
    // the server uses to reach plugin code.
    services.AddSingleton<PluginPathResolver>();
    services.AddSingleton<IPluginDataPathProvider>(sp => sp.GetRequiredService<PluginPathResolver>());
    services.AddSingleton<IPluginHttpClientProvider, PluginHttpClientProvider>();
    services.AddSingleton<IPluginContextProvider, PluginContextProvider>();
    services.AddSingleton<ICertificateExceptionNotifier, CertificateExceptionNotifier>();
    services.AddSingleton<IPluginRuntimeFactory>(sp =>
    {
      // Process isolation is the default and the point of the v2 architecture, but a host that
      // cannot spawn processes (or a test that wants speed) can opt back into in-process loading.
      var inProcess = string.Equals(Environment.GetEnvironmentVariable("OVERSEER_PLUGIN_HOST"), "in-process", StringComparison.OrdinalIgnoreCase);

      return inProcess
        ? new InProcessPluginRuntimeFactory(sp.GetRequiredService<IPluginContextProvider>())
        : new OutOfProcessPluginRuntimeFactory(sp.GetRequiredService<IPluginDataPathProvider>(), sp.GetRequiredService<ICertificateExceptionNotifier>());
    });
    services.AddSingleton(sp => new PluginRuntimeManager(sp.GetRequiredService<PluginPathResolver>(), sp.GetRequiredService<IPluginRuntimeFactory>()));
    services.AddSingleton<MachineProviderManager>();

    services.AddSingleton<Func<Machine, MachineJob, JobSentinel>>(provider =>
      (machine, job) =>
      {
        // A job could in theory be watched by several analyzer plugins; for now the first one wins,
        // matching the previous single-analyzer behaviour.
        var pluginRuntimeManager = provider.GetRequiredService<PluginRuntimeManager>();
        var jobFailureChannel = provider.GetRequiredService<IJobFailureChannel>();
        var configurationManager = provider.GetRequiredService<Settings.IConfigurationManager>();
        return new JobSentinel(machine, job, ct => pluginRuntimeManager.CreateFailureDetectionAnalyzerAsync(ct), configurationManager, jobFailureChannel);
      }
    );
    services.AddTransient<IAuthenticationManager, Users.AuthenticationManager>();
    services.AddTransient<IAuthorizationManager, AuthorizationManager>();
    services.AddSingleton<IRateLimitingService, RateLimitingService>();
    services.AddTransient<Settings.IConfigurationManager, Settings.ConfigurationManager>();
    services.AddTransient<IUserManager, UserManager>();
    services.AddTransient<IMachineManager, MachineManager>();
    services.AddTransient<IControlManager, ControlManager>();
    services.AddTransient<ISystemManager, SystemManager>();
    services.AddTransient<IGitHubClient>((_) => new GitHubClient(new ProductHeaderValue("OverseerApp")));
    services.AddTransient<IPluginManager, PluginManager>();
    services.AddTransient<INotificationsManager, NotificationsManager>();

    services.AddSingleton<IMonitoringService, MonitoringService>();
    services.AddSingleton<IMachineStatusChannel, MachineStatusChannel>();
    services.AddSingleton<IRestartMonitoringChannel, RestartMonitoringChannel>();
    services.AddSingleton<ICertificateExceptionChannel, CertificateExceptionChannel>();
    services.AddSingleton<INotificationChannel, NotificationChannel>();
    services.AddSingleton<IJobFailureChannel, JobFailureChannel>();

    services.AddHostedService<MachineStatusUpdateService>();
    services.AddHostedService<CertificateExceptionService>();
    services.AddHostedService<RestartMonitoringService>();
    services.AddHostedService<MachineJobService>();
    services.AddHostedService<NotificationService>();
    services.AddHostedService<JobSentinelService>();
    services.AddHostedService<JobFailureService>();

    // Plugins are discovered and loaded at startup by PluginInitializationService, so a plugin that
    // fails to load cannot prevent the server from starting.
    services.AddHostedService<PluginInitializationService>();

    return services;
  }

  public static WebApplication HandleOverseerExceptions(this WebApplication app)
  {
    app.UseExceptionHandler(builder =>
    {
      builder.Run(async context =>
      {
        var exception = context.Features.Get<IExceptionHandlerFeature>()!.Error;
        if (exception != null)
        {
          Log.Error("Server Error", exception);
          if (exception.InnerException != null)
          {
            exception = exception.InnerException;
          }

          object exceptionModel = exception is OverseerException oEx
            ? new
            {
              message = oEx.Message,
              oEx.Properties,
              exceptionType = "overseer",
            }
            : new { message = exception.Message };

          context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
          context.Response.ContentType = "application/json";
          await context.Response.WriteAsJsonAsync(exceptionModel);
        }
      });
    });

    return app;
  }

  public static UserDisplay GetUser(this ClaimsPrincipal principal, IUserManager userManager)
  {
    var isAuthenticated = principal?.Identity?.IsAuthenticated ?? false;
    if (!isAuthenticated)
    {
      throw new OverseerException("unauthenticated");
    }

    var userIdClaim = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    if (userIdClaim == null || !int.TryParse(userIdClaim, out var userId))
    {
      throw new OverseerException("invalid_user");
    }

    var user = userManager.GetUser(userId);
    if (user == null)
    {
      throw new OverseerException("user_not_found");
    }

    return user;
  }
}
