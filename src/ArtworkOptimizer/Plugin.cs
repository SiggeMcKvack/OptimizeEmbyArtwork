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
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins.UI;

namespace ArtworkOptimizer
{
    /// <summary>
    /// Uses its own settings page (instead of BasePluginSimpleUI) because the simple UI can't handle button commands,
    /// which the dry run needs.
    /// </summary>
    public class Plugin : BasePlugin, IHasUIPages, IHasThumbImage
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

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public Stream GetThumbImage() => GetType().Assembly.GetManifestResourceStream("thumb.png");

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
            options.CompressionCaption = null;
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

        // Dry run first, so it's at the top of the page. Display-only: refilled every time the page is shown and
        // cleared before saving.

        [DisplayName("Dry run")]
        [Description("Previews what the Optimize artwork task would do with the settings on this page, unsaved changes included. Changes nothing.")]
        public ButtonItem DryRunButton { get; set; }

        [DisplayName("Result")]
        public StatusItem DryRunStatus { get; set; }

        [DisplayName("Result per image type")]
        public GenericItemList DryRunResults { get; set; }

        public CaptionItem CompressionCaption { get; set; } = new CaptionItem("Compression");

        [DisplayName("Compress JPEG")]
        [Description("Recompress JPEGs with mozjpeg. When off, JPEGs are only re-encoded when they are downscaled.")]
        public bool CompressJpeg { get; set; } = true;

        [DisplayName("JPEG quality")]
        [Description("mozjpeg quality, 50-100. 85 is visually transparent for artwork. Also used for downscaled JPEGs.")]
        [MinValue(50), MaxValue(100)]
        public int JpegQuality { get; set; } = 85;

        [DisplayName("Compress PNG")]
        [Description("Recompress PNGs losslessly with oxipng. When off, PNGs are only touched when they are downscaled.")]
        public bool CompressPng { get; set; } = true;

        [DisplayName("PNG compression level")]
        [Description("oxipng level, 0-6. Higher is smaller but much slower; 3 is a good balance.")]
        [MinValue(0), MaxValue(6)]
        public int PngLevel { get; set; } = 3;

        [DisplayName("Minimum savings (%)")]
        [Description("Only replace a file when the optimized version is at least this much smaller. Downscaled images are always replaced.")]
        [MinValue(0), MaxValue(90)]
        public int MinSavingsPercent { get; set; } = 5;

        [DisplayName("Maximum width (px)")]
        [Description("Wider images are scaled down; the height follows the aspect ratio. Never upscales. 0 = no limit. Downscaling replaces the file: raising a limit later doesn't bring the resolution back.")]
        public MaxWidths MaxWidth { get; set; } = new MaxWidths();
    }

    /// <summary>Maximum width per image type; shown as one group. Defaults are sized for 4K displays.</summary>
    public class MaxWidths : EditableObjectBase
    {
        public override string EditorTitle => "Maximum width (px)";

        [DisplayName("Posters")]
        [Description("Portrait or square primary images: movie, series and season posters, people, albums.")]
        [MinValue(0), MaxValue(20000)]
        public int Poster { get; set; } = 1200;

        [DisplayName("Episode stills")]
        [Description("Landscape primary images, such as episode stills.")]
        [MinValue(0), MaxValue(20000)]
        public int EpisodeStill { get; set; } = 1920;

        [DisplayName("Backdrops")]
        [MinValue(0), MaxValue(20000)]
        public int Backdrop { get; set; } = 3840;

        [DisplayName("Thumbs")]
        [MinValue(0), MaxValue(20000)]
        public int Thumb { get; set; } = 1920;

        [DisplayName("Logos")]
        [MinValue(0), MaxValue(20000)]
        public int Logo { get; set; } = 1600;

        [DisplayName("Art")]
        [MinValue(0), MaxValue(20000)]
        public int Art { get; set; } = 1920;

        [DisplayName("Banners")]
        [MinValue(0), MaxValue(20000)]
        public int Banner { get; set; } = 2000;

        [DisplayName("Discs")]
        [MinValue(0), MaxValue(20000)]
        public int Disc { get; set; } = 1000;

        [DisplayName("Other images")]
        [Description("Any other image type, e.g. screenshots, box art, menus.")]
        [MinValue(0), MaxValue(20000)]
        public int Other { get; set; } = 3840;

        /// <summary>Display name of the image's category (as on the settings page) and its max width; 0 or less = no limit.</summary>
        public (string Category, int MaxWidth) For(ImageType type, int width, int height) => type switch
        {
            // Posters, people and albums are portrait or square; episode stills are landscape.
            ImageType.Primary => width > height ? ("Episode stills", EpisodeStill) : ("Posters", Poster),
            ImageType.Backdrop => ("Backdrops", Backdrop),
            ImageType.Thumb => ("Thumbs", Thumb),
            ImageType.Logo => ("Logos", Logo),
            ImageType.Art => ("Art", Art),
            ImageType.Banner => ("Banners", Banner),
            ImageType.Disc => ("Discs", Disc),
            _ => ("Other images", Other),
        };
    }
}
