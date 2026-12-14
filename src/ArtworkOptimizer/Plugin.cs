using System;
using System.ComponentModel;
using Emby.Web.GenericEdit;
using MediaBrowser.Common;
using MediaBrowser.Controller.Plugins;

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
        public int JpegQuality { get; set; } = 85;

        [DisplayName("Minimum savings (%)")]
        [Description("Only replace a file when the optimized version is at least this much smaller.")]
        public int MinSavingsPercent { get; set; } = 5;
    }
}
