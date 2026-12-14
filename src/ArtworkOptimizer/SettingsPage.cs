using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.GenericEdit;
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
            PageInfo = new PluginPageInfo { Name = "Settings", DisplayName = plugin.Name, IsMainConfigPage = true, EnableInMainMenu = false };
        }

        public PluginPageInfo PageInfo { get; }

        public Task Initialize(CancellationToken token) => Task.CompletedTask;

        public Task<IPluginUIView> CreateDefaultPageView() => Task.FromResult<IPluginUIView>(new SettingsView(_plugin));
    }

    /// <summary>Settings form plus the dry run button and its last result.</summary>
    internal sealed class SettingsView : IPluginPageView
    {
        private const string DryRunCommand = "DryRun";

        private readonly Plugin _plugin;
        private PluginOptions _options;

        public SettingsView(Plugin plugin)
        {
            _plugin = plugin;
            _options = plugin.Options;
            ShowDryRunState();
        }

        public event EventHandler<GenericEventArgs<IPluginUIView>> UIViewInfoChanged;

        public string Caption => _plugin.Name;
        public string SubCaption => _plugin.Description;
        public string PluginId => _plugin.Name; // same value Emby's own simple settings view uses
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
            // Other commands (e.g. PageSave) must return null so Emby's page host handles them.
            if (commandId != DryRunCommand) return Task.FromResult<IPluginUIView>(null);

            if (_plugin.DryRun.TryStart(Plugin.Clone(_options)))
            {
                // Push progress to the open page while this run lasts.
                _plugin.DryRun.Changed += OnDryRunChanged;
            }
            ShowDryRunState();
            return Task.FromResult<IPluginUIView>(this);
        }

        public Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data)
        {
            _plugin.SaveOptions(_options);
            ShowDryRunState();
            return Task.FromResult<IPluginUIView>(this);
        }

        public Task Cancel()
        {
            _plugin.DryRun.Changed -= OnDryRunChanged;
            return Task.CompletedTask;
        }

        public void OnDialogResult(IPluginUIView dialogView, bool completedOk, object data)
        {
        }

        private void OnDryRunChanged(object sender, EventArgs e)
        {
            if (!_plugin.DryRun.IsRunning) _plugin.DryRun.Changed -= OnDryRunChanged;
            ShowDryRunState();
            UIViewInfoChanged?.Invoke(this, new GenericEventArgs<IPluginUIView>(this));
        }

        private void ShowDryRunState()
        {
            var dryRun = _plugin.DryRun;
            var result = dryRun.LastResult;
            _options.DryRunButton = new ButtonItem(dryRun.IsRunning ? "Dry run running…" : "Run dry run")
            {
                Data1 = DryRunCommand,
                IsEnabled = !dryRun.IsRunning,
                Icon = IconNames.preview,
            };

            if (dryRun.IsRunning)
            {
                _options.DryRunStatus = new StatusItem("Dry run", $"Running… {dryRun.Progress:0}%", ItemStatus.Unknown);
            }
            else if (dryRun.Error != null)
            {
                _options.DryRunStatus = new StatusItem("Dry run", "Failed: " + dryRun.Error, ItemStatus.Failed);
            }
            else if (result == null)
            {
                _options.DryRunStatus = new StatusItem("Dry run", "Not run since Emby started.", ItemStatus.Unavailable);
            }
            else
            {
                double mb = 1024 * 1024;
                string saved = result.BytesBefore > 0 ? $" ({1 - (double)result.BytesAfter / result.BytesBefore:P0} smaller)" : "";
                _options.DryRunStatus = new StatusItem("Dry run",
                    $"Finished {dryRun.FinishedAt:yyyy-MM-dd HH:mm}: {result.Optimized} images would change, " +
                    $"{result.BytesBefore / mb:N1} MB -> {result.BytesAfter / mb:N1} MB{saved}. " +
                    $"{result.BelowThreshold} below minimum savings, {result.AlreadyDone} already done, {result.Skipped} skipped, " +
                    $"{result.Remote} not downloaded yet, {result.Failed} failed. Per-image details are in the server log.",
                    result.Failed > 0 ? ItemStatus.Warning : ItemStatus.Succeeded);
            }

            _options.DryRunResults = new GenericItemList((result?.TopChanges ?? Enumerable.Empty<ImageChange>()).Select(c =>
                new GenericListItem(IconNames.photo_size_select_large,
                    $"{c.ItemName} · {c.Type}",
                    $"{c.OldWidth}x{c.OldHeight} -> {c.NewWidth}x{c.NewHeight}, {c.BytesBefore / 1024:N0} KB -> {c.BytesAfter / 1024:N0} KB")
                {
                    IconMode = ItemListIconMode.SmallRegular,
                    Status = ItemStatus.None,
                }));
        }
    }

    /// <summary>Runs one dry run at a time in the background and keeps its last result for the settings page.</summary>
    public sealed class DryRunner
    {
        private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(2);

        private readonly Func<LibraryOptimizer> _createOptimizer;
        private readonly object _lock = new object();
        private DateTime _lastProgressEvent;

        public DryRunner(Func<LibraryOptimizer> createOptimizer)
        {
            _createOptimizer = createOptimizer;
        }

        /// <summary>Raised (throttled) on progress and once when a run ends.</summary>
        public event EventHandler Changed;

        public bool IsRunning { get; private set; }
        public double Progress { get; private set; }
        public RunResult LastResult { get; private set; }
        public DateTime? FinishedAt { get; private set; }
        public string Error { get; private set; }

        /// <summary>Starts a dry run unless one is already running.</summary>
        public bool TryStart(PluginOptions options)
        {
            lock (_lock)
            {
                if (IsRunning) return false;
                IsRunning = true;
                Progress = 0;
                Error = null;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    LastResult = await _createOptimizer().RunAsync(options, true, new ProgressReporter(this), CancellationToken.None);
                    FinishedAt = DateTime.Now;
                }
                catch (Exception ex)
                {
                    Error = ex.Message;
                }
                finally
                {
                    IsRunning = false;
                    RaiseChanged();
                }
            });
            return true;
        }

        private void ReportProgress(double value)
        {
            Progress = value;
            if (DateTime.UtcNow - _lastProgressEvent < ProgressInterval) return;
            _lastProgressEvent = DateTime.UtcNow;
            RaiseChanged();
        }

        /// <summary>A failing page update must not abort the dry run.</summary>
        private void RaiseChanged()
        {
            try
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception)
            {
                // The page simply shows the latest state the next time it is opened.
            }
        }

        private sealed class ProgressReporter : IProgress<double>
        {
            private readonly DryRunner _owner;

            public ProgressReporter(DryRunner owner) => _owner = owner;

            public void Report(double value) => _owner.ReportProgress(value);
        }
    }
}
