using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DwsImageSync.WssSimulator
{
    /// <summary>
    /// Local stand-in for WSS:
    ///  API-1 GET  /wss/api/v1/chute/parcel/destination?parcel_code=B1|B2&...  → one code and its way
    ///  API-2 POST /wss/api/v1/parcel/measurement {parcel_code, measurement_time_in_ms, weight, height, width, length, urls}
    /// Like the real WSS, API-1 keeps only the code it returns: the one that has a chute, or one
    /// of the scanned codes when none has. API-2 checks that parcel_code is such a kept code.
    /// </summary>
    internal sealed class WssService
    {
        public const string DestinationPath = "/wss/api/v1/chute/parcel/destination";
        public const string MeasurementPath = "/wss/api/v1/parcel/measurement";
        private const string MeasurementAlias = "/wss/api/v1/chute/parcel/measurement"; // path used by the old simulator

        private static readonly string[] Api2Fields = { "parcel_code", "measurement_time_in_ms", "weight", "height", "width", "length", "urls" };

        private readonly SimConfig config;
        private readonly object sync = new object();
        private readonly Dictionary<string, Kept> kept = new Dictionary<string, Kept>(StringComparer.Ordinal);
        private int api1Count, api2Count, api2Problems;

        private sealed class Kept
        {
            public string Barcode;
            public string Way;
            public string Query;
            public bool HasChute;
            public DateTime At;
        }

        public WssService(SimConfig config)
        {
            this.config = config;
            LoadDecisions();
        }

        public HttpResponse Handle(HttpRequest request)
        {
            if (request.Method == "GET" && request.Path == DestinationPath) return Destination(request);
            if (request.Method == "POST" && (request.Path == MeasurementPath || request.Path == MeasurementAlias)) return Measurement(request);
            if (request.Method == "GET" && request.Path == "/health") return Json(new JObject { ["status"] = "ok", ["service"] = "WSS simulator" });
            if (request.Method == "GET" && request.Path == "/stats") return Json(Stats());
            Console.WriteLine(Stamp() + " 404 " + request.Method + " " + request.Path);
            return new HttpResponse { Status = 404, Body = "{\"flag\":\"0\",\"msg\":\"not found\"}" };
        }

        // ------------------------------------------------------------------ API-1

        private HttpResponse Destination(HttpRequest request)
        {
            string query;
            request.Query.TryGetValue("parcel_code", out query);
            query = query ?? "";
            List<string> codes = query.Split('|').Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
            if (codes.Count == 0)
                return Json(new JObject { ["flag"] = "0", ["msg"] = "parcel_code is required", ["dest"] = new JArray() });

            string barcode = null, way = null;
            foreach (string code in codes)
            {
                RouteRule rule = config.Routes.FirstOrDefault(r => r.IsMatch(code));
                if (rule != null)
                {
                    barcode = code;
                    way = rule.Way;
                    break;
                }
            }
            bool hasChute = barcode != null;
            if (!hasChute)
            {
                barcode = string.Equals(config.NoRouteBarcode, "First", StringComparison.OrdinalIgnoreCase) ? codes[0] : codes[codes.Count - 1];
                way = config.NoRouteWay;
            }

            var decision = new Kept { Barcode = barcode, Way = way, Query = query, HasChute = hasChute, At = DateTime.Now };
            lock (sync)
            {
                kept[barcode] = decision;
                api1Count++;
                File.AppendAllText(config.DataPath("api1-destination.jsonl"),
                    JsonConvert.SerializeObject(new
                    {
                        at = decision.At,
                        query,
                        device_type = Get(request, "device_type"),
                        device_id = Get(request, "device_id"),
                        scanner_type = Get(request, "scanner_type"),
                        kept = barcode,
                        way,
                        has_chute = hasChute
                    }) + Environment.NewLine);
            }

            Console.ForegroundColor = hasChute ? ConsoleColor.Green : ConsoleColor.Yellow;
            Console.WriteLine(Stamp() + " API-1 " + query + " → keep " + barcode + " way " + way + (hasChute ? "" : " (no chute)"));
            Console.ResetColor();

            return Json(new JObject
            {
                ["flag"] = "1",
                ["msg"] = null,
                ["dest"] = new JArray(new JObject { ["parcel_code"] = barcode, ["way"] = way })
            });
        }

        // ------------------------------------------------------------------ API-2

        private HttpResponse Measurement(HttpRequest request)
        {
            var problems = new List<string>();
            var notes = new List<string>();
            JObject body = null;
            try { body = JToken.Parse(request.Body ?? "") as JObject; }
            catch (JsonException ex) { problems.Add("body is not JSON: " + ex.Message); }
            if (body == null && problems.Count == 0) problems.Add("body is not a JSON object");

            string parcel = null;
            Kept decision = null;
            if (body != null)
            {
                string contentType;
                if (!request.Headers.TryGetValue("Content-Type", out contentType) || contentType.IndexOf("application/json", StringComparison.OrdinalIgnoreCase) < 0)
                    problems.Add("Content-Type is not application/json");

                JToken code = body["parcel_code"];
                if (code == null || code.Type != JTokenType.String || ((string)code).Trim().Length == 0) problems.Add("parcel_code missing or not a string");
                else parcel = (string)code;

                JToken time = body["measurement_time_in_ms"];
                if (time == null || time.Type != JTokenType.Integer) problems.Add("measurement_time_in_ms missing or not an integer");
                else
                {
                    long ms = (long)time;
                    DateTime local = DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime;
                    if (local.Year < 2020 || local > DateTime.Now.AddHours(1)) problems.Add("measurement_time_in_ms out of range: " + local.ToString("yyyy-MM-dd HH:mm:ss"));
                    else notes.Add("measured " + local.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                }

                foreach (string field in new[] { "weight", "height", "width", "length" })
                {
                    JToken value = body[field];
                    if (value == null || (value.Type != JTokenType.Integer && value.Type != JTokenType.Float)) problems.Add(field + " missing or not a number");
                    else if ((double)value < 0) problems.Add(field + " is negative");
                    else if ((double)value == 0) notes.Add(field + " is 0");
                }

                JArray urls = body["urls"] as JArray;
                if (urls == null) problems.Add("urls missing or not a list");
                else
                {
                    if (urls.Count == 0) problems.Add("urls is empty");
                    foreach (JToken url in urls)
                    {
                        Uri uri;
                        if (url.Type != JTokenType.String || !Uri.TryCreate((string)url, UriKind.Absolute, out uri) ||
                            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                            problems.Add("not an http(s) URL: " + url);
                    }
                    notes.Add(urls.Count + " url(s)");
                }

                foreach (JProperty extra in body.Properties().Where(p => !Api2Fields.Contains(p.Name)))
                    notes.Add("extra field " + extra.Name);

                if (parcel != null)
                {
                    lock (sync) kept.TryGetValue(parcel, out decision);
                    if (decision == null) problems.Add("parcel_code " + parcel + " was never returned by API-1 (WSS does not know it)");
                    else if (!decision.HasChute) notes.Add("API-1 gave this parcel no chute");
                }
            }

            bool rejectUnknown = config.RejectUnknownParcel && parcel != null && decision == null;
            lock (sync)
            {
                api2Count++;
                if (problems.Count > 0) api2Problems++;
                File.AppendAllText(config.DataPath("api2-measurement.jsonl"),
                    JsonConvert.SerializeObject(new
                    {
                        at = DateTime.Now,
                        path = request.Path,
                        ok = problems.Count == 0,
                        problems,
                        notes,
                        known_from_api1 = decision != null,
                        api1_way = decision == null ? null : decision.Way,
                        body = (JToken)body ?? request.Body
                    }) + Environment.NewLine);
            }

            Console.ForegroundColor = problems.Count == 0 ? ConsoleColor.Cyan : ConsoleColor.Red;
            Console.WriteLine(Stamp() + " API-2 " + (parcel ?? "?") + " " + (problems.Count == 0 ? "OK" : "PROBLEM") + " | " +
                              string.Join("; ", problems.Concat(notes)));
            Console.ResetColor();

            switch ((config.Api2Mode ?? "Ok").ToLowerInvariant())
            {
                case "timeout":
                    return new HttpResponse { Hang = true };
                case "http500":
                    return new HttpResponse { Status = 500, Body = "{\"flag\":\"0\",\"msg\":\"simulated HTTP 500\"}" };
                case "flag0":
                    return Json(new JObject { ["flag"] = "0", ["msg"] = "simulated rejection" });
            }
            if (rejectUnknown || (body == null))
                return Json(new JObject { ["flag"] = "0", ["msg"] = string.Join("; ", problems) });
            return Json(new JObject { ["flag"] = "1", ["msg"] = problems.Count == 0 ? "Accepted" : "Accepted with problems: " + string.Join("; ", problems) });
        }

        // ------------------------------------------------------------------ helpers

        private JObject Stats()
        {
            lock (sync)
            {
                return new JObject
                {
                    ["api1_requests"] = api1Count,
                    ["kept_parcels"] = kept.Count,
                    ["api2_requests"] = api2Count,
                    ["api2_with_problems"] = api2Problems
                };
            }
        }

        private void LoadDecisions()
        {
            string path = config.DataPath("api1-destination.jsonl");
            if (!File.Exists(path)) return;
            foreach (string line in File.ReadAllLines(path))
            {
                try
                {
                    JObject o = JObject.Parse(line);
                    var d = new Kept
                    {
                        Barcode = (string)o["kept"], Way = (string)o["way"], Query = (string)o["query"],
                        HasChute = (bool?)o["has_chute"] ?? false, At = (DateTime?)o["at"] ?? DateTime.MinValue
                    };
                    if (!string.IsNullOrEmpty(d.Barcode)) kept[d.Barcode] = d;
                }
                catch (JsonException)
                {
                }
            }
            if (kept.Count > 0) Console.WriteLine("Loaded " + kept.Count + " parcel(s) kept by earlier API-1 calls from " + path);
        }

        private static string Get(HttpRequest request, string key)
        {
            string value;
            return request.Query.TryGetValue(key, out value) ? value : null;
        }

        private static HttpResponse Json(JObject body)
        {
            return new HttpResponse { Body = body.ToString(Formatting.None) };
        }

        private static string Stamp()
        {
            return DateTime.Now.ToString("HH:mm:ss.fff");
        }
    }
}
