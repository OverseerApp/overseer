namespace Overseer.Server.Plugins;

/// <summary>
/// Creates HTTP clients for plugins. Clients tolerate the self-signed certificates common on 3D
/// printers because <c>CertificateExceptionService</c> installs a process-wide
/// <see cref="System.Net.ServicePointManager.ServerCertificateValidationCallback"/>, which
/// <see cref="SocketsHttpHandler"/> honours by default. Providers must use this instead of building
/// their own handlers so that policy stays in one place.
/// </summary>
public interface IPluginHttpClientProvider
{
  HttpClient Create(string? name = null);
}

/// <summary>
/// All plugin clients share one handler, so they share one connection pool and one certificate policy.
/// </summary>
public sealed class PluginHttpClientProvider : IPluginHttpClientProvider
{
  static readonly HttpClient Shared = new(
    new SocketsHttpHandler
    {
      PooledConnectionLifetime = TimeSpan.FromMinutes(5),
      UseCookies = false,
    }
  )
  {
    Timeout = TimeSpan.FromSeconds(30),
  };

  public HttpClient Create(string? name = null) => Shared;
}
