using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace DwsImageSync
{
    /// <summary>
    /// S3 object keys:
    ///   matched:   [prefix/]DWSA1/2026/12/18/&lt;TrackId&gt;_&lt;original name&gt;
    ///   unmatched: [prefix/]unmatched/DWSA1/2026/12/18/&lt;original name&gt;
    ///   corrupt:   [prefix/]corrupt/DWSA1/2026/12/18/&lt;original name&gt;
    /// Characters outside A-Z a-z 0-9 . _ - become '_' so the links need no special encoding
    /// ('+' between barcodes would otherwise be read as a space by some clients).
    /// </summary>
    public static class ObjectKeyBuilder
    {
        private const int MaxNameLength = 200;

        public static string Build(string prefix, MatchKind kind, string deviceName, DateTime day, long? trackId, string fileName)
        {
            var key = new StringBuilder();
            string cleanPrefix = (prefix ?? string.Empty).Trim().Trim('/');
            if (cleanPrefix.Length > 0) key.Append(cleanPrefix).Append('/');
            if (kind == MatchKind.Unmatched) key.Append("unmatched/");
            else if (kind == MatchKind.Corrupt) key.Append("corrupt/");
            else if (kind != MatchKind.Matched) throw new ArgumentException("Image has not been matched yet.", nameof(kind));

            key.Append(Sanitize(deviceName)).Append('/')
               .Append(day.ToString("yyyy'/'MM'/'dd", CultureInfo.InvariantCulture)).Append('/');

            string name = Sanitize(fileName);
            if (kind == MatchKind.Matched)
            {
                if (!trackId.HasValue) throw new ArgumentException("Matched image needs a TrackId.", nameof(trackId));
                name = trackId.Value.ToString(CultureInfo.InvariantCulture) + "_" + name;
            }
            if (name.Length > MaxNameLength)
            {
                // Keep the extension and the end of the name (it holds the timestamp).
                name = name.Substring(name.Length - MaxNameLength);
            }
            key.Append(name);
            return key.ToString();
        }

        public static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "_";
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                bool ok = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-';
                sb.Append(ok ? c : '_');
            }
            string result = sb.ToString().Trim('.');
            return result.Length == 0 ? "_" : result;
        }

        public static string Url(string linkBase, string key)
        {
            return linkBase.TrimEnd('/') + "/" + string.Join("/", key.Split('/').Select(Uri.EscapeDataString));
        }
    }
}
