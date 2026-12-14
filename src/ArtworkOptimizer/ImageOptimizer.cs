using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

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

        /// <summary>Downscale factor (at most 1) for a max width; &lt;= 0 means no limit. Never upscales.</summary>
        public static double Scale(int width, int maxWidth) => maxWidth > 0 && width > maxWidth ? (double)maxWidth / width : 1.0;

        /// <summary>
        /// Writes an optimized copy of <paramref name="source"/> to a temp file and returns its path, or null when the
        /// image is not one this plugin handles or there is nothing to do (no downscale needed and compression of its
        /// format is turned off). The caller owns (and deletes) the returned file.
        /// </summary>
        public async Task<string> OptimizeAsync(string source, ImageHeader header, int maxWidth, PluginConfiguration options, CancellationToken ct)
        {
            if (header.Kind == ImageKind.Unsupported || header.Width <= 0 || header.Height <= 0) return null;
            if (header.Kind == ImageKind.Jpeg)
            {
                // Output is always RGB without EXIF: skip rotated, grayscale and CMYK images, and non-RGB colour profiles.
                if (header.Orientation != 1 || header.Components != 3) return null;
                if (header.IccProfile != null && (header.IccProfile.Length < 20
                    || System.Text.Encoding.ASCII.GetString(header.IccProfile, 16, 4) != "RGB ")) return null;
            }

            double scale = Scale(header.Width, maxWidth);
            bool compress = header.Kind == ImageKind.Jpeg ? options.CompressJpeg : options.CompressPng;
            if (scale >= 1.0 && !compress) return null;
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
                    // Downscaled JPEGs have to be encoded anyway, so they always go through mozjpeg.
                    var args = new List<string> { "-quality", Math.Clamp(options.JpegQuality, 50, 100).ToString(), "-outfile", output };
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
                        // When oxipng follows it recompresses anyway, so ffmpeg only spends time on it when its output is final.
                        var png = compress ? new[] { "-c:v", "png", "-compression_level", "0", input }
                                           : new[] { "-c:v", "png", "-compression_level", "9", "-pred", "mixed", input };
                        await RunAsync(_ffmpeg, FfmpegArgs(source, filter, png), ct);
                    }
                    if (compress)
                    {
                        output = Temp(".png");
                        string level = Math.Clamp(options.PngLevel, 0, 6).ToString();
                        await RunAsync(_oxipng, new[] { "-q", "-o", level, "--strip", "safe", "--alpha", "--out", output, input }, ct);
                    }
                    else
                    {
                        output = input; // downscaled only
                    }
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
            // Runs use every core: playback and transcoding must still come first. (Fails if it already exited.)
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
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
                string tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp"; // the task and a dry run may extract at once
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
