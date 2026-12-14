# Artwork Optimizer for Emby

Scheduled task (**Library → Optimize artwork**) that shrinks artwork for all library items. It ships without a
schedule: preview with the dry run (below), then run it manually or add a trigger under Scheduled Tasks.

Each run:

1. Downscales oversized images with Emby's bundled ffmpeg (Lanczos, never upscales).
2. Recompresses JPEG with mozjpeg `cjpeg` (default quality 85) and PNG with `oxipng` (visually lossless; strips
   non-essential metadata). Each can be turned off; images are then only touched when they need downscaling.
3. Replaces the file when it shrinks by at least the minimum-savings threshold (default 5%), or always when it was
   downscaled. The swap is atomic and skipped if Emby changed the file meanwhile.
4. Updates the image's modified date and dimensions in Emby's DB so cache tags change.

Processed files are tracked in `<data>/artwork-optimizer-processed.json` (path → size + modified time), so later
runs only touch new or changed images. SVG, WebP and GIF are skipped, and so are JPEGs that are rotated via EXIF,
grayscale, CMYK, or carry a non-RGB ICC profile, and symlinked files. Replaced files keep their permission bits but
become owned by Emby's user. RGB ICC profiles in JPEGs are kept.

Only local files are optimized. By default Emby stores a remote URL and downloads an image the first time a client
asks for it, so unseen images are picked up by a later run. To optimize everything up front, enable **Download images
in advance** in each library's settings (Emby then downloads during library scans).

## Settings

Dashboard sidebar → Advanced → **Artwork Optimizer** (also under Plugins). Settings are stored in Emby's
`plugins/configurations/ArtworkOptimizer.xml`.

- **Run dry run** (top of the page): previews what the task would do with the settings on the page, unsaved changes
  included. Runs in the background, changes nothing and can be cancelled. The page shows live progress; when done it
  shows the total, one row per image type and what wasn't changed. Each image that would change is in the server log.
  The last result is kept until Emby restarts.
- **Compression:** Compress JPEG (on), JPEG quality (85; also used for downscaled JPEGs), Compress PNG (on), PNG
  compression level (oxipng 0-6, default 3), minimum savings % (5).
- **Maximum width per image type.** Wider images are scaled down; the height follows the aspect ratio, never upscales.
  0 means no limit. Lowering a limit re-processes only the images that exceed it. A downscale is always applied, even
  below the minimum savings. Downscaling is permanent: raising a limit later does not restore replaced files.
  Defaults, sized for 4K:

| Image type | Default max width |
|---|---|
| Posters: portrait or square primary (posters, people, albums) | 1200 |
| Episode stills: landscape primary | 1920 |
| Backdrops | 3840 |
| Thumbs, Art | 1920 |
| Logos | 1600 |
| Banners | 2000 |
| Discs | 1000 |
| Other images | 3840 |

## Build

Requires Docker with multi-arch emulation (built into Docker Desktop/OrbStack; on plain Linux run
`docker run --privileged --rm tonistiigi/binfmt --install all` once). This builds static mozjpeg for linux x64 and arm64, fetches oxipng (sha256-pinned) and compiles
the plugin with all four binaries embedded:

```sh
docker build --output dist .
```

Copy `dist/ArtworkOptimizer.dll` to Emby's `/config/plugins/` and restart. Linux only (x64/arm64), e.g. the official
`emby/embyserver` image.

## Dev environment

```sh
cd dev && docker compose up -d && python3 setup.py   # wizard + Movies/TV libraries, prints API token
sh make-media.sh                                     # dummy movies/episodes so Emby fetches real artwork
cd .. && docker build --output dev/config/plugins . && docker restart emby-dev   # install the plugin
```

Or put your own test media in `dev/media/movies` and `dev/media/tv`.
