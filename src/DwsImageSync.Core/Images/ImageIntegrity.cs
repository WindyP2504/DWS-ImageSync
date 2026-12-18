using System;
using System.IO;

namespace DwsImageSync
{
    public enum ImageCheckResult
    {
        Ok,
        Empty,
        Truncated,
        UnknownFormat
    }

    /// <summary>
    /// Cheap completeness check without decoding: JPEG must start with FFD8FF and end with
    /// the FFD9 marker; PNG must have its signature and the IEND chunk at the end.
    /// A JPEG cut during FTP transfer has no FFD9 and shows a grey lower half.
    /// </summary>
    public static class ImageIntegrity
    {
        private const int TailBytes = 64;
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        public static ImageCheckResult Check(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                return Check(stream);
            }
        }

        public static ImageCheckResult Check(Stream stream)
        {
            long length = stream.Length;
            if (length == 0) return ImageCheckResult.Empty;
            if (length < 16) return ImageCheckResult.Truncated;

            var head = new byte[8];
            stream.Position = 0;
            ReadExactly(stream, head, head.Length);

            int tailLength = (int)Math.Min(TailBytes, length);
            var tail = new byte[tailLength];
            stream.Position = length - tailLength;
            ReadExactly(stream, tail, tailLength);

            if (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
                return EndsWithJpegEoi(tail) ? ImageCheckResult.Ok : ImageCheckResult.Truncated;

            if (StartsWith(head, PngSignature))
                return Contains(tail, new byte[] { 0x49, 0x45, 0x4E, 0x44 }) ? ImageCheckResult.Ok : ImageCheckResult.Truncated;

            return ImageCheckResult.UnknownFormat;
        }

        private static bool EndsWithJpegEoi(byte[] tail)
        {
            // Some encoders pad after EOI with zeros; accept FFD9 followed only by 0x00 padding.
            int i = tail.Length - 1;
            while (i >= 0 && tail[i] == 0x00) i--;
            return i >= 1 && tail[i] == 0xD9 && tail[i - 1] == 0xFF;
        }

        private static bool StartsWith(byte[] data, byte[] prefix)
        {
            if (data.Length < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; i++)
                if (data[i] != prefix[i]) return false;
            return true;
        }

        private static bool Contains(byte[] data, byte[] pattern)
        {
            for (int i = 0; i <= data.Length - pattern.Length; i++)
            {
                int j = 0;
                while (j < pattern.Length && data[i + j] == pattern[j]) j++;
                if (j == pattern.Length) return true;
            }
            return false;
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) throw new EndOfStreamException();
                offset += read;
            }
        }

        public static string ContentType(string extension)
        {
            switch ((extension ?? string.Empty).ToLowerInvariant())
            {
                case ".jpg":
                case ".jpeg":
                    return "image/jpeg";
                case ".png":
                    return "image/png";
                case ".bmp":
                    return "image/bmp";
                default:
                    return "application/octet-stream";
            }
        }
    }
}
