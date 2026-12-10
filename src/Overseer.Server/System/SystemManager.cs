using log4net;
using Microsoft.Extensions.Hosting;
using Octokit;
using Overseer.Server.Models;

namespace Overseer.Server.System
{
  /// <summary>
  /// Update and restart handling for a containerised Overseer.
  ///
  /// The old install script managed a systemd service and could replace the app in place. Overseer now
  /// runs as a container image, so an update means pulling a new image and a restart means the
  /// container runtime starting a fresh process; the server no longer shells out to anything.
  /// </summary>
  public class SystemManager(IHostApplicationLifetime lifetime, IGitHubClient gitHubClient) : ISystemManager
  {
    static readonly ILog Log = LogManager.GetLogger(typeof(SystemManager));

    readonly IGitHubClient _gitHubClient = gitHubClient;

    public async Task<UpdateInfo> CheckForUpdates()
    {
      var currentVersion = ApplicationInfo.Instance.Version;
      var updateInfo = new UpdateInfo
      {
        CurrentVersion = currentVersion,
        UpdateAvailable = false,
        CanAutoUpdate = CanAutoUpdate(),
      };

      try
      {
        // Find the latest applicable release
        var latestRelease = await _gitHubClient.Repository.Release.GetLatest("OverseerApp", "overseer");
        if (latestRelease == null)
        {
          Log.Info("No applicable releases found");
          return updateInfo;
        }

        var latestVersion = NormalizeVersion(latestRelease.TagName);
        var currentVersionNormalized = NormalizeVersion(currentVersion);

        updateInfo.LatestVersion = latestRelease.TagName;
        updateInfo.ReleaseUrl = latestRelease.HtmlUrl;
        updateInfo.ReleaseNotes = latestRelease.Body;
        updateInfo.PublishedAt = latestRelease.PublishedAt?.UtcDateTime;
        updateInfo.IsPreRelease = latestRelease.Prerelease;

        // Find the download URL for the server package
        var serverAsset = latestRelease.Assets?.FirstOrDefault(a =>
          a.Name != null && a.Name.StartsWith("overseer_server_") && a.Name.EndsWith(".zip")
        );

        if (serverAsset != null)
        {
          updateInfo.DownloadUrl = serverAsset.BrowserDownloadUrl;
        }

        // Compare versions
        if (TryCompareVersions(latestVersion, currentVersionNormalized, out var comparison))
        {
          updateInfo.UpdateAvailable = comparison > 0;
        }
        else
        {
          // Fall back to string comparison for non-standard versions
          updateInfo.UpdateAvailable = !string.Equals(latestVersion, currentVersionNormalized, StringComparison.OrdinalIgnoreCase);
        }

        Log.Info(
          $"Update check complete. Current: {currentVersion}, Latest: {latestRelease.TagName}, Update Available: {updateInfo.UpdateAvailable}"
        );
      }
      catch (Exception ex)
      {
        Log.Error("Error checking for updates", ex);
      }

      return updateInfo;
    }

    public void InitiateUpdate(string version) =>
      throw new NotSupportedException(
        $"Overseer is updated by pulling a new container image: docker pull ghcr.io/overseerapp/overseer:{version} && docker restart <container>."
      );

    /// <summary>
    /// Stops the application so the container runtime starts a fresh process. Without a restart
    /// policy the container simply exits, which is what a stopped service used to mean.
    /// </summary>
    public void InitiateRestart()
    {
      Log.Info("Restart requested; stopping the application so the container runtime can start a new one.");
      lifetime.StopApplication();
    }

    /// <summary>
    /// The server cannot replace its own image from the inside, so the UI should point at the
    /// container image tag instead of offering an in-place update.
    /// </summary>
    public bool CanAutoUpdate() => false;

    private static string NormalizeVersion(string? version)
    {
      if (string.IsNullOrEmpty(version))
      {
        return "0.0.0";
      }

      // Remove 'v' prefix if present
      if (version.StartsWith("v", StringComparison.OrdinalIgnoreCase))
      {
        version = version[1..];
      }

      return version;
    }

    private static bool TryCompareVersions(string version1, string version2, out int result)
    {
      result = 0;

      // Try to parse as semantic version
      var v1Parts = version1.Split(['-'], 2);
      var v2Parts = version2.Split(['-'], 2);

      if (!Version.TryParse(v1Parts[0], out var v1) || !Version.TryParse(v2Parts[0], out var v2))
      {
        return false;
      }

      result = v1.CompareTo(v2);

      // If base versions are equal, check pre-release tags
      if (result == 0)
      {
        var hasPreRelease1 = v1Parts.Length > 1;
        var hasPreRelease2 = v2Parts.Length > 1;

        if (hasPreRelease1 && !hasPreRelease2)
        {
          // Pre-release is less than release
          result = -1;
        }
        else if (!hasPreRelease1 && hasPreRelease2)
        {
          // Release is greater than pre-release
          result = 1;
        }
        else if (hasPreRelease1 && hasPreRelease2)
        {
          // Compare pre-release strings
          result = string.Compare(v1Parts[1], v2Parts[1], StringComparison.OrdinalIgnoreCase);
        }
      }

      return true;
    }
  }
}
