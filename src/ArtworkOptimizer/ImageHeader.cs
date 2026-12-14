using System;
using System.Collections.Generic;
using System.IO;

namespace ArtworkOptimizer
{
    public enum ImageKind { Unsupported, Jpeg, Png }

    /// <summary>Reads format, dimensions, EXIF orientation and ICC profile from JPEG/PNG headers.</summary>
    public sealed class ImageHeader
    {
        public ImageKind Kind { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        /// <summary>EXIF orientation (1 = normal). Only read for JPEG.</summary>
        public int Orientation { get; private set; } = 1;
        /// <summary>Number of colour components of a JPEG (1 = gray, 3 = YCbCr/RGB, 4 = CMYK).</summary>
        public int Components { get; private set; }
        /// <summary>Embedded ICC profile of a JPEG, or null.</summary>
        public byte[] IccProfile { get; private set; }

        public static ImageHeader Read(string path)
        {
            using var s = new BufferedStream(File.OpenRead(path));
            var h = new ImageHeader();
            var sig = new byte[8];
            if (s.ReadAtLeast(sig, 8, false) < 8) return h;

            if (sig[0] == 0xFF && sig[1] == 0xD8)
            {
                s.Position = 2;
                h.ReadJpeg(s);
            }
            else if (sig[0] == 0x89 && sig[1] == (byte)'P' && sig[2] == (byte)'N' && sig[3] == (byte)'G')
            {
                var ihdr = new byte[16];
                if (s.ReadAtLeast(ihdr, 16, false) == 16 && ihdr[4] == 'I' && ihdr[5] == 'H' && ihdr[6] == 'D' && ihdr[7] == 'R')
                {
                    h.Kind = ImageKind.Png;
                    h.Width = BigEndian(ihdr, 8);
                    h.Height = BigEndian(ihdr, 12);
                }
            }
            return h;
        }

        private void ReadJpeg(Stream s)
        {
            var iccChunks = new SortedDictionary<int, byte[]>();
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0) return;
                if (b != 0xFF) continue;
                int marker;
                do { marker = s.ReadByte(); } while (marker == 0xFF);
                if (marker < 0 || marker == 0xD9 || marker == 0xDA) return; // EOI / start of scan without SOF
                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) continue; // no length

                int len = (s.ReadByte() << 8) | s.ReadByte();
                if (len < 2) return;
                var seg = new byte[len - 2];
                if (s.ReadAtLeast(seg, seg.Length, false) != seg.Length) return;

                bool isSof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                if (isSof && seg.Length >= 6)
                {
                    Kind = ImageKind.Jpeg;
                    Height = (seg[1] << 8) | seg[2];
                    Width = (seg[3] << 8) | seg[4];
                    Components = seg[5];
                    if (iccChunks.Count > 0)
                    {
                        var ms = new MemoryStream();
                        foreach (var c in iccChunks.Values) ms.Write(c, 0, c.Length);
                        IccProfile = ms.ToArray();
                    }
                    return;
                }
                if (marker == 0xE1 && seg.Length > 14 && seg[0] == 'E' && seg[1] == 'x' && seg[2] == 'i' && seg[3] == 'f')
                {
                    Orientation = ReadExifOrientation(seg, 6);
                }
                else if (marker == 0xE2 && seg.Length > 14 && System.Text.Encoding.ASCII.GetString(seg, 0, 11) == "ICC_PROFILE")
                {
                    iccChunks[seg[12]] = seg.AsSpan(14).ToArray();
                }
            }
        }

        private static int ReadExifOrientation(byte[] d, int tiff)
        {
            try
            {
                bool le = d[tiff] == 'I';
                int U16(int o) => le ? d[o] | (d[o + 1] << 8) : (d[o] << 8) | d[o + 1];
                int U32(int o) => le ? d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24)
                                     : (d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3];
                int ifd = tiff + U32(tiff + 4);
                int count = U16(ifd);
                for (int i = 0; i < count; i++)
                {
                    int e = ifd + 2 + i * 12;
                    if (U16(e) == 0x0112) return U16(e + 8);
                }
            }
            catch (IndexOutOfRangeException)
            {
                // Malformed EXIF: treat as unknown orientation so the image is skipped.
                return 0;
            }
            return 1;
        }

        private static int BigEndian(byte[] d, int o) => (d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3];
    }
}
