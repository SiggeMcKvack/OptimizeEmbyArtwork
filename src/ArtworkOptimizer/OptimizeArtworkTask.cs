using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common;
using MediaBrowser.Model.Tasks;

namespace ArtworkOptimizer
{
    /// <summary>
    /// Real optimization run. Ships without a schedule: preview with the dry run on the settings page first, then add a
    /// trigger under Scheduled Tasks or run it manually.
    /// </summary>
    public class OptimizeArtworkTask : IScheduledTask
    {
        private readonly LibraryOptimizer _optimizer;

        public OptimizeArtworkTask(IApplicationHost host)
        {
            _optimizer = LibraryOptimizer.Create(host);
        }

        public string Name => "Optimize artwork";
        public string Key => "ArtworkOptimizerOptimize";
        public string Description => "Downscales oversized local artwork and recompresses it with mozjpeg/oxipng. Preview with the dry run in the plugin settings.";
        public string Category => "Library";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress) =>
            _optimizer.RunAsync(Plugin.Instance.Configuration, false, progress, cancellationToken);
    }
}
