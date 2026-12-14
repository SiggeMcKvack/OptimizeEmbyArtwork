using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace ArtworkOptimizer
{
    public class OptimizeArtworkTask : IScheduledTask
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IFfmpegManager _ffmpegManager;
        private readonly IApplicationPaths _paths;
        private readonly ILogger _logger;

        public OptimizeArtworkTask(ILibraryManager libraryManager, IFfmpegManager ffmpegManager, IApplicationPaths paths, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _ffmpegManager = ffmpegManager;
            _paths = paths;
            _logger = logManager.GetLogger("ArtworkOptimizer");
        }

        public string Name => "Optimize artwork";
        public string Key => "ArtworkOptimizerOptimize";
        public string Description => "Downloads remote artwork, downscales oversized images and recompresses them with mozjpeg/oxipng.";
        public string Category => "Library";

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerDaily, TimeOfDayTicks = TimeSpan.FromHours(3).Ticks },
        };

        public async Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            var options = Plugin.Instance.Options;
            bool dryRun = options.DryRun;
            int quality = Math.Clamp(options.JpegQuality, 50, 100);
            double minSavings = Math.Clamp(options.MinSavingsPercent, 0, 90) / 100.0;

            string root = Path.Combine(_paths.CachePath, "artwork-optimizer");
            var optimizer = new ImageOptimizer(_ffmpegManager.FfmpegConfiguration.EncoderPath, Path.Combine(root, "bin"), Path.Combine(root, "work"));
            string statePath = Path.Combine(_paths.DataPath, "artwork-optimizer-processed.json");
            var processed = LoadState(statePath);

            var stats = new Stats();
            var ids = _libraryManager.GetItemIds(new InternalItemsQuery { IsVirtualItem = false });
            _logger.Info("Starting{0} over {1} items", dryRun ? " DRY RUN" : "", ids.Length);

            try
            {
                for (int i = 0; i < ids.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = _libraryManager.GetItemById(ids[i]);
                    if (item != null)
                    {
                        await ProcessItemAsync(item, optimizer, processed, dryRun, quality, minSavings, stats, cancellationToken);
                    }
                    progress.Report(100.0 * (i + 1) / ids.Length);
                }
            }
            finally
            {
                if (!dryRun) SaveState(statePath, processed);
                _logger.Info("{0}: {1} images {2}, {3} below threshold, {4} skipped, {5} downloaded, {6} failed. {7:N1} MB -> {8:N1} MB.",
                    dryRun ? "Dry run finished" : "Finished", stats.Optimized, dryRun ? "would be optimized" : "optimized",
                    stats.BelowThreshold, stats.Skipped, stats.Downloaded, stats.Failed, stats.BytesBefore / 1048576.0, stats.BytesAfter / 1048576.0);
            }
        }

        private async Task ProcessItemAsync(BaseItem item, ImageOptimizer optimizer, Dictionary<string, string> processed,
            bool dryRun, int quality, double minSavings, Stats stats, CancellationToken ct)
        {
            bool changed = false;
            var images = item.ImageInfos;
            var indexes = new Dictionary<MediaBrowser.Model.Entities.ImageType, int>();
            for (int n = 0; n < images.Length; n++)
            {
                var image = images[n];
                indexes.TryGetValue(image.Type, out int index);
                indexes[image.Type] = index + 1;

                try
                {
                    if (!image.IsLocalFile)
                    {
                        if (dryRun) { stats.Skipped++; continue; }
                        // Optimizing needs the file on disk; Emby would download it on first view anyway.
                        image = await _libraryManager.ConvertImageToLocal(item, image, index, ct);
                        stats.Downloaded++;
                        if (image == null || !image.IsLocalFile) { stats.Skipped++; continue; }
                    }

                    var file = new FileInfo(image.Path);
                    if (!file.Exists) { stats.Skipped++; continue; }
                    if (processed.TryGetValue(file.FullName, out var sig) && sig == Signature(file)) continue;

                    var header = ImageHeader.Read(file.FullName);
                    string temp = header.Kind == ImageKind.Unsupported ? null
                        : await optimizer.OptimizeAsync(file.FullName, header, image.Type, quality, ct);
                    if (temp == null) { stats.Skipped++; continue; }

                    try
                    {
                        long before = file.Length, after = new FileInfo(temp).Length;
                        if (after > before * (1 - minSavings))
                        {
                            stats.BelowThreshold++;
                            if (!dryRun) processed[file.FullName] = Signature(file);
                            continue;
                        }

                        var newHeader = ImageHeader.Read(temp);
                        stats.Optimized++;
                        stats.BytesBefore += before;
                        stats.BytesAfter += after;
                        _logger.Info("{0}{1} [{2}] {3}x{4} -> {5}x{6}, {7:N0} KB -> {8:N0} KB ({9:P0}): {10}",
                            dryRun ? "Would optimize " : "Optimized ", item.Name, image.Type, header.Width, header.Height,
                            newHeader.Width, newHeader.Height, before / 1024.0, after / 1024.0, 1 - (double)after / before, file.FullName);
                        if (dryRun) continue;

                        ReplaceFile(temp, file.FullName);
                        file.Refresh();
                        // New date and size change Emby's image cache tag so clients and the resize cache pick up the new file.
                        image.DateModified = file.LastWriteTimeUtc;
                        image.Width = newHeader.Width;
                        image.Height = newHeader.Height;
                        processed[file.FullName] = Signature(file);
                        changed = true;
                    }
                    finally
                    {
                        ImageOptimizer.TryDelete(temp);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    stats.Failed++;
                    _logger.ErrorException("Failed to optimize {0} image of {1}: {2}", ex, image.Type, item.Name, image.Path);
                }
            }

            if (changed) item.UpdateToRepository(ItemUpdateType.ImageUpdate);
        }

        /// <summary>Copies next to the target first so the final swap is an atomic rename on the same filesystem.</summary>
        private static void ReplaceFile(string source, string target)
        {
            string staging = target + ".artwork-optimizer.tmp";
            try
            {
                File.Copy(source, staging, true);
                File.Move(staging, target, true);
            }
            finally
            {
                ImageOptimizer.TryDelete(staging);
            }
        }

        private static string Signature(FileInfo f) => f.Length + ":" + f.LastWriteTimeUtc.Ticks;

        private Dictionary<string, string> LoadState(string path)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new Dictionary<string, string>();
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException)
            {
                _logger.ErrorException("Could not read {0}; all images will be re-checked", ex, path);
            }
            return new Dictionary<string, string>();
        }

        private static void SaveState(string path, Dictionary<string, string> state)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state));
            File.Move(tmp, path, true);
        }

        private sealed class Stats
        {
            public int Optimized, BelowThreshold, Skipped, Downloaded, Failed;
            public long BytesBefore, BytesAfter;
        }
    }
}
