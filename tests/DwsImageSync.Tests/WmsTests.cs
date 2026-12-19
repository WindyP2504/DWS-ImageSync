using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DwsImageSync.Tests
{
    internal static class WmsTests
    {
        public static void PayloadAndResponse()
        {
            var created = new DateTime(2026, 12, 18, 0, 58, 51, 123, DateTimeKind.Unspecified);
            string json = WssMeasurementClient.BuildJson(new ParcelImagePayload
            {
                Barcode = "160093715993-7F18",
                Weight = 9060, Height = 263, Width = 281, Length = 482,
                MeasurementTime = created,
                Urls = new List<string> { "https://s3/a.jpg", "https://s3/b.jpg" }
            });
            JObject o = JObject.Parse(json);
            Assert.Equal("160093715993-7F18", (string)o["parcel_code"], "parcel_code");
            Assert.Equal(new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Local)).ToUnixTimeMilliseconds(),
                (long)o["measurement_time_in_ms"], "epoch ms of local time");
            Assert.Equal(9060, (int)o["weight"], "weight");
            Assert.Equal(263, (int)o["height"], "height");
            Assert.Equal(281, (int)o["width"], "width");
            Assert.Equal(482, (int)o["length"], "length");
            Assert.Equal(2, ((JArray)o["urls"]).Count, "urls");
            Assert.Equal(7, o.Count, "exactly the 7 API-2 fields");

            JObject empty = JObject.Parse(WssMeasurementClient.BuildJson(new ParcelImagePayload { Barcode = "X" }));
            Assert.Equal(1, (int)empty["weight"], "missing weight sent as 1");
            Assert.True((int)empty["height"] == 1 && (int)empty["width"] == 1 && (int)empty["length"] == 1, "missing sizes sent as 1");
            JObject zero = JObject.Parse(WssMeasurementClient.BuildJson(new ParcelImagePayload { Barcode = "X", Weight = 0, Height = 0, Width = -5, Length = 482 }));
            Assert.True((int)zero["weight"] == 1 && (int)zero["height"] == 1 && (int)zero["width"] == 1 && (int)zero["length"] == 482, "0 or negative size sent as 1, real size kept");
            Assert.Equal(0, ((JArray)empty["urls"]).Count, "urls is an empty list, not null");

            WssMeasurementClient.CheckResponse(200, "{\"flag\":\"1\",\"msg\":\"ok\"}");
            WssMeasurementClient.CheckResponse(200, "{\"flag\":1}");
            WssMeasurementClient.CheckResponse(200, "");
            WssMeasurementClient.CheckResponse(204, "not json");
            Assert.True(Throws<WmsRejectedException>(() => WssMeasurementClient.CheckResponse(200, "{\"flag\":\"0\",\"msg\":\"parcel not found\"}")), "flag 0 rejected");
            Assert.True(Throws<WebException>(() => WssMeasurementClient.CheckResponse(500, "boom")), "HTTP 500 is an error");

            var wms = new WmsSettings();
            Assert.True(wms.IsSkippedBarcode("NO_READ") && wms.IsSkippedBarcode("noread") && wms.IsSkippedBarcode(" "), "no-read codes skipped");
            Assert.True(wms.IsSkippedBarcode("BARCODE_TOO_LONG"), "too-long marker skipped");
            Assert.True(!wms.IsSkippedBarcode("00402XG270032"), "real code sent");
        }

        public static void SettingsValidation()
        {
            AppSettings s = AppSettings.Load(Path.Combine(TestPaths.RepoRoot, "config", "appsettings.json"));
            s.Wms.Mode = "Measurement";
            s.Wms.Url = "";
            Assert.True(Throws<InvalidOperationException>(s.Validate), "Measurement needs a Url");
            s.Wms.Url = "http://172.17.43.36:9800/wss/api/v1/parcel/measurement";
            s.Validate();
            s.Wms.Mode = "Other";
            Assert.True(Throws<InvalidOperationException>(s.Validate), "unknown mode rejected");
            s.Wms.Mode = "None";
            s.Wms.MeasurementTime = "Now";
            Assert.True(Throws<InvalidOperationException>(s.Validate), "unknown time source rejected");
        }

        /// <summary>Real HTTP round trip against a tiny local WSS stand-in.</summary>
        public static void HttpRoundTrip()
        {
            using (var server = new FakeWss())
            {
                var settings = new WmsSettings
                {
                    Mode = "Measurement",
                    Url = server.Url + "wss/api/v1/parcel/measurement",
                    TimeoutSeconds = 2,
                    Headers = new Dictionary<string, string> { { "Cookie", "SERVERID=A" } }
                };
                using (var client = new WssMeasurementClient(settings, new NullLog()))
                {
                    var payload = new ParcelImagePayload { TrackId = 1, Barcode = "ABC", Weight = 100, Urls = new List<string> { "https://s3/x.jpg" } };

                    server.Reply = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\n{\"flag\":\"1\",\"msg\":\"Accepted\"}";
                    client.Send(payload);
                    Assert.True(server.LastRequest.StartsWith("POST /wss/api/v1/parcel/measurement HTTP/1.1"), "POST to the API path");
                    Assert.True(server.LastRequest.IndexOf("Cookie: SERVERID=A", StringComparison.OrdinalIgnoreCase) >= 0, "extra header sent");
                    Assert.True(server.LastRequest.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) >= 0, "JSON content type");
                    Assert.True(server.LastRequest.Contains("\"parcel_code\":\"ABC\"") && server.LastRequest.Contains("\"urls\":[\"https://s3/x.jpg\"]"), "JSON body");

                    server.Reply = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n\r\n{\"flag\":\"0\",\"msg\":\"no parcel\"}";
                    Assert.True(Throws<WmsRejectedException>(() => client.Send(payload)), "flag 0 surfaces as rejection");

                    server.Reply = "HTTP/1.1 503 Service Unavailable\r\n\r\n";
                    Assert.True(Throws<WebException>(() => client.Send(payload)), "HTTP 503 surfaces as error");

                    server.Reply = null; // never answers
                    Assert.True(Throws<TimeoutException>(() => client.Send(payload)), "timeout surfaces as error");
                }
            }
        }

        private static bool Throws<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return true; }
            return false;
        }

        /// <summary>Answers each HTTP request with Reply (raw response text); Reply = null means hang.</summary>
        private sealed class FakeWss : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource stop = new CancellationTokenSource();
            public volatile string Reply;
            public volatile string LastRequest = "";

            public FakeWss()
            {
                listener.Start();
                Task.Run(Loop);
            }

            public string Url
            {
                get { return "http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + "/"; }
            }

            private async Task Loop()
            {
                while (!stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                    catch { return; }
                    var _ = Task.Run(() => Handle(client));
                }
            }

            private void Handle(TcpClient client)
            {
                using (client)
                {
                    NetworkStream stream = client.GetStream();
                    var raw = new StringBuilder();
                    var buffer = new byte[8192];
                    int contentLength = -1, headerEnd = -1;
                    while (headerEnd < 0 || raw.Length < headerEnd + contentLength)
                    {
                        int n = stream.Read(buffer, 0, buffer.Length);
                        if (n <= 0) return;
                        raw.Append(Encoding.UTF8.GetString(buffer, 0, n));
                        string text = raw.ToString();
                        if (headerEnd < 0 && (headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0)
                        {
                            headerEnd += 4;
                            contentLength = 0;
                            foreach (string line in text.Substring(0, headerEnd).Split(new[] { "\r\n" }, StringSplitOptions.None))
                                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                    contentLength = int.Parse(line.Substring(15).Trim());
                        }
                    }
                    LastRequest = raw.ToString();
                    string reply = Reply;
                    if (reply == null)
                    {
                        stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                        return;
                    }
                    if (!reply.Contains("Content-Length"))
                    {
                        int split = reply.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        string body = reply.Substring(split + 4);
                        reply = reply.Substring(0, split) + "\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body) + "\r\nConnection: close\r\n\r\n" + body;
                    }
                    byte[] bytes = Encoding.UTF8.GetBytes(reply);
                    stream.Write(bytes, 0, bytes.Length);
                }
            }

            public void Dispose()
            {
                stop.Cancel();
                listener.Stop();
            }
        }
    }
}
