using System;
using System.IO;
using System.Linq;

namespace DwsImageSync.Tests
{
    internal static class UnitTests
    {
        public static void FileNameParsing()
        {
            ParsedImageName p = ImageFileName.Parse("00402XG270032+160093715993-7F18_20261218005828.jpg");
            Assert.True(p.IsValid, "real DWS name is valid");
            Assert.Equal(2, p.Barcodes.Count, "two barcodes split on +");
            Assert.Equal("00402XG270032", p.Barcodes[0], "first barcode");
            Assert.Equal("160093715993-7F18", p.Barcodes[1], "second barcode keeps its dash");
            Assert.Equal(new DateTime(2026, 12, 18, 0, 58, 28), p.CaptureTime.Value, "capture time");
            Assert.Equal(".jpg", p.Extension, "extension");

            p = ImageFileName.Parse("TUI8001467529_20261218010006_0123456789abcdef0123456789abcdef.JPG");
            Assert.True(p.IsValid && p.Barcodes.Single() == "TUI8001467529", "FTP duplicate GUID suffix is ignored");
            Assert.Equal(".jpg", p.Extension, "extension lower-cased");

            p = ImageFileName.Parse("NOREAD_20261218010006.jpg");
            Assert.True(p.IsValid && p.IsNoRead && p.Barcodes.Count == 0, "NOREAD detected");

            p = ImageFileName.Parse("A_B_20261218010006.png");
            Assert.True(p.IsValid && p.Barcodes.Single() == "A_B", "underscore inside barcode kept");

            Assert.True(!ImageFileName.Parse("random.jpg").IsValid, "name without timestamp is invalid");
            Assert.True(!ImageFileName.Parse("X_20261332010006.jpg").IsValid, "impossible date is invalid");
        }

        public static void ImageIntegrityChecks()
        {
            string dir = TempDir();
            try
            {
                string ok = Path.Combine(dir, "ok.jpg"), cut = Path.Combine(dir, "cut.jpg"), png = Path.Combine(dir, "ok.png"),
                    pngCut = Path.Combine(dir, "cut.png"), empty = Path.Combine(dir, "empty.jpg"), txt = Path.Combine(dir, "x.jpg");
                Images.WriteJpeg(ok);
                Images.WriteJpeg(cut, truncated: true);
                Images.WritePng(png);
                Images.WritePng(pngCut, truncated: true);
                File.WriteAllBytes(empty, new byte[0]);
                File.WriteAllText(txt, "this is not an image at all");
                Assert.Equal(ImageCheckResult.Ok, ImageIntegrity.Check(ok), "complete jpeg");
                Assert.Equal(ImageCheckResult.Truncated, ImageIntegrity.Check(cut), "jpeg without FFD9");
                Assert.Equal(ImageCheckResult.Ok, ImageIntegrity.Check(png), "complete png");
                Assert.Equal(ImageCheckResult.Truncated, ImageIntegrity.Check(pngCut), "png without IEND");
                Assert.Equal(ImageCheckResult.Empty, ImageIntegrity.Check(empty), "empty file");
                Assert.Equal(ImageCheckResult.UnknownFormat, ImageIntegrity.Check(txt), "text file");

                byte[] padded = File.ReadAllBytes(ok).Concat(new byte[10]).ToArray();
                File.WriteAllBytes(ok, padded);
                Assert.Equal(ImageCheckResult.Ok, ImageIntegrity.Check(ok), "zero padding after FFD9 accepted");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        /// <summary>samples\DWS-Images\192.168.100.30\2026-12-18 in the repo (not committed), found from the test exe upwards.</summary>
        private static string FindSampleFolder()
        {
            for (DirectoryInfo dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null; dir = dir.Parent)
            {
                string candidate = Path.Combine(dir.FullName, "samples", "DWS-Images", "192.168.100.30", "2026-12-18");
                if (Directory.Exists(candidate)) return candidate;
            }
            return string.Empty;
        }

        /// <summary>The 9 real images from SND1 (if present on this machine): one was cut during FTP.</summary>
        public static void RealDwsSamples()
        {
            string folder = Environment.GetEnvironmentVariable("DWS_SAMPLE_DIR") ?? FindSampleFolder();
            if (!Directory.Exists(folder))
            {
                Console.WriteLine("        (skipped: sample folder not found)");
                return;
            }
            string[] files = Directory.GetFiles(folder, "*.jpg");
            Assert.True(files.All(f => ImageFileName.Parse(Path.GetFileName(f)).IsValid), "all sample names parse");
            string[] truncated = files.Where(f => ImageIntegrity.Check(f) != ImageCheckResult.Ok).Select(Path.GetFileName).ToArray();
            Console.WriteLine("        " + files.Length + " samples, not complete: " + (truncated.Length == 0 ? "none" : string.Join(", ", truncated)));
            if (files.Length == 9)
                Assert.True(truncated.SequenceEqual(new[] { "00402XG270032+160093715993-7F18_20261218005828.jpg" }), "only the known cut sample is flagged");
        }

        public static void ObjectKeys()
        {
            var day = new DateTime(2026, 12, 18);
            string name = "00402XG270032+160093715993-7F18_20261218005828.jpg";
            Assert.Equal("DWSA1/2026/12/18/9876_00402XG270032_160093715993-7F18_20261218005828.jpg",
                ObjectKeyBuilder.Build("", MatchKind.Matched, "DWSA1", day, 9876, name), "matched key");
            Assert.Equal("DWSA1/2026/12/18/160093715993-7F18.jpg",
                ObjectKeyBuilder.BuildForBarcode("", "DWSA1", day, "160093715993-7F18", 1, name), "named after the barcode");
            Assert.Equal("kv2/DWSA1/2026/12/18/154479669217_2.png",
                ObjectKeyBuilder.BuildForBarcode("kv2", "DWSA1", day, " 154479669217 ", 2, "x.PNG"), "second image numbered, extension kept");
            Assert.Equal("kv2/unmatched/DWSA1/2026/12/18/NOREAD_20261218005828.jpg",
                ObjectKeyBuilder.Build("/kv2/", MatchKind.Unmatched, "DWSA1", day, null, "NOREAD_20261218005828.jpg"), "unmatched key with prefix");
            Assert.True(ObjectKeyBuilder.Build("", MatchKind.Corrupt, "DWSA1", day, null, name).StartsWith("corrupt/DWSA1/2026/12/18/"), "corrupt key");
            Assert.Equal("https://s3-north1.viettelidc.com.vn/kv2-images-test/DWSA1/2026/12/18/a.jpg",
                ObjectKeyBuilder.Url("https://s3-north1.viettelidc.com.vn/kv2-images-test/", "DWSA1/2026/12/18/a.jpg"), "url");
            Assert.Equal("a_b_c", ObjectKeyBuilder.Sanitize("a+b c"), "sanitize");

            bool threw = false;
            try { ObjectKeyBuilder.Build("", MatchKind.Pending, "DWSA1", day, null, name); }
            catch (ArgumentException) { threw = true; }
            Assert.True(threw, "pending images have no key");
        }

        public static void WindowsAndBackoff()
        {
            TimeWindow night = TimeWindow.Parse("22:00-06:00");
            Assert.True(night.IsOpen(new DateTime(2026, 1, 1, 23, 0, 0)), "23:00 inside overnight window");
            Assert.True(night.IsOpen(new DateTime(2026, 1, 1, 5, 59, 0)), "05:59 inside overnight window");
            Assert.True(!night.IsOpen(new DateTime(2026, 1, 1, 12, 0, 0)), "12:00 outside overnight window");
            Assert.True(TimeWindow.Parse("").IsOpen(DateTime.Now), "empty window always open");
            TimeWindow w;
            Assert.True(!TimeWindow.TryParse("25:00-01:00", out w), "invalid window rejected");

            Assert.Equal(TimeSpan.FromSeconds(10), Backoff.Delay(1), "first retry 10s");
            Assert.Equal(TimeSpan.FromMinutes(30), Backoff.Delay(50), "retry delay capped at 30 min");
        }

        public static void SettingsFile()
        {
            string path = Path.Combine(TestPaths.RepoRoot, "config", "appsettings.json");
            AppSettings s = AppSettings.Load(path);
            Assert.Equal("kv2-images-test", s.S3.Bucket, "bucket from config");
            Assert.Equal("DWSA1", s.DeviceFor("192.168.100.30").Name, "device mapping");
            Assert.Equal("DWSA2", s.DeviceFor("192.168.100.31").Name, "second DWS mapping");

            s.Devices["192.168.100.31"].Name = "dwsa1";
            bool duplicate = false;
            try { s.Validate(); }
            catch (InvalidOperationException ex) { duplicate = ex.Message.Contains("192.168.100.30, 192.168.100.31"); }
            Assert.True(duplicate, "two IPs with the same device name rejected");
            s.Devices["192.168.100.31"].Name = "DWSA2";
            Assert.Equal("IP-10-0-0-9", s.DeviceFor("10.0.0.9").Name, "unknown device name");
            Assert.Equal("https://s3-north1.viettelidc.com.vn/kv2-images-test", s.S3.LinkBase(), "default link base");
            Assert.True(s.S3.AccessKey == "" && s.S3.SecretKey == "", "committed config carries no S3 key");

            s.S3.AccessKey = "ONLY-ACCESS";
            bool halfKey = false;
            try { s.Validate(); }
            catch (InvalidOperationException ex) { halfKey = ex.Message.Contains("S3.AccessKey and S3.SecretKey"); }
            Assert.True(halfKey, "access key without secret key rejected");
            s.S3.AccessKey = "";

            s.Upload.BackfillWindow = "bad";
            bool threw = false;
            try { s.Validate(); }
            catch (InvalidOperationException) { threw = true; }
            Assert.True(threw, "invalid settings rejected");
        }

        public static void DailyLogFile()
        {
            string dir = TempDir();
            try
            {
                string old = Path.Combine(dir, "DwsImageSync-2000-01-01.txt");
                string other = Path.Combine(dir, "2000-01-01.txt");
                string notes = Path.Combine(dir, "notes.txt");
                foreach (string f in new[] { old, other, notes }) File.WriteAllText(f, "x");

                var log = new FileLog(dir, 30, false);
                log.Info("TEST", "hello");
                string today = log.PathFor(DateTime.Now);
                Assert.Equal("DwsImageSync-" + DateTime.Now.ToString("yyyy-MM-dd") + ".txt", Path.GetFileName(today), "daily .txt name");
                Assert.True(File.ReadAllText(today).Contains("[TEST] hello"), "line written");
                Assert.True(!File.Exists(old), "own log older than retention removed");
                Assert.True(File.Exists(other) && File.Exists(notes), "other files in the folder kept");

                var settings = new AppSettings { BaseDirectory = dir };
                settings.Normalize();
                Assert.Equal(dir.TrimEnd('\\'), settings.ResolvePath(settings.Log.Folder).TrimEnd('\\'), "default log folder = exe/config folder");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        public static void ViettelSecretFile()
        {
            string dir = TempDir();
            try
            {
                string file = Path.Combine(dir, "SecretKey.txt");
                File.WriteAllText(file, "{\"Endpoint\":\"https://s3-north1.viettelidc.com.vn\",\"SecretName\":\"ACCESS123\",\"SecretKey\":\"SECRET456\"}");
                string endpoint;
                S3Credentials c = SecretStore.FromViettelFile(file, out endpoint);
                Assert.Equal("ACCESS123", c.AccessKey, "SecretName is the access key");
                Assert.Equal("SECRET456", c.SecretKey, "secret key");

                string stored = Path.Combine(dir, "s3-secret.dat");
                SecretStore.Save(stored, c);
                Assert.True(!File.ReadAllText(stored).Contains("SECRET456"), "secret is not stored in clear text");
                Assert.Equal("SECRET456", SecretStore.Load(stored).SecretKey, "DPAPI round trip");

                var settings = new AppSettings { BaseDirectory = dir };
                settings.Normalize();
                settings.S3.SecretFile = "s3-secret.dat";
                string source;
                Assert.Equal("ACCESS123", SecretStore.Resolve(settings, out source).AccessKey, "empty json keys -> secret file");
                Assert.True(source.Contains("encrypted"), "source names the secret file");
                settings.S3.AccessKey = "JSONACCESS";
                settings.S3.SecretKey = " JSONSECRET ";
                S3Credentials fromJson = SecretStore.Resolve(settings, out source);
                Assert.True(fromJson.AccessKey == "JSONACCESS" && fromJson.SecretKey == "JSONSECRET", "json keys win, trimmed");
                Assert.True(source.Contains("appsettings.json"), "source names appsettings.json");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        public static string TempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "DwsImageSyncTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    internal static class TestPaths
    {
        public static string RepoRoot
        {
            get
            {
                string dir = AppDomain.CurrentDomain.BaseDirectory;
                while (dir != null && !File.Exists(Path.Combine(dir, "DWS-ImageSync.sln"))) dir = Path.GetDirectoryName(dir);
                if (dir == null) throw new InvalidOperationException("Cannot find DWS-ImageSync.sln above " + AppDomain.CurrentDomain.BaseDirectory);
                return dir;
            }
        }
    }
}
