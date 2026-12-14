using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Logging;

namespace ArtworkOptimizer
{
    /// <summary>Runs one optimization pass over the library; used by the scheduled task and the settings page dry run.</summary>
    public class LibraryOptimizer
    {
        private readonly ILibraryManager _libraryManager;
        private readonly ILibraryMonitor _libraryMonitor;
        private readonly IFfmpegManager _ffmpegManager;
        private readonly IApplicationPaths _paths;
        private readonly ILogger _logger;

        /// <summary>Saving state regularly means a crash doesn't make the next run re-encode already optimized JPEGs.</summary>
        private const int SaveStateEvery = 25;

        /// <summary>State prefix for a PNG that was only downscaled (compression off): done only while compression stays off.</summary>
        private const string ScaledOnly = "scaled:";

        public static LibraryOptimizer Create(IApplicationHost host) => new LibraryOptimizer(host.Resolve<ILibraryManager>(),
            host.Resolve<ILibraryMonitor>(), host.Resolve<IFfmpegManager>(), host.Resolve<IApplicationPaths>(), host.Resolve<ILogManager>());

        public LibraryOptimizer(ILibraryManager libraryManager, ILibraryMonitor libraryMonitor, IFfmpegManager ffmpegManager,
            IApplicationPaths paths, ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _libraryMonitor = libraryMonitor;
            _ffmpegManager = ffmpegManager;
            _paths = paths;
            _logger = logManager.GetLogger("ArtworkOptimizer");
        }

        /// <summary>
        /// Optimizes all local artwork with <paramref name="options"/>. A dry run only re-encodes to temp files and
        /// reports; it changes no files, database entries or state.
        /// </summary>
        public async Task<RunResult> RunAsync(PluginConfiguration options, bool dryRun, IProgress<double> progress, CancellationToken cancellationToken)
        {
            options.MaxWidth ??= new MaxWidths(); // e.g. a posted or hand-edited config without it
            var run = new Run
            {
                DryRun = dryRun,
                MinSavings = Math.Clamp(options.MinSavingsPercent, 0, 90) / 100.0,
                Options = options,
            };

            string root = Path.Combine(_paths.CachePath, "artwork-optimizer");
            run.Optimizer = await ImageOptimizer.CreateAsync(_ffmpegManager.FfmpegConfiguration.EncoderPath,
                Path.Combine(root, "bin"), Path.Combine(root, "work"), cancellationToken);
            run.StatePath = Path.Combine(_paths.DataPath, "artwork-optimizer-processed.json");
            run.Processed = LoadState(run.StatePath);

            var ids = _libraryManager.GetItemIds(new InternalItemsQuery { IsVirtualItem = false });
            _logger.Info("Starting{0} over {1} items", run.DryRun ? " DRY RUN" : "", ids.Length);

            int completed = 0;
            // The tools run single-threaded per image (oxipng mostly), so one item per core keeps the CPU busy.
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = cancellationToken };
            try
            {
                await Parallel.ForEachAsync(ids, parallel, async (id, ct) =>
                {
                    try
                    {
                        var item = _libraryManager.GetItemById(id);
                        if (item != null) await ProcessItemAsync(item, run, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        run.Count(r => r.Failed++);
                        _logger.ErrorException("Failed to process item {0}", ex, id);
                    }
                    progress.Report(100.0 * Interlocked.Increment(ref completed) / ids.Length);
                });
            }
            finally
            {
                var totals = run.Result;
                _logger.Info("{0}: {1} images {2} ({3:N1} MB -> {4:N1} MB), {5} below threshold, {6} already done, {7} skipped, {8} remote (not downloaded yet), {9} failed.",
                    run.DryRun ? "Dry run finished" : "Finished", totals.Optimized, run.DryRun ? "would be optimized" : "optimized",
                    totals.BytesBefore / 1048576.0, totals.BytesAfter / 1048576.0, totals.BelowThreshold, totals.AlreadyDone, totals.Skipped, totals.Remote, totals.Failed);
                if (!run.DryRun) SaveState(run);
            }
            return run.Result;
        }

        private async Task ProcessItemAsync(BaseItem item, Run run, CancellationToken ct)
        {
            bool changed = false;
            try
            {
                foreach (var image in item.ImageInfos)
                {
                    // Items run in parallel and may share a file: only one may work on a given file at a time.
                    var gate = run.FileGate(image.Path);
                    await gate.WaitAsync(ct);
                    try
                    {
                        changed |= await ProcessImageAsync(item, image, run, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        run.Count(r => r.Failed++);
                        _logger.ErrorException("Failed to optimize {0} image of {1}: {2}", ex, image.Type, item.Name, image.Path);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
            }
            finally
            {
                // Also on cancel/failure: a replaced file must never be left with stale DB info.
                if (changed) SaveItem(item, run);
            }
        }

        private void SaveItem(BaseItem item, Run run)
        {
            try
            {
                item.UpdateToRepository(ItemUpdateType.ImageUpdate);
            }
            catch (Exception ex)
            {
                run.Count(r => r.Failed++);
                _logger.ErrorException("Failed to save image info of {0}", ex, item.Name);
            }
        }

        /// <summary>Optimizes one image. Returns true when the item's image info was modified and must be saved.</summary>
        private async Task<bool> ProcessImageAsync(BaseItem item, ItemImageInfo image, Run run, CancellationToken ct)
        {
            if (!image.IsLocalFile) { run.Count(r => r.Remote++); return false; }

            var file = new FileInfo(image.Path);
            // Replacing a symlink would turn it into a regular file and leave the shared target untouched.
            if (!file.Exists || file.LinkTarget != null) { run.Count(r => r.Skipped++); return false; }
            string signature = Signature(file);
            // A dry run changes nothing, so a file shared by several items would be evaluated (and counted) repeatedly.
            if (run.DryRun && !run.DryRunSeen.TryAdd(file.FullName, 0)) { run.Count(r => r.AlreadyDone++); return false; }

            // Reading the header of every file (also done ones) costs a small read per image and run; it's what lets
            // a lowered size limit reach files that were optimized before.
            var header = ImageHeader.Read(file.FullName);
            var (category, maxWidth) = run.Options.MaxWidth.For(image.Type, header.Width, header.Height);
            bool oversized = ImageOptimizer.Scale(header.Width, maxWidth) < 1.0;

            // Done files are only re-processed when they exceed the current (possibly lowered) size limits,
            // so already optimized JPEGs aren't re-encoded again.
            if (!oversized && run.Processed.TryGetValue(file.FullName, out var done)
                && (done == signature || (done == ScaledOnly + signature && !run.Options.CompressPng)))
            {
                run.Count(r => r.AlreadyDone++);
                // Another item may share this file and still carry the pre-optimization date/size.
                if (run.DryRun || image.DateModified.UtcDateTime == file.LastWriteTimeUtc) return false;
                SetImageInfo(image, file, header);
                return true;
            }

            string temp = await run.Optimizer.OptimizeAsync(file.FullName, header, maxWidth, run.Options, ct);
            if (temp == null) { run.Count(r => r.Skipped++); return false; }

            try
            {
                long before = file.Length, after = new FileInfo(temp).Length;
                // A downscale is always applied: the size limit is the user's choice, and skipping it would make
                // the still-oversized file be re-encoded on every run.
                if (!oversized && after > before * (1 - run.MinSavings))
                {
                    run.Count(r => r.BelowThreshold++);
                    run.Processed[file.FullName] = signature; // not saved in a dry run
                    return false;
                }

                var newHeader = ImageHeader.Read(temp);
                // "Downscaled" also explains a negative saving: a forced downscale can grow an already compressed file.
                string verb = oversized ? (run.DryRun ? "Would downscale" : "Downscaled") : (run.DryRun ? "Would optimize" : "Optimized");
                if (!run.DryRun)
                {
                    file.Refresh();
                    if (!file.Exists || Signature(file) != signature)
                    {
                        // Emby (or the user) replaced the image while we worked on it: keep theirs, retry next run.
                        run.Count(r => r.Skipped++);
                        return false;
                    }
                    ReplaceFile(temp, file.FullName);
                    file.Refresh();
                    SetImageInfo(image, file, newHeader);
                    // A PNG that was only downscaled is marked as such: turning compression on later must still reach it.
                    bool scaledOnly = header.Kind == ImageKind.Png && !run.Options.CompressPng;
                    run.Processed[file.FullName] = (scaledOnly ? ScaledOnly : "") + Signature(file);
                    if (Interlocked.Increment(ref run.ReplacedSinceSave) % SaveStateEvery == 0) SaveState(run);
                }

                run.Count(r =>
                {
                    r.Optimized++;
                    r.BytesBefore += before;
                    r.BytesAfter += after;
                    r.AddToCategory(category, before, after);
                });
                _logger.Info("{0} {1} [{2}] {3}x{4} -> {5}x{6}, {7:N0} KB -> {8:N0} KB ({9:P0}): {10}",
                    verb, item.Name, image.Type, header.Width, header.Height, newHeader.Width, newHeader.Height,
                    before / 1024.0, after / 1024.0, 1 - (double)after / before, file.FullName);
                return !run.DryRun;
            }
            finally
            {
                ImageOptimizer.TryDelete(temp);
            }
        }

        /// <summary>A new DateModified changes Emby's image cache tag, so clients and the resize cache pick up the new file.</summary>
        private static void SetImageInfo(ItemImageInfo image, FileInfo file, ImageHeader header)
        {
            image.DateModified = file.LastWriteTimeUtc;
            if (header.Width > 0 && header.Height > 0)
            {
                image.Width = header.Width;
                image.Height = header.Height;
            }
        }

        /// <summary>
        /// Copies next to the target first so the final swap is an atomic rename on the same filesystem. The library
        /// monitor is told, so rewriting artwork inside media folders doesn't trigger a library refresh.
        /// </summary>
        private void ReplaceFile(string source, string target)
        {
            string staging = target + ".artwork-optimizer.tmp";
            _libraryMonitor.ReportFileSystemChangeBeginning(target);
            _libraryMonitor.ReportFileSystemChangeBeginning(staging);
            try
            {
                File.Copy(source, staging, true);
                File.SetUnixFileMode(staging, File.GetUnixFileMode(target));
                File.Move(staging, target, true);
            }
            finally
            {
                ImageOptimizer.TryDelete(staging);
                _libraryMonitor.ReportFileSystemChangeComplete(staging, false);
                _libraryMonitor.ReportFileSystemChangeComplete(target, false);
            }
        }

        private static string Signature(FileInfo f) => f.Length + ":" + f.LastWriteTimeUtc.Ticks;

        private ConcurrentDictionary<string, string> LoadState(string path)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<ConcurrentDictionary<string, string>>(File.ReadAllText(path)) ?? new ConcurrentDictionary<string, string>();
            }
            catch (Exception ex) when (ex is JsonException || ex is IOException)
            {
                _logger.ErrorException("Could not read {0}; all images will be re-checked", ex, path);
            }
            return new ConcurrentDictionary<string, string>();
        }

        private void SaveState(Run run)
        {
            string path = run.StatePath;
            lock (run.SaveLock)
            try
            {
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(run.Processed));
                File.Move(tmp, path, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _logger.ErrorException("Could not save {0}; optimized images will be re-checked next run", ex, path);
            }
        }

    }

    public sealed class CategoryTotals
    {
        public int Images { get; set; }
        public long BytesBefore { get; set; }
        public long BytesAfter { get; set; }
    }

    /// <summary>Counters of one run, plus totals per image category (keyed by <see cref="MaxWidths"/> property name). Sent as-is to the page.</summary>
    public class RunResult
    {
        public int Optimized { get; set; }
        public int BelowThreshold { get; set; }
        public int AlreadyDone { get; set; }
        public int Skipped { get; set; }
        public int Remote { get; set; }
        public int Failed { get; set; }
        public long BytesBefore { get; set; }
        public long BytesAfter { get; set; }
        public Dictionary<string, CategoryTotals> Categories { get; } = new Dictionary<string, CategoryTotals>();

        internal void AddToCategory(string category, long before, long after)
        {
            if (!Categories.TryGetValue(category, out var totals)) Categories[category] = totals = new CategoryTotals();
            totals.Images++;
            totals.BytesBefore += before;
            totals.BytesAfter += after;
        }
    }

    /// <summary>Working state of one run. Only <see cref="Result"/> is returned, so the processed-files map isn't kept alive after the run.</summary>
    internal sealed class Run
    {
        public readonly RunResult Result = new RunResult();
        public bool DryRun;
        public double MinSavings;
        public PluginConfiguration Options;
        public ImageOptimizer Optimizer;
        public string StatePath;
        public ConcurrentDictionary<string, string> Processed;
        public readonly ConcurrentDictionary<string, byte> DryRunSeen = new ConcurrentDictionary<string, byte>();
        public int ReplacedSinceSave;
        public readonly object SaveLock = new object();
        private readonly SemaphoreSlim[] _fileGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

        /// <summary>Updates the counters; items are processed in parallel.</summary>
        public void Count(Action<RunResult> update)
        {
            lock (Result) update(Result);
        }

        /// <summary>A lock per file path (striped, so memory stays bounded however large the library).</summary>
        public SemaphoreSlim FileGate(string path) =>
            _fileGates[(uint)StringComparer.Ordinal.GetHashCode(path ?? "") % (uint)_fileGates.Length];
    }
}
