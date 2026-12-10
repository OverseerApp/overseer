using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using log4net;
using Octokit;
using Overseer.Server.Plugins.Models;
using FileMode = System.IO.FileMode;

namespace Overseer.Server.Plugins;

public class PluginManager(
  IHttpClientFactory httpClientFactory,
  IGitHubClient gitHubClient,
  PluginRuntimeManager runtimeManager,
  PluginPathResolver paths
) : IPluginManager
{
  static readonly JsonSerializerOptions JsonSerializerOptions = new() { PropertyNameCaseInsensitive = true };

  static readonly ILog Log = LogManager.GetLogger(typeof(PluginManager));

  private static readonly string RegistryUrl = "https://raw.githubusercontent.com/OverseerApp/overseer.plugin-registry/refs/heads/main/plugins.json";

  private readonly HttpClient _httpClient = httpClientFactory.CreateClient();

  public async Task<IEnumerable<PluginRegistryItem>> GetRegistryItems()
  {
    string response;
    try
    {
      response = await _httpClient.GetStringAsync(RegistryUrl);
    }
    catch (Exception ex)
    {
      Log.Error($"Failed to fetch plugin registry from '{RegistryUrl}': {ex.Message}", ex);
      throw new Exception($"Failed to fetch plugin registry from '{RegistryUrl}'. See inner exception for details.", ex);
    }

    var items = JsonSerializer.Deserialize<IEnumerable<PluginRegistryItem>>(response, JsonSerializerOptions) ?? [];
    var itemsWithLatestVersion = new List<PluginRegistryItem>();
    var installed = GetInstalledPlugins().ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);

    foreach (var item in items)
    {
      try
      {
        var updateInfo = await GetPluginInfo(installed, item);
        if (updateInfo is null)
          continue;

        itemsWithLatestVersion.Add(updateInfo);
      }
      catch (Exception ex)
      {
        Log.Error($"Failed to fetch latest release for plugin {item.Name} from {item.GithubRepository}: {ex.Message}", ex);
        continue;
      }
    }

    return itemsWithLatestVersion;
  }

  private async Task<PluginRegistryItem?> GetPluginInfo(Dictionary<string, PluginRegistryItem> installed, PluginRegistryItem item)
  {
    var (owner, repoName) = PluginUtilities.ParseGitHubUrl(item.GithubRepository);
    var latest = await gitHubClient.Repository.Release.GetLatest(owner, repoName);

    if (latest.Assets.Count == 0)
    {
      Log.Warn($"No assets found for latest release of plugin {item.Name} from {item.GithubRepository}");
      return null;
    }

    var zipFiles = latest.Assets.Where(a => a.Name.EndsWith(".zip")).ToList();
    // there should only be a single zip file.
    if (zipFiles.Count == 0)
    {
      Log.Warn($"No zip asset found for latest release of plugin {item.Name} from {item.GithubRepository}");
      return null;
    }

    if (zipFiles.Count > 1)
    {
      Log.Warn($"Multiple zip assets found for latest release of plugin {item.Name} from {item.GithubRepository}. Using the first one.");
    }

    var zipFile = zipFiles[0];
    installed.TryGetValue(item.Name, out var installedItem);
    var installedVersion = installedItem?.Version;

    return item with
    {
      Version = latest.TagName,
      DownloadUrl = zipFile.BrowserDownloadUrl,
      IsInstalled = installedVersion != null,
      IsUpdateAvailable = installedVersion != null && installedVersion != latest.TagName,
      InstalledVersion = installedVersion,
      State = installedItem?.State,
      StatusMessage = installedItem?.StatusMessage,
    };
  }

  public async Task<bool> InstallPlugin(PluginRegistryItem item)
  {
    var pluginZipPath = Path.Combine(Path.GetTempPath(), $"{item.Name}-{item.Version}-{Guid.NewGuid()}.zip");

    try
    {
      var response = await _httpClient.GetAsync(item.DownloadUrl);
      response.EnsureSuccessStatusCode();

      await using (var fs = new FileStream(pluginZipPath, FileMode.Create, FileAccess.Write, FileShare.None))
      {
        await response.Content.CopyToAsync(fs);
      }

      // Verify before anything is written into the plugins directory. The checksum has to come from
      // the registry, never from the package itself, or it proves nothing.
      if (!string.IsNullOrWhiteSpace(item.Sha256) && !await MatchesChecksumAsync(pluginZipPath, item.Sha256))
      {
        Log.Error($"Refusing to install plugin {item.Name}: downloaded package checksum does not match the registry.");
        return false;
      }

      var installPath = Path.Combine(paths.Root, item.Name);

      // An update replaces a running plugin: unload first so nothing holds the files open.
      var existingManifest = PluginManifestReader.TryRead(installPath);
      if (existingManifest is not null && runtimeManager.Find(existingManifest.Id)?.State == PluginState.Running)
      {
        await runtimeManager.UnloadAsync(existingManifest.Id);
      }

      SafeExtract(pluginZipPath, item.Name, paths.Root);

      var manifest = PluginManifestReader.TryRead(installPath);
      if (manifest is null)
      {
        Log.Error($"Plugin {item.Name} was installed without a plugin.json manifest; removing it.");
        TryDelete(installPath);
        return false;
      }

      try
      {
        await runtimeManager.LoadDirectoryAsync(installPath);
      }
      catch (PluginLoadException ex)
      {
        // Files are in place and the UI will show why it did not load; rolling back a valid but
        // incompatible package would hide that reason.
        Log.Error($"Plugin {item.Name} installed but did not load: {ex.Message}");
        return false;
      }

      Log.Info($"Successfully installed plugin {item.Name} version {item.Version}");
      return true;
    }
    catch (Exception ex)
    {
      Log.Error($"Failed to install plugin {item.Name}: {ex.Message}", ex);
      return false;
    }
    finally
    {
      TryDeleteFile(pluginZipPath);
    }
  }

  public IEnumerable<PluginRegistryItem> GetInstalledPlugins()
  {
    return paths
      .PluginDirectories()
      .Select(PluginManifestReader.TryRead)
      .Where(manifest => manifest != null)
      .Cast<Integration.PluginManifest>()
      .Select(ToRegistryItem);
  }

  public async Task<bool> UninstallPlugin(string pluginName)
  {
    try
    {
      var installPath = Path.Combine(paths.Root, pluginName);
      if (!Directory.Exists(installPath))
      {
        Log.Warn($"Plugin {pluginName} not found for uninstallation.");
        return false;
      }

      var manifest = PluginManifestReader.TryRead(installPath);
      if (manifest is not null)
      {
        await runtimeManager.UnloadAsync(manifest.Id);
      }

      // With the plugin unloaded the directory can go immediately; there is no longer a
      // "fully removed on next startup" window.
      TryDelete(installPath);
      Log.Info($"Successfully uninstalled plugin {pluginName}");
      return true;
    }
    catch (Exception ex)
    {
      Log.Error($"Failed to uninstall plugin {pluginName}: {ex.Message}", ex);
      return false;
    }
  }

  public async Task<bool> RestartPlugin(string pluginId)
  {
    var runtime = runtimeManager.Find(pluginId);
    if (runtime is null)
      return false;

    var directory = paths.InstallDirectory(pluginId);
    await runtimeManager.UnloadAsync(pluginId);

    try
    {
      await runtimeManager.LoadDirectoryAsync(directory);
      return true;
    }
    catch (PluginLoadException ex)
    {
      Log.Error($"Failed to restart plugin {pluginId}: {ex.Message}");
      return false;
    }
  }

  PluginRegistryItem ToRegistryItem(Integration.PluginManifest manifest)
  {
    var runtime = runtimeManager.Find(manifest.Id);
    return new PluginRegistryItem(
      manifest.Id,
      manifest.Author ?? string.Empty,
      manifest.Description ?? string.Empty,
      manifest.GithubRepository ?? string.Empty,
      manifest.License ?? string.Empty,
      manifest.Version,
      null,
      true,
      manifest.Version,
      false,
      false,
      manifest.Sha256,
      $"{manifest.Contract.Min}{(string.IsNullOrWhiteSpace(manifest.Contract.Max) ? "" : $" - {manifest.Contract.Max}")}",
      runtime?.State ?? PluginState.NotLoaded,
      runtime?.StatusMessage
    );
  }

  static async Task<bool> MatchesChecksumAsync(string filePath, string expectedSha256)
  {
    await using var stream = File.OpenRead(filePath);
    var hash = await SHA256.HashDataAsync(stream);
    var actual = Convert.ToHexString(hash).ToLowerInvariant();
    return actual == expectedSha256.Trim().ToLowerInvariant();
  }

  static void TryDelete(string directory)
  {
    try
    {
      if (Directory.Exists(directory))
        Directory.Delete(directory, true);
    }
    catch (Exception ex)
    {
      Log.Warn($"Could not remove {directory}: {ex.Message}");
    }
  }

  static void TryDeleteFile(string file)
  {
    try
    {
      if (File.Exists(file))
        File.Delete(file);
    }
    catch (Exception ex)
    {
      Log.Warn($"Could not remove {file}: {ex.Message}");
    }
  }

  private static void SafeExtract(string zipPath, string directory, string pluginPath)
  {
    var extractPath = Path.Combine(pluginPath, directory);
    var tempExtractPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), directory);
    Directory.CreateDirectory(tempExtractPath);
    var destinationRoot =
      Path.GetFullPath(extractPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

    try
    {
      using var archive = ZipFile.OpenRead(zipPath);
      foreach (var entry in archive.Entries)
      {
        var entryPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(tempExtractPath, entryPath));

        if (!fullPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
        {
          throw new UnauthorizedAccessException($"Attempted to extract outside of directory: {entry.FullName}");
        }

        if (string.IsNullOrEmpty(entry.Name))
        {
          Directory.CreateDirectory(fullPath);
          continue;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        entry.ExtractToFile(fullPath, overwrite: true);
      }

      if (Directory.Exists(extractPath))
      {
        Directory.Delete(extractPath, true);
      }

      Directory.Move(tempExtractPath, extractPath);
    }
    catch (Exception ex)
    {
      Log.Error($"Failed to extract plugin zip file {zipPath}: {ex.Message}", ex);
      throw;
    }
    finally
    {
      TryDeleteFile(zipPath);

      if (Directory.Exists(tempExtractPath))
      {
        Directory.Delete(tempExtractPath, true);
      }
    }
  }
}
