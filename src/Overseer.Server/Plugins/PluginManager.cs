using System.IO.Compression;
using System.Security.Cryptography;
using log4net;
using Overseer.Server.Channels;
using Overseer.Server.Integration;
using Overseer.Server.Machines;
using Overseer.Server.Plugins.Models;
using Overseer.Server.Plugins.Sources;

namespace Overseer.Server.Plugins;

/// <summary>
/// Installs, updates, uninstalls and restarts plugins while the server is running. Each change is
/// applied immediately: the plugin is loaded or unloaded and monitoring of its machines is refreshed,
/// so no server restart is needed.
/// </summary>
public class PluginManager(
  IPluginSource source,
  PluginRuntimeManager runtimeManager,
  PluginPathResolver paths,
  MachineProviderManager providerManager,
  IMachineManager machineManager,
  IRestartMonitoringChannel restartMonitoringChannel
) : IPluginManager
{
  static readonly ILog Log = LogManager.GetLogger(typeof(PluginManager));

  // PluginManager is transient, so lifecycle mutations need a process-wide gate.
  static readonly SemaphoreSlim MutationGate = new(1, 1);

  // Only a guard against filling the disk; the checksum is what proves the package is genuine. Print
  // Guard alone ships ~265 MB (532 MB expanded) of native ML runtimes, so the limits leave ample room.
  public const long MaxPackageBytes = 1024L * 1024 * 1024;
  public const long MaxExtractedBytes = 4L * 1024 * 1024 * 1024;
  public const int MaxPackageEntries = 10_000;

  public async Task<IEnumerable<PluginRegistryItem>> GetRegistryItems()
  {
    var entries = await source.GetRegistryAsync();
    var installed = GetInstalledPlugins().ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
    var items = new List<PluginRegistryItem>();

    foreach (var entry in entries)
    {
      PluginRelease? release = null;
      try
      {
        release = await source.GetLatestReleaseAsync(entry);
      }
      catch (Exception ex)
      {
        Log.Error($"Failed to fetch latest release for plugin {entry.Id}: {ex.Message}", ex);
      }

      installed.Remove(entry.Id, out var installedItem);
      if (release is null && installedItem is null)
        continue;

      items.Add(
        new PluginRegistryItem(
          entry.Id,
          entry.Name,
          entry.Author ?? string.Empty,
          entry.Description ?? string.Empty,
          entry.GithubRepository ?? string.Empty,
          entry.License ?? string.Empty,
          release?.Version,
          installedItem is not null,
          installedItem?.InstalledVersion,
          installedItem is not null && release is not null && !PluginIdentity.SameVersion(installedItem.InstalledVersion, release.Version),
          release is not null,
          release?.Sha256,
          installedItem?.Contract ?? entry.Contract,
          installedItem?.State,
          installedItem?.StatusMessage
        )
      );
    }

    // Plugins the source no longer offers (or never did) must still be visible so they can be removed.
    items.AddRange(installed.Values);
    return items;
  }

  public IEnumerable<PluginRegistryItem> GetInstalledPlugins()
  {
    return paths
      .PluginDirectories()
      .Select(PluginManifestReader.TryRead)
      .Where(manifest => manifest is not null && !string.IsNullOrWhiteSpace(manifest.Id))
      .Cast<PluginManifest>()
      .DistinctBy(manifest => manifest.Id, StringComparer.OrdinalIgnoreCase)
      .Select(ToRegistryItem);
  }

  public async Task<bool> InstallPlugin(string pluginId)
  {
    await MutationGate.WaitAsync();
    try
    {
      return await InstallPluginCore(pluginId);
    }
    finally
    {
      MutationGate.Release();
    }
  }

  async Task<bool> InstallPluginCore(string pluginId)
  {
    if (!PluginIdentity.IsValidId(pluginId))
    {
      Log.Warn($"Refusing to install plugin with invalid id '{pluginId}'.");
      return false;
    }

    var staging = Path.Combine(paths.StagingRoot, Guid.NewGuid().ToString("N"));
    var packagePath = staging + ".zip";
    var extractPath = Path.Combine(staging, "package");
    IReadOnlyCollection<string>? previousMachineTypes = null;

    try
    {
      var entry = (await source.GetRegistryAsync()).FirstOrDefault(e => string.Equals(e.Id, pluginId, StringComparison.OrdinalIgnoreCase));
      if (entry is null)
      {
        Log.Warn($"Plugin {pluginId} is not in the plugin registry.");
        return false;
      }

      var release = await source.GetLatestReleaseAsync(entry);
      if (release is null)
      {
        Log.Warn($"Plugin {pluginId} has no installable release.");
        return false;
      }

      Directory.CreateDirectory(paths.StagingRoot);

      // Verify before anything is extracted. The checksum comes from the source, never from the package.
      var actualSha256 = await DownloadAsync(release, packagePath);
      if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actualSha256), Convert.FromHexString(release.Sha256)))
      {
        Log.Error($"Refusing to install plugin {pluginId} {release.Version}: package checksum {actualSha256} does not match {release.Sha256}.");
        return false;
      }

      SafeExtract(packagePath, extractPath);

      var manifest = PluginManifestReader.TryRead(extractPath);
      if (manifest is null)
      {
        Log.Error($"Refusing to install plugin {pluginId}: the package has no readable plugin.json manifest.");
        return false;
      }

      // A package for one plugin must not be able to replace another.
      if (!string.Equals(manifest.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
      {
        Log.Error($"Refusing to install plugin {pluginId}: the package manifest declares id '{manifest.Id}'.");
        return false;
      }

      if (!PluginIdentity.SameVersion(manifest.Version, release.Version))
        Log.Warn($"Plugin {pluginId} release {release.Version} contains manifest version {manifest.Version}.");

      // An update replaces a running plugin: unload first so nothing holds the files open.
      previousMachineTypes = MachineTypesOf(entry.Id);
      await runtimeManager.UnloadAsync(entry.Id);
      var installPath = await ReplaceInstallationAsync(entry.Id, extractPath, Path.Combine(staging, "previous"));

      try
      {
        await runtimeManager.LoadDirectoryAsync(installPath);
      }
      catch (PluginLoadException ex)
      {
        // Files are in place and the UI will show why it did not load; rolling back a valid but
        // incompatible package would hide that reason.
        Log.Error($"Plugin {pluginId} installed but did not load: {ex.Message}");
        return false;
      }

      Log.Info($"Successfully installed plugin {pluginId} version {release.Version}");
      return true;
    }
    catch (Exception ex)
    {
      Log.Error($"Failed to install plugin {pluginId}: {ex.Message}", ex);
      return false;
    }
    finally
    {
      TryDeleteFile(packagePath);
      TryDelete(staging);

      // Whether the update succeeded, failed to load, or was rolled back, the old runtime is gone.
      if (previousMachineTypes is not null)
        await RefreshMonitoringAsync(pluginId, previousMachineTypes);
    }
  }

  public async Task<bool> UninstallPlugin(string pluginId)
  {
    await MutationGate.WaitAsync();
    try
    {
      return await UninstallPluginCore(pluginId);
    }
    finally
    {
      MutationGate.Release();
    }
  }

  async Task<bool> UninstallPluginCore(string pluginId)
  {
    // Directories are found by manifest id, never built from the id, so any installed id can be removed.
    if (string.IsNullOrWhiteSpace(pluginId))
      return false;

    try
    {
      var directories = FindInstallDirectories(pluginId).ToList();
      if (directories.Count == 0)
      {
        Log.Warn($"Plugin {pluginId} not found for uninstallation.");
        return false;
      }

      var machineTypes = MachineTypesOf(pluginId);
      var affectedMachines = GetMachinesUsingPlugin(pluginId);
      await runtimeManager.UnloadAsync(pluginId);
      foreach (var directory in directories)
        TryDelete(directory);

      // A machine whose plugin is gone can no longer be monitored, configured or even displayed. Deleted
      // as one batch so the removal queues a single monitoring restart rather than one per machine.
      //
      // The provider cache is dropped here, before anything is dispatched, and the deletion below owns the
      // single restart signal. RestartMonitoringService processes every queued signal without coalescing,
      // so dispatching from both this step and the deletion would stop and start every remaining printer
      // twice.
      var deletingMachines = affectedMachines.Count > 0;
      await RefreshMonitoringAsync(pluginId, machineTypes, dispatchRestart: !deletingMachines);

      if (deletingMachines)
      {
        await machineManager.DeleteMachines([.. affectedMachines.Select(m => m.Id)]);
        foreach (var machine in affectedMachines)
          Log.Info($"Removed machine {machine.Name} ({machine.MachineType}) with plugin {pluginId}");
      }

      Log.Info($"Successfully uninstalled plugin {pluginId}");
      return true;
    }
    catch (Exception ex)
    {
      Log.Error($"Failed to uninstall plugin {pluginId}: {ex.Message}", ex);
      return false;
    }
  }

  public async Task<bool> RestartPlugin(string pluginId)
  {
    await MutationGate.WaitAsync();
    try
    {
      return await RestartPluginCore(pluginId);
    }
    finally
    {
      MutationGate.Release();
    }
  }

  async Task<bool> RestartPluginCore(string pluginId)
  {
    if (string.IsNullOrWhiteSpace(pluginId) || runtimeManager.Find(pluginId) is null)
      return false;

    var directory = FindInstallDirectories(pluginId).FirstOrDefault();
    if (directory is null)
      return false;

    var machineTypes = MachineTypesOf(pluginId);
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
    finally
    {
      await RefreshMonitoringAsync(pluginId, machineTypes);
    }
  }

  /// <summary>
  /// Machines served by a plugin hold providers bound to its runtime. After the runtime changes those
  /// providers are dropped and monitoring restarts, which recreates them from the current plugin (or
  /// leaves the machines idle when the plugin is gone).
  /// </summary>
  /// <param name="dispatchRestart">
  /// Pass <see langword="false"/> when the caller queues the restart itself, so the same stop/start cycle
  /// is not queued twice.
  /// </param>
  async Task RefreshMonitoringAsync(string pluginId, IReadOnlyCollection<string> previousMachineTypes, bool dispatchRestart = true)
  {
    try
    {
      providerManager.RemoveProviders(previousMachineTypes.Concat(MachineTypesOf(pluginId)));
      if (dispatchRestart)
        await restartMonitoringChannel.Dispatch();
    }
    catch (Exception ex)
    {
      Log.Error($"Failed to refresh monitoring after changing plugin {pluginId}: {ex.Message}", ex);
    }
  }

  /// <summary>
  /// Machines that depend on the plugin and are removed with it. A machine type that another running
  /// plugin also provides keeps its machines, since they continue to work.
  /// </summary>
  public IReadOnlyList<PluginMachine> GetMachinesUsingPlugin(string pluginId)
  {
    if (string.IsNullOrWhiteSpace(pluginId))
      return [];

    var types = new HashSet<string>(MachineTypesOf(pluginId), StringComparer.OrdinalIgnoreCase);
    types.RemoveWhere(type =>
      runtimeManager.FindByMachineType(type) is { } provider && !string.Equals(provider.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase)
    );

    if (types.Count == 0)
      return [];

    return
    [
      .. machineManager
        .GetMachines()
        .Where(m => m.MachineType is not null && types.Contains(m.MachineType))
        .Select(m => new PluginMachine(m.Id, m.Name ?? string.Empty, m.MachineType!)),
    ];
  }

  IReadOnlyCollection<string> MachineTypesOf(string pluginId) => runtimeManager.KnownMachineTypes(pluginId);

  /// <summary>
  /// Moves the extracted package into <c>Plugins/&lt;id&gt;</c>. Existing copies are moved aside rather than
  /// deleted, so if anything fails (typically a file still locked by the old plugin) they are put
  /// back and reloaded instead of the update turning into an uninstall.
  /// </summary>
  async Task<string> ReplaceInstallationAsync(string pluginId, string extractPath, string backupRoot)
  {
    var installPath = paths.InstallDirectory(pluginId);
    var existing = FindInstallDirectories(pluginId).ToList();
    var movedAside = new List<(string Original, string Backup)>();

    try
    {
      Directory.CreateDirectory(backupRoot);
      foreach (var directory in existing)
      {
        var backup = Path.Combine(backupRoot, movedAside.Count.ToString());
        Directory.Move(directory, backup);
        movedAside.Add((directory, backup));
      }

      if (Directory.Exists(installPath))
        throw new IOException($"{installPath} exists and does not belong to plugin {pluginId}.");

      Directory.Move(extractPath, installPath);
      return installPath;
    }
    catch
    {
      foreach (var (original, backup) in movedAside)
      {
        try
        {
          if (!Directory.Exists(original))
            Directory.Move(backup, original);
        }
        catch (Exception ex)
        {
          Log.Error($"Could not restore {original} after a failed update of plugin {pluginId}: {ex.Message}");
        }
      }

      if (existing.Count > 0 && Directory.Exists(existing[0]))
      {
        try
        {
          await runtimeManager.LoadDirectoryAsync(existing[0]);
        }
        catch (Exception ex)
        {
          Log.Error($"Could not reload plugin {pluginId} after a failed update: {ex.Message}");
        }
      }

      throw;
    }
  }

  /// <summary>
  /// Directories holding the plugin, matched by manifest id. Older installs used the display name as
  /// the directory, so the canonical id directory is not the only candidate.
  /// </summary>
  IEnumerable<string> FindInstallDirectories(string pluginId) =>
    paths.PluginDirectories().Where(d => string.Equals(PluginManifestReader.TryRead(d)?.Id, pluginId, StringComparison.OrdinalIgnoreCase));

  PluginRegistryItem ToRegistryItem(PluginManifest manifest)
  {
    var runtime = runtimeManager.Find(manifest.Id);
    return new PluginRegistryItem(
      manifest.Id,
      string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Id : manifest.Name,
      manifest.Author ?? string.Empty,
      manifest.Description ?? string.Empty,
      manifest.GithubRepository ?? string.Empty,
      manifest.License ?? string.Empty,
      manifest.Version,
      true,
      manifest.Version,
      false,
      false,
      null,
      $"{manifest.Contract.Min}{(string.IsNullOrWhiteSpace(manifest.Contract.Max) ? "" : $" - {manifest.Contract.Max}")}",
      runtime?.State ?? PluginState.NotLoaded,
      runtime?.StatusMessage
    );
  }

  /// <summary>
  /// Downloads the package to <paramref name="destination"/>, enforcing the size limit, and returns its SHA-256.
  /// </summary>
  async Task<string> DownloadAsync(PluginRelease release, string destination)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    await using var input = await source.OpenPackageAsync(release);
    await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);

    var buffer = new byte[81920];
    long total = 0;
    int read;
    while ((read = await input.ReadAsync(buffer)) > 0)
    {
      total += read;
      if (total > MaxPackageBytes)
        throw new InvalidDataException($"Plugin package exceeds the {MaxPackageBytes / (1024 * 1024)} MB limit.");

      hash.AppendData(buffer, 0, read);
      await output.WriteAsync(buffer.AsMemory(0, read));
    }

    return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
  }

  /// <summary>
  /// Extracts a package, rejecting entries that escape the destination and packages that would
  /// expand beyond the size or entry limits.
  /// </summary>
  internal static void SafeExtract(string zipPath, string destination)
  {
    var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
    Directory.CreateDirectory(root);

    using var archive = ZipFile.OpenRead(zipPath);
    if (archive.Entries.Count > MaxPackageEntries)
      throw new InvalidDataException($"Plugin package has more than {MaxPackageEntries} entries.");

    if (archive.Entries.Sum(e => e.Length) > MaxExtractedBytes)
      throw new InvalidDataException($"Plugin package expands beyond {MaxExtractedBytes / (1024 * 1024)} MB.");

    foreach (var entry in archive.Entries)
    {
      var entryPath = entry.FullName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
      var fullPath = Path.GetFullPath(Path.Combine(root, entryPath));

      if (!fullPath.StartsWith(root, PluginManifestReader.PathComparison))
        throw new UnauthorizedAccessException($"Plugin package entry escapes the install directory: {entry.FullName}");

      if (string.IsNullOrEmpty(entry.Name))
      {
        Directory.CreateDirectory(fullPath);
        continue;
      }

      Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
      entry.ExtractToFile(fullPath, overwrite: true);
    }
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
}
