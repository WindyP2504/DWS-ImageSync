using System;
using System.Collections.Generic;

namespace DwsImageSync.Tests
{
    internal static class Program
    {
        private static int Main()
        {
            var tests = new List<KeyValuePair<string, Action>>
            {
                Test("File name parsing", UnitTests.FileNameParsing),
                Test("JPEG/PNG completeness check", UnitTests.ImageIntegrityChecks),
                Test("Real SND1 samples", UnitTests.RealDwsSamples),
                Test("S3 object keys and links", UnitTests.ObjectKeys),
                Test("Backfill window and retry backoff", UnitTests.WindowsAndBackoff),
                Test("appsettings.json", UnitTests.SettingsFile),
                Test("Daily log file next to the exe", UnitTests.DailyLogFile),
                Test("Viettel SecretKey.txt + DPAPI", UnitTests.ViettelSecretFile),
                Test("WSS measurement JSON and response", WmsTests.PayloadAndResponse),
                Test("WSS settings validation", WmsTests.SettingsValidation),
                Test("WSS HTTP round trip (local stand-in)", WmsTests.HttpRoundTrip)
            };

            string reason;
            if (EndToEndTests.SqlAvailable(out reason))
            {
                tests.Add(Test("End to end (temp SQL DB + fake S3)", () =>
                {
                    using (var e2e = new EndToEndTests()) e2e.Run();
                }));
            }
            else
            {
                Console.WriteLine("SKIP  End to end: SQL Server not reachable (" + reason + ")");
            }

            int failed = 0;
            foreach (var test in tests)
            {
                try
                {
                    test.Value();
                    Console.WriteLine("PASS  " + test.Key);
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine("FAIL  " + test.Key + ": " + ex.Message);
                    Console.WriteLine(ex.StackTrace);
                }
            }
            Console.WriteLine(failed == 0 ? "All tests passed." : failed + " test(s) failed.");
            return failed == 0 ? 0 : 1;
        }

        private static KeyValuePair<string, Action> Test(string name, Action body)
        {
            return new KeyValuePair<string, Action>(name, body);
        }
    }
}
