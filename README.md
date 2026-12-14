# Artwork Optimizer for Emby

Scheduled task (**Library → Optimize artwork**, daily 03:00) that shrinks artwork for all library items:

1. Downloads remote images first. Emby otherwise keeps a remote URL until a client asks for the image.
2. Downscales oversized images with Emby's bundled ffmpeg (Lanczos, never upscales).
3. Recompresses JPEG with mozjpeg `cjpeg` (default quality 85) and PNG with `oxipng` (lossless).
4. Replaces the file only when it shrinks by at least the minimum-savings threshold (default 5%). The swap is atomic.
5. Updates the image's modified date and dimensions in Emby's DB so cache tags change.

Processed files are tracked in `<data>/artwork-optimizer-processed.json` (path → size + modified time), so later
runs only touch new or changed images. SVG, WebP and GIF are skipped, and so are JPEGs with EXIF rotation.
ICC profiles are kept.

## Max sizes (4K)

| Image type | Max |
|---|---|
| Primary, portrait or square (posters, people, albums) | 1200×1800 |
| Primary, landscape (episode stills) | 1920×1080 |
| Backdrop | 3840×2160 |
| Thumb, Art | 1920×1080 |
| Logo | 1600×800 |
| Banner | 2000×370 |
| Disc | 1000×1000 |
| Other | 3840×2160 |

Change them in `ImageOptimizer.MaxSize`.

## Settings

Plugins → Artwork Optimizer: **Dry run** (on by default; only logs what it would do), JPEG quality, minimum savings %.

## Build

Requires Docker only. This builds static mozjpeg for linux x64 and arm64, fetches oxipng (sha256-pinned) and compiles
the plugin with all four binaries embedded:

```sh
docker build --output dist .
```

Copy `dist/ArtworkOptimizer.dll` to Emby's `/config/plugins/` and restart. Linux only (x64/arm64), e.g. the official
`emby/embyserver` image.

## Dev environment

```sh
cd dev && docker compose up -d && python3 setup.py   # wizard + Movies/TV libraries, prints API token
```

Put test media in `dev/media/movies` and `dev/media/tv`.
