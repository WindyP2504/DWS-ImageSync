using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace DwsImageSync
{
    /// <summary>One "Root/&lt;DWS IP&gt;/&lt;yyyy-MM-dd&gt;" folder written by WCS-FTP-DWS.</summary>
    public sealed class DayFolder
    {
        public string Path { get; set; }
        public string DwsIp { get; set; }
        public DateTime Date { get; set; }
    }

    public static class ImageFolder
    {
        /// <summary>All day folders, oldest first. Folders that do not follow the layout are ignored.</summary>
        public static List<DayFolder> ListDayFolders(string root)
        {
            var result = new List<DayFolder>();
            if (!Directory.Exists(root)) return result;
            foreach (string ipDir in Directory.EnumerateDirectories(root))
            {
                string ip = System.IO.Path.GetFileName(ipDir);
                foreach (string dayDir in Directory.EnumerateDirectories(ipDir))
                {
                    DateTime date;
                    if (DateTime.TryParseExact(System.IO.Path.GetFileName(dayDir), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out date))
                    {
                        result.Add(new DayFolder { Path = dayDir, DwsIp = ip, Date = date });
                    }
                }
            }
            return result.OrderBy(d => d.Date).ThenBy(d => d.DwsIp, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Complete image files: right extension, not an in-progress ".uploading" temp file.</summary>
        public static IEnumerable<FileInfo> ImageFiles(DayFolder folder, ICollection<string> extensions)
        {
            DirectoryInfo dir = new DirectoryInfo(folder.Path);
            if (!dir.Exists) yield break;
            foreach (FileInfo file in dir.EnumerateFiles())
            {
                string ext = file.Extension.ToLowerInvariant();
                if (ext == ".uploading" || !extensions.Contains(ext)) continue;
                yield return file;
            }
        }
    }
}
