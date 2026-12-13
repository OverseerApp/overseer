using log4net;
using Overseer.Server.Channels;
using Overseer.Server.Integration.Automation;
using Overseer.Server.Integration.Machines;
using Overseer.Server.Models;

namespace Overseer.Server.Machines;

/// <summary>
/// Watches a single running job for print failures using a plugin supplied analyzer.
///
/// The analyzer is created lazily on the first monitoring tick and disposed when monitoring stops,
/// so a plugin that fails to provide one only disables AI monitoring for this job rather than
/// preventing the job from being tracked.
/// </summary>
public class JobSentinel(
  Machine machine,
  MachineJob job,
  Func<CancellationToken, Task<IFailureDetectionAnalyzer?>> analyzerFactory,
  Settings.IConfigurationManager configurationManager,
  IJobFailureChannel jobFailureChannel
) : IDisposable
{
  private static readonly ILog log = LogManager.GetLogger(typeof(JobSentinel));
  private readonly CancellationTokenSource _cancellationTokenSource = new();
  private Task? _monitoringTask;
  private bool _disposed;

  public void StartMonitoring(CancellationToken externalCancellationToken)
  {
    ObjectDisposedException.ThrowIf(_disposed, this);

    if (_monitoringTask != null)
      return;

    _monitoringTask = MonitorJob(externalCancellationToken);
  }

  public async Task StopMonitoring()
  {
    if (_disposed)
      return;

    await _cancellationTokenSource.CancelAsync();
    if (_monitoringTask != null)
    {
      await _monitoringTask;
    }
  }

  public void Dispose()
  {
    Dispose(disposing: true);
    GC.SuppressFinalize(this);
  }

  protected virtual void Dispose(bool disposing)
  {
    if (_disposed)
      return;

    if (disposing)
    {
      _cancellationTokenSource.Cancel();
      _cancellationTokenSource.Dispose();
    }

    _disposed = true;
  }

  private async Task MonitorJob(CancellationToken stoppingToken)
  {
    const int initialBackoffSeconds = 30;
    const int maxConsecutiveFailures = 3;
    var consecutiveFailures = 0;

    using var linkedTokens = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _cancellationTokenSource.Token);
    var combinedToken = linkedTokens.Token;

    IFailureDetectionAnalyzer? analyzer = null;

    try
    {
      while (!combinedToken.IsCancellationRequested)
      {
        try
        {
          var settings = configurationManager.GetApplicationSettings();
          var captureInterval = TimeSpan.FromMilliseconds(1000.0 / settings.AiMonitoringFrameCaptureRate);
          await Task.Delay(captureInterval, combinedToken);

          analyzer ??= await analyzerFactory(combinedToken);
          if (analyzer is null)
          {
            // No analyzer plugin is available; nothing to do for this job until one is installed.
            log.Info($"No failure detection analyzer available for job {job.Id}; AI monitoring paused.");
            break;
          }

          await analyzer.StartAsync(machine.WebcamUrl!, combinedToken);

          var result = await analyzer.AnalyzeAsync(combinedToken);
          if (result is null || !result.IsFailureDetected)
            continue;

          var jobFailureResult = new JobFailureAnalysisResult(result) { JobId = job.Id };
          await jobFailureChannel.WriteAsync(jobFailureResult, combinedToken);

          if (settings.AiMonitoringFailureAction != AIMonitoringFailureAction.CancelJob)
          {
            // if the print job doesn't get cancelled monitoring will continue after a delay
            // but that might get annoying if their is a partial failure and the user wants to
            // continue the job.
            await analyzer.StopAsync(combinedToken);
            await Task.Delay(TimeSpan.FromMinutes(1), combinedToken);
            continue;
          }

          break;
        }
        catch (OperationCanceledException)
        {
          // Expected when cancellation is requested, just exit the loop
          log.Info($"Job monitoring for job {job.Id} was cancelled");
          break;
        }
        catch (Exception ex)
        {
          consecutiveFailures++;
          log.Error($"Error monitoring job {job.Id} (failure {consecutiveFailures}/{maxConsecutiveFailures})", ex);

          if (consecutiveFailures >= maxConsecutiveFailures)
          {
            throw new InvalidOperationException($"Job monitoring for job {job.Id} failed {maxConsecutiveFailures} consecutive times", ex);
          }

          // Backoff before retrying
          var backoffDelay = TimeSpan.FromSeconds(initialBackoffSeconds * consecutiveFailures);
          log.Info($"Backing off for {backoffDelay.TotalSeconds} seconds before retrying");

          await Task.Delay(backoffDelay, combinedToken);
        }
      }
    }
    finally
    {
      if (analyzer is not null)
      {
        try
        {
          await analyzer.StopAsync(CancellationToken.None);
          await analyzer.DisposeAsync();
        }
        catch (Exception ex)
        {
          log.Warn($"Error stopping analyzer for job {job.Id}: {ex.Message}");
        }
      }
    }
  }
}
