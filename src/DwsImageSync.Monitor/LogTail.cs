using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DwsImageSync.Monitor
{
    /// <summary>Reads the end of today's DwsImageSync-yyyy-MM-dd.txt without blocking the writer.</summary>
    public static class LogTail
    {
        public static string PathFor(string folder, DateTime day)
        {
            return Path.Combine(folder, FileLog.FilePrefix + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + FileLog.FileExtension);
        }

        public static string[] Read(string path, int maxLines, int maxBytes = 256 * 1024)
        {
            if (!File.Exists(path)) return new string[0];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Math.Max(0, stream.Length - maxBytes);
                stream.Seek(start, SeekOrigin.Begin);
                var buffer = new byte[stream.Length - start];
                int read = 0;
                while (read < buffer.Length)
                {
                    int n = stream.Read(buffer, read, buffer.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                string text = Encoding.UTF8.GetString(buffer, 0, read);
                string[] lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                // The first line may be cut when reading from the middle of the file.
                var useful = (start > 0 ? lines.Skip(1) : lines).Where(l => l.Length > 0).ToArray();
                return useful.Length <= maxLines ? useful : useful.Skip(useful.Length - maxLines).ToArray();
            }
        }
    }
}
