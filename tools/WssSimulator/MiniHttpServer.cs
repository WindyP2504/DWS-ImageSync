using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DwsImageSync.WssSimulator
{
    internal sealed class HttpRequest
    {
        public string Method { get; set; }
        public string Path { get; set; }
        public Dictionary<string, string> Query { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string Body { get; set; } = "";
        public string RemoteEndPoint { get; set; }
    }

    internal sealed class HttpResponse
    {
        public int Status { get; set; } = 200;
        public string Body { get; set; } = "";
        public string ContentType { get; set; } = "application/json; charset=utf-8";
        /// <summary>Do not answer at all (simulates a WSS timeout).</summary>
        public bool Hang { get; set; }
    }

    /// <summary>
    /// Tiny HTTP/1.1 server on a TcpListener: no admin rights or URL ACL needed (HttpListener needs them).
    /// One request per connection; every answer closes the connection.
    /// </summary>
    internal sealed class MiniHttpServer : IDisposable
    {
        private readonly TcpListener listener;
        private readonly Func<HttpRequest, HttpResponse> handler;
        private readonly CancellationTokenSource stop = new CancellationTokenSource();

        public MiniHttpServer(IPAddress address, int port, Func<HttpRequest, HttpResponse> handler)
        {
            listener = new TcpListener(address, port);
            this.handler = handler;
        }

        public void Start()
        {
            listener.Start();
            Task.Run(AcceptLoop);
        }

        private async Task AcceptLoop()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync().ConfigureAwait(false); }
                catch (ObjectDisposedException) { return; }
                catch (SocketException) { if (stop.IsCancellationRequested) return; continue; }
                var ignored = Task.Run(() => Handle(client));
            }
        }

        private void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 10000;
                    NetworkStream stream = client.GetStream();
                    HttpRequest request = Read(stream);
                    if (request == null) return;
                    request.RemoteEndPoint = Convert.ToString(client.Client.RemoteEndPoint);
                    HttpResponse response;
                    try { response = handler(request); }
                    catch (Exception ex) { response = new HttpResponse { Status = 500, Body = "{\"flag\":\"0\",\"msg\":\"simulator error: " + ex.Message.Replace("\"", "'") + "\"}" }; }
                    if (response.Hang)
                    {
                        stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(60));
                        return;
                    }
                    byte[] body = Encoding.UTF8.GetBytes(response.Body ?? "");
                    string head = "HTTP/1.1 " + response.Status + " " + Reason(response.Status) + "\r\n" +
                                  "Content-Type: " + response.ContentType + "\r\n" +
                                  "Content-Length: " + body.Length + "\r\n" +
                                  "Connection: close\r\n\r\n";
                    byte[] headBytes = Encoding.ASCII.GetBytes(head);
                    stream.Write(headBytes, 0, headBytes.Length);
                    stream.Write(body, 0, body.Length);
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
            }
        }

        private static HttpRequest Read(NetworkStream stream)
        {
            var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int n = stream.Read(chunk, 0, chunk.Length);
                if (n <= 0) return null;
                buffer.Write(chunk, 0, n);
                headerEnd = IndexOfHeaderEnd(buffer.GetBuffer(), (int)buffer.Length);
                if (buffer.Length > 1024 * 1024) return null;
            }

            byte[] all = buffer.ToArray();
            string head = Encoding.ASCII.GetString(all, 0, headerEnd);
            string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length < 2) return null;

            var request = new HttpRequest { Method = first[0].ToUpperInvariant() };
            string target = first[1];
            int q = target.IndexOf('?');
            request.Path = q < 0 ? target : target.Substring(0, q);
            if (q >= 0)
            {
                foreach (string pair in target.Substring(q + 1).Split('&'))
                {
                    if (pair.Length == 0) continue;
                    int eq = pair.IndexOf('=');
                    string key = Uri.UnescapeDataString((eq < 0 ? pair : pair.Substring(0, eq)).Replace('+', ' '));
                    string value = eq < 0 ? "" : Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' '));
                    request.Query[key] = value;
                }
            }
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) request.Headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }

            int length;
            string lengthText;
            if (request.Headers.TryGetValue("Content-Length", out lengthText) && int.TryParse(lengthText, out length) && length > 0)
            {
                int bodyStart = headerEnd + 4;
                var body = new MemoryStream();
                body.Write(all, bodyStart, all.Length - bodyStart);
                while (body.Length < length)
                {
                    int n = stream.Read(chunk, 0, chunk.Length);
                    if (n <= 0) break;
                    body.Write(chunk, 0, n);
                }
                request.Body = Encoding.UTF8.GetString(body.ToArray(), 0, (int)Math.Min(length, body.Length));
            }
            return request;
        }

        private static int IndexOfHeaderEnd(byte[] data, int length)
        {
            for (int i = 3; i < length; i++)
                if (data[i - 3] == '\r' && data[i - 2] == '\n' && data[i - 1] == '\r' && data[i] == '\n') return i - 3;
            return -1;
        }

        private static string Reason(int status)
        {
            switch (status)
            {
                case 200: return "OK";
                case 400: return "Bad Request";
                case 404: return "Not Found";
                case 500: return "Internal Server Error";
                default: return "Status";
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
        }
    }
}
