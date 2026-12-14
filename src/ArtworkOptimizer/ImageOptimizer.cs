using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Entities;

namespace ArtworkOptimizer
{
    /// <summary>Produces a downscaled, recompressed copy of a JPEG/PNG using ffmpeg, mozjpeg and oxipng.</summary>
    public sealed class ImageOptimizer
    {
        private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(5);

        private readonly string _ffmpeg;
        private readonly string _cjpeg;
        private readonly string _oxipng;
        private readonly string _workDir;

        private ImageOptimizer(string ffmpeg, string cjpeg, string oxipng, string workDir)
        {
            _ffmpeg = ffmpeg;
            _cjpeg = cjpeg;
            _oxipng = oxipng;
            _workDir = workDir;
        }

        /// <summary>Extracts the bundled tools and checks that all three can run, so a broken setup fails once, not per image.</summary>
        public static async Task<ImageOptimizer> CreateAsync(string ffmpegPath, string toolsDir, string workDir, CancellationToken ct)
        {
            Directory.CreateDirectory(workDir);
            var (cjpeg, oxipng) = ExtractTools(toolsDir);
            await RunAsync(cjpeg, new[] { "-version" }, ct);
            await RunAsync(oxipng, new[] { "-V" }, ct);
            await RunAsync(ffmpegPath, new[] { "-version" }, ct);
            return new ImageOptimizer(ffmpegPath, cjpeg, oxipng, workDir);
        }

        /// <summary>Largest size kept for an image, sized for 4K displays. Images are never upscaled.</summary>
        public static (int Width, int Height) MaxSize(ImageType type, int width, int height)
        {
            switch (type)
            {
                case ImageType.Primary:
                    // Posters, people and albums are portrait or square; episode stills are landscape.
                    return width > height ? (1920, 1080) : (1200, 1800);
                case ImageType.Backdrop: return (3840, 2160);
                case ImageType.Thumb: return (1920, 1080);
                case ImageType.Logo: return (1600, 800);
                case ImageType.Art: return (1920, 1080);
                case ImageType.Banner: return (2000, 370);
                case ImageType.Disc: return (1000, 1000);
                default: return (3840, 2160);
            }
        }

        /// <summary>
        /// Writes an optimized copy of <paramref name="source"/> to a temp file and returns its path, or null when the
        /// image is not one this plugin handles. The caller owns (and deletes) the returned file.
        /// </summary>
        public async Task<string> OptimizeAsync(string source, ImageHeader header, ImageType type, int quality, CancellationToken ct)
        {
            if (header.Kind == ImageKind.Unsupported || header.Width <= 0 || header.Height <= 0) return null;
            if (header.Kind == ImageKind.Jpeg)
            {
                // Output is always RGB without EXIF: skip rotated, grayscale and CMYK images, and non-RGB colour profiles.
                if (header.Orientation != 1 || header.Components != 3) return null;
                if (header.IccProfile != null && (header.IccProfile.Length < 20
                    || System.Text.Encoding.ASCII.GetString(header.IccProfile, 16, 4) != "RGB ")) return null;
            }

            var (maxW, maxH) = MaxSize(type, header.Width, header.Height);
            double scale = Math.Min(1.0, Math.Min((double)maxW / header.Width, (double)maxH / header.Height));
            string size = scale < 1.0
                ? $"{Math.Max(1, (int)Math.Round(header.Width * scale))}:{Math.Max(1, (int)Math.Round(header.Height * scale))}"
                : null;

            string id = Guid.NewGuid().ToString("N");
            var temps = new List<string>();
            string Temp(string ext) { var p = Path.Combine(_workDir, id + ext); temps.Add(p); return p; }
            string output;
            try
            {
                if (header.Kind == ImageKind.Jpeg)
                {
                    string ppm = Temp(".ppm");
                    string filter = size == null ? null : $"scale={size}:flags=lanczos+accurate_rnd+full_chroma_int";
                    await RunAsync(_ffmpeg, FfmpegArgs(source, filter, "-pix_fmt", "rgb24", "-c:v", "ppm", ppm), ct);
                    output = Temp(".jpg");
                    var args = new List<string> { "-quality", quality.ToString(), "-outfile", output };
                    if (header.IccProfile != null)
                    {
                        string icc = Temp(".icc");
                        await File.WriteAllBytesAsync(icc, header.IccProfile, ct);
                        args.InsertRange(0, new[] { "-icc", icc });
                    }
                    args.Add(ppm);
                    await RunAsync(_cjpeg, args, ct);
                }
                else
                {
                    string input = source;
                    if (size != null)
                    {
                        // Scale with premultiplied alpha so transparent pixels don't bleed dark fringes into edges.
                        // oxipng drops the alpha channel again if the image turns out fully opaque.
                        input = Temp(".scaled.png");
                        string filter = $"format=rgba,premultiply=inplace=1,scale={size}:flags=lanczos+accurate_rnd+full_chroma_int,unpremultiply=inplace=1";
                        await RunAsync(_ffmpeg, FfmpegArgs(source, filter, "-c:v", "png", input), ct);
                    }
                    output = Temp(".png");
                    await RunAsync(_oxipng, new[] { "-q", "-o", "3", "--strip", "safe", "--alpha", "--out", output, input }, ct);
                }
                temps.Remove(output);
                return output;
            }
            finally
            {
                foreach (var t in temps) TryDelete(t);
            }
        }

        private static List<string> FfmpegArgs(string input, string filter, params string[] outputArgs)
        {
            var args = new List<string> { "-v", "error", "-nostdin", "-y", "-i", input, "-frames:v", "1" };
            if (filter != null) { args.Add("-vf"); args.Add(filter); }
            args.AddRange(outputArgs);
            return args;
        }

        public static void TryDelete(string path)
        {
            try { if (path != null) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static async Task RunAsync(string exe, IEnumerable<string> args, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start " + exe);
            var stderr = p.StandardError.ReadToEndAsync();
            var stdout = p.StandardOutput.ReadToEndAsync();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProcessTimeout);
            try
            {
                await p.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException($"{Path.GetFileName(exe)} did not finish within {ProcessTimeout.TotalMinutes} minutes");
            }
            await stdout;
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException($"{Path.GetFileName(exe)} exited with {p.ExitCode}: {(await stderr).Trim()}");
            }
        }

        /// <summary>
        /// Extracts the embedded static cjpeg and oxipng for this CPU into <paramref name="dir"/>, replacing them when the
        /// plugin's copy differs, so a plugin update always brings its own binaries.
        /// </summary>
        private static (string Cjpeg, string Oxipng) ExtractTools(string dir)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                throw new PlatformNotSupportedException("Artwork Optimizer only supports Linux (e.g. the official Docker image).");
            string rid = RuntimeInformation.OSArchitecture switch
            {
                Architecture.X64 => "linux-x64",
                Architecture.Arm64 => "linux-arm64",
                var a => throw new PlatformNotSupportedException("Unsupported CPU architecture: " + a),
            };

            var asm = typeof(ImageOptimizer).Assembly;
            Directory.CreateDirectory(dir);
            string Extract(string name)
            {
                string target = Path.Combine(dir, name);
                byte[] bytes;
                using (var res = asm.GetManifestResourceStream($"native/{rid}/{name}")
                    ?? throw new FileNotFoundException("Embedded binary missing: " + name))
                using (var ms = new MemoryStream())
                {
                    res.CopyTo(ms);
                    bytes = ms.ToArray();
                }
                // Rewriting an unchanged binary would briefly hold it open for writing, which can make exec fail (ETXTBSY).
                if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) return target;
                string tmp = target + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                File.Move(tmp, target, true);
                return target;
            }
            return (Extract("cjpeg"), Extract("oxipng"));
        }
    }
}
