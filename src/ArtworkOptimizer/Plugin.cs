using System;
using System.ComponentModel;
using Emby.Web.GenericEdit;
using MediaBrowser.Common;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Entities;

namespace ArtworkOptimizer
{
    public class Plugin : BasePluginSimpleUI<PluginOptions>
    {
        public Plugin(IApplicationHost applicationHost) : base(applicationHost)
        {
            Instance = this;
        }

        public static Plugin Instance { get; private set; }

        public override string Name => "Artwork Optimizer";

        public override string Description => "Downscales oversized artwork and recompresses it with mozjpeg and oxipng.";

        public override Guid Id => new Guid("6f0c2c1e-7a3b-4b8e-9a51-3f4d2b8a9c11");

        public PluginOptions Options => GetOptions();
    }

    public class PluginOptions : EditableOptionsBase
    {
        public override string EditorTitle => "Artwork Optimizer";

        [DisplayName("Dry run")]
        [Description("Only log what would be optimized and how much it would save. No files or database entries are changed.")]
        public bool DryRun { get; set; } = true;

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
