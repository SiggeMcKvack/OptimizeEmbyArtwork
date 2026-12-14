using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace ArtworkOptimizer
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages, IHasThumbImage
    {
        public Plugin(IApplicationHost applicationHost, IApplicationPaths paths, IXmlSerializer xmlSerializer)
            : base(paths, xmlSerializer)
        {
            Instance = this;
            var logger = applicationHost.Resolve<ILogManager>().GetLogger("ArtworkOptimizer");
            DryRun = new DryRunner(() => LibraryOptimizer.Create(applicationHost), logger);
        }

        public static Plugin Instance { get; private set; }

        public override string Name => "Artwork Optimizer";

        public override string Description => "Downscales oversized artwork and recompresses it with mozjpeg and oxipng.";

        public override Guid Id => new Guid("6f0c2c1e-7a3b-4b8e-9a51-3f4d2b8a9c11");

        public DryRunner DryRun { get; }

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public Stream GetThumbImage() => GetType().Assembly.GetManifestResourceStream("thumb.png");

        public IEnumerable<PluginPageInfo> GetPages() => new[]
        {
            new PluginPageInfo
            {
                Name = "artworkoptimizer",
                DisplayName = Name,
                EmbeddedResourcePath = "web/artworkoptimizer.html",
                IsMainConfigPage = true,
                EnableInMainMenu = true, // server sidebar, "Advanced" section
                MenuSection = "advanced",
                MenuIcon = "photo_size_select_large",
            },
            new PluginPageInfo
            {
                Name = "artworkoptimizerjs",
                EmbeddedResourcePath = "web/artworkoptimizer.js",
                IsMainConfigPage = false,
            },
        };
    }
}
