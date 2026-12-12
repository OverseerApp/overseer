using System.Net;
using System.Text.Json;
using log4net;

namespace Overseer.Server.Plugins.Sources;

/// <summary>
/// A plugin feed served over HTTP by <c>Overseer.DevPluginServer</c>, used for local development so
/// plugins are installed through the UI exactly like production, just from local builds.
///
/// Feed contract:
/// <list type="bullet">
///   <item><c>GET {base}/registry</c> - registry entries, same shape as the public registry.</item>
///   <item><c>GET {base}/plugins/{id}/releases/latest</c> - <c>{ "version": "...", "sha256": "..." }</c>.</item>
///   <item><c>GET {base}/plugins/{id}/releases/{version}/package</c> - the zip.</item>
/// </list>
/// </summary>
public sealed class HttpPluginSource : IPluginSource
{
  static readonly ILog Log = LogManager.GetLogger(typeof(HttpPluginSource));

  readonly HttpClient _httpClient;
  readonly Uri _baseUrl;

  public HttpPluginSource(IHttpClientFactory httpClientFactory, Uri baseUrl)
  {
    if (!baseUrl.IsAbsoluteUri || (baseUrl.Scheme != Uri.UriSchemeHttp && baseUrl.Scheme != Uri.UriSchemeHttps))
      throw new ArgumentException($"Plugin source URL must be an absolute http(s) URL: {baseUrl}", nameof(baseUrl));

    _httpClient = httpClientFactory.CreateClient(nameof(HttpPluginSource));
    _baseUrl = new Uri(baseUrl.AbsoluteUri.TrimEnd('/') + "/");
  }

  public Uri BaseUrl => _baseUrl;

  public async Task<IReadOnlyList<PluginRegistryEntry>> GetRegistryAsync(CancellationToken cancellationToken = default)
  {
    var url = new Uri(_baseUrl, "registry");
    try
    {
      return PluginRegistryParser.Parse(await _httpClient.GetStringAsync(url, cancellationToken));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      Log.Error($"Failed to fetch plugin registry from '{url}': {ex.Message}", ex);
      throw new Exception($"Failed to fetch plugin registry from '{url}'. Is the dev plugin server running?", ex);
    }
  }

  public async Task<PluginRelease?> GetLatestReleaseAsync(PluginRegistryEntry entry, CancellationToken cancellationToken = default)
  {
    if (!PluginIdentity.IsValidId(entry.Id))
      return null;

    using var response = await _httpClient.GetAsync(new Uri(_baseUrl, $"plugins/{entry.Id}/releases/latest"), cancellationToken);
    if (response.StatusCode == HttpStatusCode.NotFound)
      return null;

    response.EnsureSuccessStatusCode();

    var latest = await JsonSerializer.DeserializeAsync<FeedRelease>(
      await response.Content.ReadAsStreamAsync(cancellationToken),
      PluginRegistryParser.JsonOptions,
      cancellationToken
    );

    var sha256 = PluginIdentity.NormalizeSha256(latest?.Sha256);
    if (latest is null || !PluginIdentity.IsValidVersion(latest.Version) || sha256 is null)
    {
      Log.Warn($"Dev plugin feed returned an invalid release for {entry.Id}.");
      return null;
    }

    return new PluginRelease(entry.Id, latest.Version!, new Uri(_baseUrl, $"plugins/{entry.Id}/releases/{latest.Version}/package"), sha256);
  }

  public async Task<Stream> OpenPackageAsync(PluginRelease release, CancellationToken cancellationToken = default)
  {
    if (!_baseUrl.IsBaseOf(release.PackageUrl))
      throw new InvalidOperationException($"Refusing to download plugin package from '{release.PackageUrl}'.");

    var response = await _httpClient.GetAsync(release.PackageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    response.EnsureSuccessStatusCode();
    return await response.Content.ReadAsStreamAsync(cancellationToken);
  }

  sealed record FeedRelease(string? Version, string? Sha256);
}
