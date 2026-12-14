using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins.UI;

namespace ArtworkOptimizer
{
    /// <summary>
    /// Uses its own settings page (instead of BasePluginSimpleUI) because the simple UI can't handle button commands,
    /// which the dry run needs.
    /// </summary>
    public class Plugin : BasePlugin, IHasUIPages
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            IgnoreReadOnlyProperties = true, // skips EditableObjectBase's UI metadata
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, // skips the cleared dry run display fields
        };

        private readonly string _optionsPath;
        private readonly object _optionsLock = new object();
        private readonly ILogger _logger;

        public Plugin(IApplicationHost applicationHost, IApplicationPaths paths)
        {
            Instance = this;
            _logger = applicationHost.Resolve<ILogManager>().GetLogger("ArtworkOptimizer");
            _optionsPath = Path.Combine(paths.PluginConfigurationsPath, "Artwork Optimizer.json");
            DryRun = new DryRunner(() => LibraryOptimizer.Create(applicationHost), _logger);
            UIPageControllers = new IPluginUIPageController[] { new SettingsPageController(this) };
        }

        public static Plugin Instance { get; private set; }

        public override string Name => "Artwork Optimizer";

        public override string Description => "Downscales oversized artwork and recompresses it with mozjpeg and oxipng.";

        public override Guid Id => new Guid("6f0c2c1e-7a3b-4b8e-9a51-3f4d2b8a9c11");

        public IReadOnlyCollection<IPluginUIPageController> UIPageControllers { get; }

        public DryRunner DryRun { get; }

        /// <summary>
        /// Current saved settings (a fresh copy on every call). An unreadable file falls back to the defaults, so the
        /// settings page still opens and saving there repairs it.
        /// </summary>
        public PluginOptions Options
        {
            get
            {
                lock (_optionsLock)
                {
                    try
                    {
                        if (File.Exists(_optionsPath))
                            return JsonSerializer.Deserialize<PluginOptions>(File.ReadAllText(_optionsPath), JsonOptions) ?? new PluginOptions();
                    }
                    catch (Exception ex) when (ex is JsonException || ex is IOException || ex is UnauthorizedAccessException)
                    {
                        _logger.ErrorException("Could not read {0}; using default settings", ex, _optionsPath);
                    }
                    return new PluginOptions();
                }
            }
        }

        public void SaveOptions(PluginOptions options)
        {
            options = Clone(options);
            options.DryRunButton = null;
            options.DryRunStatus = null;
            options.DryRunResults = null;
            lock (_optionsLock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_optionsPath));
                string tmp = _optionsPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(options, JsonOptions));
                File.Move(tmp, _optionsPath, true);
            }
        }

        public static PluginOptions Clone(PluginOptions options) =>
            JsonSerializer.Deserialize<PluginOptions>(JsonSerializer.Serialize(options, JsonOptions), JsonOptions);
    }

    public class PluginOptions : EditableOptionsBase
    {
        public override string EditorTitle => "Artwork Optimizer";

        [DisplayName("JPEG quality")]
        [Description("mozjpeg quality, 50-100. 85 is visually transparent for artwork.")]
        [MinValue(50), MaxValue(100)]
        public int JpegQuality { get; set; } = 85;

        [DisplayName("Minimum savings (%)")]
        [Description("Only replace a file when the optimized version is at least this much smaller. Downscaled images are always replaced.")]
        [MinValue(0), MaxValue(90)]
        public int MinSavingsPercent { get; set; } = 5;

        // Max sizes, one group per image type. Defaults are sized for 4K displays.

        [DisplayName("Posters")]
        [Description("Portrait or square primary images: movie, series and season posters, people, albums.")]
        public SizeLimit Poster { get; set; } = new SizeLimit(1200, 1800);

        [DisplayName("Episode stills")]
        [Description("Landscape primary images, such as episode stills.")]
        public SizeLimit EpisodeStill { get; set; } = new SizeLimit(1920, 1080);

        [DisplayName("Backdrops")]
        public SizeLimit Backdrop { get; set; } = new SizeLimit(3840, 2160);

        [DisplayName("Thumbs")]
        public SizeLimit Thumb { get; set; } = new SizeLimit(1920, 1080);

        [DisplayName("Logos")]
        public SizeLimit Logo { get; set; } = new SizeLimit(1600, 800);

        [DisplayName("Art")]
        public SizeLimit Art { get; set; } = new SizeLimit(1920, 1080);

        [DisplayName("Banners")]
        public SizeLimit Banner { get; set; } = new SizeLimit(2000, 370);

        [DisplayName("Discs")]
        public SizeLimit Disc { get; set; } = new SizeLimit(1000, 1000);

        [DisplayName("Other images")]
        [Description("Any other image type, e.g. screenshots, box art, menus.")]
        public SizeLimit Other { get; set; } = new SizeLimit(3840, 2160);

        // Dry run section. Display-only: refilled every time the page is shown and cleared before saving.

        [DisplayName("Dry run")]
        [Description("Previews what the Optimize artwork task would do with the settings on this page, unsaved changes included. Changes nothing; can take a while on large libraries.")]
        public ButtonItem DryRunButton { get; set; }

        [DisplayName("Result")]
        public StatusItem DryRunStatus { get; set; }

        [DisplayName("Largest savings")]
        public GenericItemList DryRunResults { get; set; }

        /// <summary>Box an image of the given type and size must fit in. A side &lt;= 0 means no limit.</summary>
        public (int Width, int Height) MaxSize(ImageType type, int width, int height)
        {
            var limit = type switch
            {
                // Posters, people and albums are portrait or square; episode stills are landscape.
                ImageType.Primary => width > height ? EpisodeStill : Poster,
                ImageType.Backdrop => Backdrop,
                ImageType.Thumb => Thumb,
                ImageType.Logo => Logo,
                ImageType.Art => Art,
                ImageType.Banner => Banner,
                ImageType.Disc => Disc,
                _ => Other,
            };
            return (limit?.Width ?? 0, limit?.Height ?? 0);
        }
    }

    /// <summary>Maximum size for one image type; shown as its own group in the settings page.</summary>
    public class SizeLimit : EditableObjectBase
    {
        public SizeLimit()
        {
        }

        public SizeLimit(int width, int height)
        {
            Width = width;
            Height = height;
        }

        public override string EditorTitle => "Max size";

        [DisplayName("Max width (px)")]
        [Description("Images are scaled down to fit, never up. 0 = no limit. Downscaling replaces the file: raising a limit later doesn't bring the resolution back.")]
        [MinValue(0), MaxValue(20000)]
        public int Width { get; set; }

        [DisplayName("Max height (px)")]
        [Description("0 = no limit.")]
        [MinValue(0), MaxValue(20000)]
        public int Height { get; set; }
    }
}
