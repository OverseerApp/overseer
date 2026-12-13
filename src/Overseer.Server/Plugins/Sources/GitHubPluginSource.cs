using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using log4net;

namespace Overseer.Server.Plugins.Sources;

/// <summary>
/// The production source: the curated registry in OverseerApp/overseer.plugin-registry, with each
/// plugin's latest GitHub release as the package. The checksum is the digest GitHub computes for the
/// uploaded release asset, so a package altered in transit or swapped on the CDN is rejected.
/// </summary>
public sealed class GitHubPluginSource(IHttpClientFactory httpClientFactory) : IPluginSource
{
  static readonly ILog Log = LogManager.GetLogger(typeof(GitHubPluginSource));

  public const string RegistryUrl = "https://raw.githubusercontent.com/OverseerApp/overseer.plugin-registry/refs/heads/main/plugins.json";

  const string ApiBase = "https://api.github.com";

  readonly HttpClient _httpClient = CreateClient(httpClientFactory);

  static HttpClient CreateClient(IHttpClientFactory factory)
  {
    var client = factory.CreateClient(nameof(GitHubPluginSource));
    client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OverseerApp", "1.0"));
    return client;
  }

  public async Task<IReadOnlyList<PluginRegistryEntry>> GetRegistryAsync(CancellationToken cancellationToken = default)
  {
    try
    {
      return PluginRegistryParser.Parse(await _httpClient.GetStringAsync(RegistryUrl, cancellationToken));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      Log.Error($"Failed to fetch plugin registry from '{RegistryUrl}': {ex.Message}", ex);
      throw new Exception($"Failed to fetch plugin registry from '{RegistryUrl}'. See inner exception for details.", ex);
    }
  }

  public async Task<PluginRelease?> GetLatestReleaseAsync(PluginRegistryEntry entry, CancellationToken cancellationToken = default)
  {
    if (!TryParseRepository(entry.GithubRepository, out var owner, out var repo))
    {
      Log.Warn($"Plugin {entry.Id} has an invalid GitHub repository '{entry.GithubRepository}'.");
      return null;
    }

    using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/repos/{owner}/{repo}/releases/latest");
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

    using var response = await _httpClient.SendAsync(request, cancellationToken);
    response.EnsureSuccessStatusCode();

    var release = await JsonSerializer.DeserializeAsync<GitHubRelease>(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
    if (release?.TagName is null)
      return null;

    var zipAssets = (release.Assets ?? []).Where(a => a.Name?.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) == true).ToList();
    if (zipAssets.Count != 1)
    {
      // Picking one of several zips would be a guess about which one is the plugin.
      Log.Warn($"Latest release {release.TagName} of plugin {entry.Id} has {zipAssets.Count} zip assets; expected exactly one.");
      return null;
    }

    var asset = zipAssets[0];
    var sha256 = PluginIdentity.NormalizeSha256(asset.Digest);
    if (sha256 is null)
    {
      Log.Warn($"Latest release {release.TagName} of plugin {entry.Id} has no SHA-256 digest for {asset.Name}; it cannot be verified.");
      return null;
    }

    if (!Uri.TryCreate(asset.BrowserDownloadUrl, UriKind.Absolute, out var packageUrl) || !IsAllowedPackageUrl(packageUrl))
    {
      Log.Warn($"Latest release {release.TagName} of plugin {entry.Id} has an unexpected download URL '{asset.BrowserDownloadUrl}'.");
      return null;
    }

    return new PluginRelease(entry.Id, PluginIdentity.NormalizeVersion(release.TagName), packageUrl, sha256);
  }

  public async Task<Stream> OpenPackageAsync(PluginRelease release, CancellationToken cancellationToken = default)
  {
    if (!IsAllowedPackageUrl(release.PackageUrl))
      throw new InvalidOperationException($"Refusing to download plugin package from '{release.PackageUrl}'.");

    var response = await _httpClient.GetAsync(release.PackageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    response.EnsureSuccessStatusCode();
    return await response.Content.ReadAsStreamAsync(cancellationToken);
  }

  /// <summary>
  /// Release downloads start at github.com and redirect to GitHub's asset CDN over HTTPS.
  /// </summary>
  static bool IsAllowedPackageUrl(Uri url) =>
    url.Scheme == Uri.UriSchemeHttps && string.Equals(url.Host, "github.com", StringComparison.OrdinalIgnoreCase);

  static bool TryParseRepository(string? url, out string owner, out string repo)
  {
    owner = repo = string.Empty;
    if (!Uri.TryCreate(url?.Trim().TrimEnd('/'), UriKind.Absolute, out var uri))
      return false;

    if (uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
      return false;

    var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length != 2)
      return false;

    owner = parts[0];
    repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
    return PluginIdentity.IsValidId(owner) && PluginIdentity.IsValidId(repo);
  }

  sealed record GitHubRelease([property: JsonPropertyName("tag_name")] string? TagName, [property: JsonPropertyName("assets")] List<GitHubAsset>? Assets);

  sealed record GitHubAsset(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl,
    [property: JsonPropertyName("digest")] string? Digest
  );
}
