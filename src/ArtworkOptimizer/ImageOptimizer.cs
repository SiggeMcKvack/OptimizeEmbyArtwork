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
        private readonly string _ffmpeg;
        private readonly string _cjpeg;
        private readonly string _oxipng;
        private readonly string _workDir;

        public ImageOptimizer(string ffmpegPath, string toolsDir, string workDir)
        {
            _ffmpeg = ffmpegPath;
            _workDir = workDir;
            Directory.CreateDirectory(workDir);
            (_cjpeg, _oxipng) = ExtractTools(toolsDir);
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
        /// image is not a type this plugin handles. The caller owns (and deletes) the returned file.
        /// </summary>
        public async Task<string> OptimizeAsync(string source, ImageHeader header, ImageType type, int quality, CancellationToken ct)
        {
            if (header.Width <= 0 || header.Height <= 0) return null;
            if (header.Kind == ImageKind.Jpeg && header.Orientation != 1) return null; // re-encoding would drop EXIF rotation

            var (maxW, maxH) = MaxSize(type, header.Width, header.Height);
            double scale = Math.Min(1.0, Math.Min((double)maxW / header.Width, (double)maxH / header.Height));
            string scaleFilter = scale < 1.0
                ? $"scale={Math.Max(1, (int)Math.Round(header.Width * scale))}:{Math.Max(1, (int)Math.Round(header.Height * scale))}:flags=lanczos+accurate_rnd+full_chroma_int"
                : null;

            string id = Guid.NewGuid().ToString("N");
            var temps = new List<string>();
            string Temp(string ext) { var p = Path.Combine(_workDir, id + ext); temps.Add(p); return p; }
            string output = null;
            try
            {
                if (header.Kind == ImageKind.Jpeg)
                {
                    string ppm = Temp(".ppm");
                    await RunAsync(_ffmpeg, FfmpegArgs(source, scaleFilter, "-pix_fmt", "rgb24", "-c:v", "ppm", ppm), ct);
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
                else if (header.Kind == ImageKind.Png)
                {
                    string input = source;
                    if (scaleFilter != null)
                    {
                        input = Temp(".scaled.png");
                        await RunAsync(_ffmpeg, FfmpegArgs(source, scaleFilter, "-c:v", "png", input), ct);
                    }
                    output = Temp(".png");
                    await RunAsync(_oxipng, new[] { "-q", "-o", "3", "--strip", "safe", "--alpha", "--out", output, input }, ct);
                }
                else
                {
                    return null;
                }
                temps.Remove(output);
                return output;
            }
            finally
            {
                foreach (var t in temps) TryDelete(t);
            }
        }

        private static List<string> FfmpegArgs(string input, string scaleFilter, params string[] outputArgs)
        {
            var args = new List<string> { "-v", "error", "-nostdin", "-y", "-i", input, "-frames:v", "1" };
            if (scaleFilter != null) { args.Add("-vf"); args.Add(scaleFilter); }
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
            try
            {
                await p.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                throw;
            }
            await stdout;
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException($"{Path.GetFileName(exe)} exited with {p.ExitCode}: {(await stderr).Trim()}");
            }
        }

        /// <summary>Extracts the embedded static cjpeg and oxipng binaries for this CPU into <paramref name="dir"/>.</summary>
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
            string versioned = Path.Combine(dir, asm.GetName().Version.ToString(), rid);
            Directory.CreateDirectory(versioned);
            string Extract(string name)
            {
                string target = Path.Combine(versioned, name);
                if (File.Exists(target)) return target;
                using (var res = asm.GetManifestResourceStream($"native/{rid}/{name}")
                    ?? throw new FileNotFoundException("Embedded binary missing: " + name))
                {
                    string tmp = target + ".tmp";
                    using (var f = File.Create(tmp)) res.CopyTo(f);
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    File.Move(tmp, target, true);
                }
                return target;
            }
            return (Extract("cjpeg"), Extract("oxipng"));
        }
    }
}
