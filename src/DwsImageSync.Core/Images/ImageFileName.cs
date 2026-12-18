using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DwsImageSync
{
    public sealed class ParsedImageName
    {
        public bool IsValid { get; set; }
        public bool IsNoRead { get; set; }
        public IReadOnlyList<string> Barcodes { get; set; } = new string[0];
        public DateTime? CaptureTime { get; set; }
        public string Extension { get; set; }
    }

    /// <summary>
    /// Senad DWS image names: &lt;barcode1&gt;[+&lt;barcode2&gt;...]_&lt;yyyyMMddHHmmss&gt;.jpg,
    /// e.g. 00402XG270032+160093715993-7F18_20261218005828.jpg.
    /// WCS-FTP-DWS appends _&lt;32 hex GUID&gt; when the same name already exists.
    /// </summary>
    public static class ImageFileName
    {
        private static readonly Regex Pattern = new Regex(
            @"^(?<codes>.+?)_(?<ts>\d{14})(?:_[0-9a-fA-F]{32})?$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public const int MaxBarcodes = 10;

        public static ParsedImageName Parse(string fileName)
        {
            var result = new ParsedImageName { Extension = (Path.GetExtension(fileName) ?? string.Empty).ToLowerInvariant() };
            string stem = Path.GetFileNameWithoutExtension(fileName) ?? string.Empty;
            Match match = Pattern.Match(stem);
            if (!match.Success) return result;

            DateTime capture;
            if (!DateTime.TryParseExact(match.Groups["ts"].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out capture))
                return result;

            List<string> codes = match.Groups["codes"].Value
                .Split('+')
                .Select(c => c.Trim())
                .Where(c => c.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            result.CaptureTime = capture;
            result.IsNoRead = codes.Count == 0 || codes.Any(c => c.IndexOf("NOREAD", StringComparison.OrdinalIgnoreCase) >= 0);
            result.Barcodes = result.IsNoRead ? new string[0] : codes.Take(MaxBarcodes).ToArray();
            result.IsValid = true;
            return result;
        }
    }
}
