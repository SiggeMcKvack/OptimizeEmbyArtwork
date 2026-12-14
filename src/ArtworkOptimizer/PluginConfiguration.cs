using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;

namespace ArtworkOptimizer
{
    /// <summary>Plugin settings, stored by Emby as ArtworkOptimizer.xml. User-facing help is in web/artworkoptimizer.html.</summary>
    public class PluginConfiguration : BasePluginConfiguration
    {
        public bool CompressJpeg { get; set; } = true;

        /// <summary>50-100 (clamped when used).</summary>
        public int JpegQuality { get; set; } = 85;

        public bool CompressPng { get; set; } = true;

        /// <summary>oxipng level 0-6 (clamped when used).</summary>
        public int PngLevel { get; set; } = 3;

        /// <summary>0-90 (clamped when used).</summary>
        public int MinSavingsPercent { get; set; } = 5;

        public MaxWidths MaxWidth { get; set; } = new MaxWidths();
    }

    /// <summary>Maximum width per image type; the height follows the aspect ratio. Defaults are sized for 4K displays.</summary>
    public class MaxWidths
    {
        public int Poster { get; set; } = 1200;
        public int EpisodeStill { get; set; } = 1920;
        public int Backdrop { get; set; } = 3840;
        public int Thumb { get; set; } = 1920;
        public int Logo { get; set; } = 1600;
        public int Art { get; set; } = 1920;
        public int Banner { get; set; } = 2000;
        public int Disc { get; set; } = 1000;
        public int Other { get; set; } = 3840;

        /// <summary>The image's category (name of its max width property) and that max width; 0 or less = no limit.</summary>
        public (string Category, int MaxWidth) For(ImageType type, int width, int height) => type switch
        {
            // Posters, people and albums are portrait or square; episode stills are landscape.
            ImageType.Primary => width > height ? (nameof(EpisodeStill), EpisodeStill) : (nameof(Poster), Poster),
            ImageType.Backdrop => (nameof(Backdrop), Backdrop),
            ImageType.Thumb => (nameof(Thumb), Thumb),
            ImageType.Logo => (nameof(Logo), Logo),
            ImageType.Art => (nameof(Art), Art),
            ImageType.Banner => (nameof(Banner), Banner),
            ImageType.Disc => (nameof(Disc), Disc),
            _ => (nameof(Other), Other),
        };
    }
}
