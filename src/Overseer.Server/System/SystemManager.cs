using log4net;
using Octokit;
using Overseer.Server.Models;

namespace Overseer.Server.System
{
  /// <summary>
  /// Update reporting for a containerised Overseer.
  ///
  /// Overseer ships as a container image, so an update means pulling a new image and letting the
  /// container runtime recreate the container. The server cannot replace its own image from the
  /// inside, so this only reports what is available and the UI shows the command to run.
  /// </summary>
  public class SystemManager(IGitHubClient gitHubClient) : ISystemManager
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
      };

      try
      {
        // GetLatest returns the newest published stable release; GitHub itself excludes drafts and
        // pre-releases, so a pre-release build will legitimately be told a stable exists.
        var latestRelease = await _gitHubClient.Repository.Release.GetLatest("OverseerApp", "overseer");
        if (latestRelease == null)
        {
          Log.Info("No applicable releases found");
          return updateInfo;
        }

        updateInfo.LatestVersion = latestRelease.TagName;
        updateInfo.ReleaseUrl = latestRelease.HtmlUrl;
        updateInfo.ReleaseNotes = latestRelease.Body;
        updateInfo.PublishedAt = latestRelease.PublishedAt?.UtcDateTime;

        // Only claim an update when the versions are comparable and the release is genuinely newer.
        // A mismatch we cannot parse (a locally built image, an unusual tag) must never suggest a
        // downgrade, so it leaves UpdateAvailable alone.
        if (TryCompareVersions(NormalizeVersion(latestRelease.TagName), NormalizeVersion(currentVersion), out var comparison))
        {
          updateInfo.UpdateAvailable = comparison > 0;
        }

        Log.Info(
          $"Update check complete. Current: {currentVersion}, Latest: {latestRelease.TagName}, Update Available: {updateInfo.UpdateAvailable}"
        );
      }
      catch (Exception ex)
      {
        // Rate limits and network trouble are expected here; surface it so the UI can say "couldn't
        // check" instead of implying the user is up to date.
        Log.Error("Error checking for updates", ex);
        updateInfo.CheckFailed = true;
      }

      return updateInfo;
    }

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
