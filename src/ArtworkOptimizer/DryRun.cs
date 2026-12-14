using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;

namespace ArtworkOptimizer
{
    /// <summary>Runs one dry run at a time in the background and keeps its last result for the settings page.</summary>
    public sealed class DryRunner
    {
        private readonly Func<LibraryOptimizer> _createOptimizer;
        private readonly ILogger _logger;
        private readonly object _lock = new object();
        private CancellationTokenSource _cancel;
        private bool _running, _cancelled;
        private double _progress;
        private RunResult _result;
        private DateTime? _finishedAt;
        private string _error;

        public DryRunner(Func<LibraryOptimizer> createOptimizer, ILogger logger)
        {
            _createOptimizer = createOptimizer;
            _logger = logger;
        }

        /// <summary>Starts a dry run with <paramref name="config"/> unless one is already running.</summary>
        public void TryStart(PluginConfiguration config)
        {
            CancellationTokenSource cancel;
            lock (_lock)
            {
                if (_running) return;
                _running = true;
                _cancelled = false;
                _progress = 0;
                _error = null;
                _result = null; // don't show the previous run's results under the new run's status
                _cancel = cancel = new CancellationTokenSource();
            }

            _ = Task.Run(async () =>
            {
                RunResult result = null;
                string error = null;
                bool cancelled = false;
                try
                {
                    // Progress callbacks arrive later on the thread pool: ignore any that belong to an earlier run.
                    var progress = new Progress<double>(p => { lock (_lock) if (_cancel == cancel) _progress = p; });
                    result = await _createOptimizer().RunAsync(config, true, progress, cancel.Token);
                }
                catch (Exception) when (cancel.IsCancellationRequested)
                {
                    cancelled = true; // also when a tool fails because it was killed by the cancel
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    _logger.ErrorException("Dry run failed", ex);
                }
                finally
                {
                    lock (_lock)
                    {
                        _result = result;
                        _error = error;
                        _cancelled = cancelled;
                        _finishedAt = DateTime.UtcNow;
                        _running = false;
                        _cancel = null;
                    }
                    cancel.Dispose();
                }
            });
        }

        public void Cancel()
        {
            lock (_lock) _cancel?.Cancel();
        }

        public DryRunStatus GetStatus()
        {
            lock (_lock)
            {
                return new DryRunStatus
                {
                    IsRunning = _running,
                    Progress = _progress,
                    Cancelled = _cancelled,
                    Error = _error,
                    FinishedAt = _running ? null : _finishedAt,
                    Result = _result,
                };
            }
        }
    }

    public class DryRunStatus
    {
        public bool IsRunning { get; set; }
        public double Progress { get; set; }
        public bool Cancelled { get; set; }
        public string Error { get; set; }
        public DateTime? FinishedAt { get; set; }
        public RunResult Result { get; set; }
    }

    [Route("/ArtworkOptimizer/DryRun", "GET", Summary = "Status and last result of the artwork optimizer dry run")]
    [Authenticated(Roles = "Admin")]
    public class GetDryRunStatus : IReturn<DryRunStatus>
    {
    }

    /// <summary>The body is the (possibly unsaved) configuration to preview.</summary>
    [Route("/ArtworkOptimizer/DryRun", "POST", Summary = "Starts an artwork optimizer dry run with the posted settings")]
    [Authenticated(Roles = "Admin")]
    public class StartDryRun : PluginConfiguration, IReturnVoid
    {
    }

    [Route("/ArtworkOptimizer/DryRun/Cancel", "POST", Summary = "Cancels the running artwork optimizer dry run")]
    [Authenticated(Roles = "Admin")]
    public class CancelDryRun : IReturnVoid
    {
    }

    public class DryRunService : IService
    {
        public object Get(GetDryRunStatus request) => Plugin.Instance.DryRun.GetStatus();

        public void Post(StartDryRun request) => Plugin.Instance.DryRun.TryStart(request);

        public void Post(CancelDryRun request) => Plugin.Instance.DryRun.Cancel();
    }
}
