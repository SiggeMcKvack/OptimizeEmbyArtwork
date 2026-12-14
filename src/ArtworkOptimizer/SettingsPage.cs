using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.GenericEdit;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI;
using MediaBrowser.Model.Plugins.UI.Views;

namespace ArtworkOptimizer
{
    internal sealed class SettingsPageController : IPluginUIPageController
    {
        private readonly Plugin _plugin;

        public SettingsPageController(Plugin plugin)
        {
            _plugin = plugin;
            PageInfo = new PluginPageInfo
            {
                Name = "Settings",
                DisplayName = plugin.Name,
                IsMainConfigPage = true,
                EnableInMainMenu = true, // server sidebar, "Advanced" section
                MenuSection = "advanced",
                MenuIcon = "photo_size_select_large",
            };
        }

        public PluginPageInfo PageInfo { get; }

        public Task Initialize(CancellationToken token) => Task.CompletedTask;

        public Task<IPluginUIView> CreateDefaultPageView() => Task.FromResult<IPluginUIView>(new SettingsView(_plugin));
    }

    /// <summary>
    /// Settings form plus the dry run button and its last result. Progress is not pushed to the page: a push makes the
    /// client reset every form field, which would silently undo edits made while a dry run runs.
    /// </summary>
    internal sealed class SettingsView : IPluginPageView
    {
        private const string StartCommand = "DryRun";
        private const string CancelCommand = "CancelDryRun";

        private readonly Plugin _plugin;
        private PluginOptions _options;

        public SettingsView(Plugin plugin)
        {
            _plugin = plugin;
            _options = plugin.Options;
            ShowDryRunState();
        }

        // Required by the interface; never raised (see class summary).
        public event EventHandler<GenericEventArgs<IPluginUIView>> UIViewInfoChanged { add { } remove { } }

        public string Caption => _plugin.Name;
        public string SubCaption => _plugin.Description;
        public string PluginId => _plugin.Name;
        public UserDto User { get; set; }
        public string RedirectViewUrl { get; set; }
        public bool ShowSave { get; set; } = true;
        public bool ShowBack { get; set; }
        public bool AllowSave { get; set; } = true;
        public bool AllowBack { get; set; } = true;

        /// <summary>Emby replaces this with the form's current values before each command.</summary>
        public IEditableObject ContentData
        {
            get => _options;
            set => _options = (PluginOptions)value;
        }

        public bool IsCommandAllowed(string commandKey) => true;

        public Task<IPluginUIView> RunCommand(string itemId, string commandId, string data)
        {
            if (commandId == StartCommand) _plugin.DryRun.TryStart(Plugin.Clone(_options));
            else if (commandId == CancelCommand) _plugin.DryRun.Cancel();
            else return Task.FromResult<IPluginUIView>(null); // e.g. PageSave: Emby's page host handles it

            ShowDryRunState();
            return Task.FromResult<IPluginUIView>(this);
        }

        public Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data)
        {
            _plugin.SaveOptions(_options);
            ShowDryRunState();
            return Task.FromResult<IPluginUIView>(this);
        }

        public Task Cancel() => Task.CompletedTask;

        public void OnDialogResult(IPluginUIView dialogView, bool completedOk, object data)
        {
        }

        private void ShowDryRunState()
        {
            var dryRun = _plugin.DryRun;
            var result = dryRun.LastResult;
            _options.DryRunButton = dryRun.IsRunning
                ? new ButtonItem("Cancel dry run") { Data1 = CancelCommand, Icon = IconNames.cancel }
                : new ButtonItem("Run dry run") { Data1 = StartCommand, Icon = IconNames.preview };

            if (dryRun.IsRunning)
            {
                _options.DryRunStatus = new StatusItem("Dry run",
                    $"Running… {dryRun.Progress:0}%. Reopen this page to see progress.", ItemStatus.Unknown);
            }
            else if (dryRun.Error != null)
            {
                _options.DryRunStatus = new StatusItem("Dry run", dryRun.Error, dryRun.Cancelled ? ItemStatus.Unavailable : ItemStatus.Failed);
            }
            else if (result == null)
            {
                _options.DryRunStatus = new StatusItem("Dry run",
                    "Previews what the Optimize artwork task would do with the settings below, unsaved changes included. Changes nothing.",
                    ItemStatus.Unavailable);
            }
            else
            {
                _options.DryRunStatus = new StatusItem("Dry run",
                    $"Finished {dryRun.FinishedAt:yyyy-MM-dd HH:mm}: {result.Optimized} images would change, {Sizes(result.BytesBefore, result.BytesAfter)}. " +
                    "Each image is listed in the server log.",
                    result.Failed > 0 ? ItemStatus.Warning : ItemStatus.Succeeded);
            }

            var rows = new GenericItemList();
            if (result != null && !dryRun.IsRunning)
            {
                foreach (var c in result.Categories.OrderByDescending(c => c.Value.BytesBefore - c.Value.BytesAfter))
                {
                    rows.Add(Row(IconNames.photo_size_select_large, c.Key,
                        $"{c.Value.Images} images, {Sizes(c.Value.BytesBefore, c.Value.BytesAfter)}"));
                }
                rows.Add(Row(IconNames.info, "Not changed",
                    $"{result.BelowThreshold} below min. savings · {result.AlreadyDone} already done · {result.Skipped} skipped · " +
                    $"{result.Remote} not downloaded yet · {result.Failed} failed"));
            }
            _options.DryRunResults = rows;
        }

        private static GenericListItem Row(IconNames icon, string primary, string secondary) =>
            new GenericListItem(icon, primary, secondary) { IconMode = ItemListIconMode.SmallRegular, Status = ItemStatus.None };

        private static string Sizes(long before, long after)
        {
            const double mb = 1024 * 1024;
            string smaller = before > 0 ? $" ({1 - (double)after / before:P0} smaller)" : "";
            return $"{before / mb:N1} MB → {after / mb:N1} MB{smaller}";
        }
    }

    /// <summary>Runs one dry run at a time in the background and keeps its last result for the settings page.</summary>
    public sealed class DryRunner
    {
        private readonly Func<LibraryOptimizer> _createOptimizer;
        private readonly ILogger _logger;
        private readonly object _lock = new object();
        private CancellationTokenSource _cancel;

        public DryRunner(Func<LibraryOptimizer> createOptimizer, ILogger logger)
        {
            _createOptimizer = createOptimizer;
            _logger = logger;
        }

        public bool IsRunning { get; private set; }
        public double Progress { get; private set; }
        public RunResult LastResult { get; private set; }
        public DateTime? FinishedAt { get; private set; }
        public string Error { get; private set; }
        public bool Cancelled { get; private set; }

        /// <summary>Starts a dry run unless one is already running.</summary>
        public void TryStart(PluginOptions options)
        {
            CancellationTokenSource cancel;
            lock (_lock)
            {
                if (IsRunning) return;
                IsRunning = true;
                Progress = 0;
                Error = null;
                Cancelled = false;
                LastResult = null; // don't show the previous run's results under the new run's status
                _cancel = cancel = new CancellationTokenSource();
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    LastResult = await _createOptimizer().RunAsync(options, true, new Progress<double>(p => Progress = p), cancel.Token);
                    FinishedAt = DateTime.Now;
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    Cancelled = true;
                    Error = "Cancelled.";
                }
                catch (Exception ex)
                {
                    Error = "Failed: " + ex.Message;
                    _logger.ErrorException("Dry run failed", ex);
                }
                finally
                {
                    lock (_lock)
                    {
                        IsRunning = false;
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
    }
}
