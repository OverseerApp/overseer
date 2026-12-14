using log4net;

namespace Overseer.Server.Plugins.Sources;

/// <summary>
/// Chooses the plugin source from configuration (<c>Plugins:Source</c>, <c>Plugins:SourceUrl</c>, or the
/// <c>Plugins__Source</c>/<c>Plugins__SourceUrl</c> environment variables).
/// </summary>
public static class PluginSourceFactory
{
  static readonly ILog Log = LogManager.GetLogger(typeof(PluginSourceFactory));

  public const string GitHub = "GitHub";
  public const string Dev = "Dev";

  public static IPluginSource Create(IConfiguration configuration, IHostEnvironment environment, IHttpClientFactory httpClientFactory)
  {
    var source = configuration["Plugins:Source"];
    if (string.IsNullOrWhiteSpace(source) || string.Equals(source, GitHub, StringComparison.OrdinalIgnoreCase))
      return new GitHubPluginSource(httpClientFactory);

    if (!string.Equals(source, Dev, StringComparison.OrdinalIgnoreCase))
    {
      Log.Error($"Unknown plugin source '{source}'; using {GitHub}.");
      return new GitHubPluginSource(httpClientFactory);
    }

    // A dev feed serves unreviewed local builds, so a production server must never be redirected to
    // one by a stray environment variable.
    if (!environment.IsDevelopment())
    {
      Log.Error($"Plugin source '{Dev}' is only allowed in the Development environment; using {GitHub}.");
      return new GitHubPluginSource(httpClientFactory);
    }

    if (!Uri.TryCreate(configuration["Plugins:SourceUrl"], UriKind.Absolute, out var url))
    {
      Log.Error($"Plugin source '{Dev}' requires Plugins:SourceUrl; using {GitHub}.");
      return new GitHubPluginSource(httpClientFactory);
    }

    if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
    {
      Log.Error($"Plugin source URL '{url}' must use HTTP or HTTPS; using {GitHub}.");
      return new GitHubPluginSource(httpClientFactory);
    }

    Log.Info($"Using development plugin source at {url}");
    return new HttpPluginSource(httpClientFactory, url);
  }
}
