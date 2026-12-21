using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// Standalone framework csc otherwise targets legacy .NET 4.0 networking
// defaults. Use the OS TLS policy without modifying process-wide settings.
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]

namespace CodexRoutes
{
    internal sealed class WireHttp : IDisposable
    {
        private readonly RelayHealth health;
        internal WireHttp(RelayHealth health) { this.health = health; }

        private readonly HttpClient client = new HttpClient(new HttpClientHandler {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            UseDefaultCredentials = false, MaxConnectionsPerServer = WireProxy.MaxPerProtocol,
            AutomaticDecompression = DecompressionMethods.None, SslProtocols = SslProtocols.None
        }) { Timeout = TimeSpan.FromMinutes(3) };

        internal static void Write(Stream s, string text)
        {
            var data = Encoding.ASCII.GetBytes(text);
            s.Write(data, 0, data.Length);
        }

        internal static void Error(Stream s, int code)
        {
            Write(s, "HTTP/1.1 " + code + " Relay error\r\n" + (code == 503 ? "Retry-After: 1\r\n" : "") +
                "Content-Length: 0\r\nConnection: close\r\n\r\n");
        }

        private static WireFields ParseRequest(LocalRequest req)
        {
            string encoding;
            if (req.Body == null || req.Body.Length > WireFields.MaxBytes ||
                (req.Headers.TryGetValue("Content-Encoding", out encoding) && encoding != "identity")) return null;
            try { return WireFields.Parse(new UTF8Encoding(false, true).GetString(req.Body), true); }
            catch (DecoderFallbackException) { return null; }
        }

        private static string Model(HttpHeaders headers)
        {
            IEnumerable<string> values;
            foreach (string name in new[] { "openai-model", "x-openai-model" })
                if (headers.TryGetValues(name, out values)) return WireFields.SafeModel(values.FirstOrDefault());
            return null;
        }

        private static void CopyHeaders(StringBuilder lines, HttpHeaders headers)
        {
            foreach (var h in headers)
            {
                if (!Regex.IsMatch(h.Key, @"\A(?:content-type|content-encoding|retry-after|request-id|x-request-id|x-ratelimit-[a-z0-9-]+|(?:x-)?openai-[a-z0-9-]+|x-codex-[a-z0-9-]+|etag)\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
                foreach (var value in h.Value)
                    if (value.Length < 16384 && value.All(c => c >= 32 && c <= 126))
                        lines.Append(h.Key).Append(": ").Append(value).Append("\r\n");
            }
        }

        // The HttpClient timeout only covers the wait for response headers.
        // Release a stalled response or a cancelled Codex call even during a
        // long pause between SSE events.
        internal void Relay(TcpClient peer, Uri target, LocalRequest req, WireHistory history, CancellationToken stop)
        {
            using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop))
            using (var check = new Timer(_ => {
                try
                {
                    Socket socket = peer.Client;
                    if (socket == null || (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0))
                        lifetime.Cancel();
                }
                catch (ObjectDisposedException) { }
                catch (SocketException) { }
            }, null, 1000, 1000))
                Forward(peer.GetStream(), target, req, history, lifetime);
        }

        private void Forward(Stream local, Uri target, LocalRequest req, WireHistory history, CancellationTokenSource lifetime)
        {
            var stop = lifetime.Token;
            bool sentHeaders = false, models = req.Body == null;
            using (var session = models ? null : new WireSession(history, false, req.Path))
            using (var request = new HttpRequestMessage(models ? HttpMethod.Get : HttpMethod.Post, target))
            {
                try
                {
                    if (!models)
                    {
                        session.Message(true, ParseRequest(req), req.Body.Length);
                        request.Content = new ByteArrayContent(req.Body);
                    }
                    foreach (var header in req.Headers)
                    {
                        if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value) && !models)
                            request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                    req.Headers.Clear();
                    request.Headers.AcceptEncoding.ParseAdd("identity");
                    request.Headers.ExpectContinue = false;
                    using (var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop)
                        .GetAwaiter().GetResult())
                    using (stop.Register(response.Dispose))
                    {
                        if (req.Body != null) Array.Clear(req.Body, 0, req.Body.Length);
                        request.Headers.Clear();
                        lifetime.CancelAfter(TimeSpan.FromMinutes(5));
                        int status = (int)response.StatusCode;
                        if (status >= 300 && status != 304)
                            health.Record(RelayIssue.Http, (models ? "上游模型列表 HTTP " : "上游响应 HTTP ") + status);
                        if (!models) session.Handshake(status, Model(response.Headers));
                        if (status >= 300 && status < 400 && status != 304)
                        {
                            if (!models) session.Fault("已阻止上游重定向，请核对基础地址");
                            Error(local, 502);
                            return;
                        }
                        var lines = new StringBuilder("HTTP/1.1 ").Append(status)
                            .Append(" Response\r\nConnection: close\r\nCache-Control: no-store\r\n");
                        CopyHeaders(lines, response.Headers);
                        bool empty = status == 204 || status == 304 || response.Content == null;
                        if (!empty)
                        {
                            CopyHeaders(lines, response.Content.Headers);
                            lines.Append("Transfer-Encoding: chunked\r\n");
                        }
                        sentHeaders = true;
                        Write(local, lines.Append("\r\n").ToString());
                        if (empty) { if (!models) session.HttpEnd(false); return; }
                        var content = response.Content.Headers;
                        bool sse = content.ContentType != null && String.Equals(content.ContentType.MediaType,
                            "text/event-stream", StringComparison.OrdinalIgnoreCase);
                        WireFeed feed = models || content.ContentEncoding.Any(e => e != "identity") ? null :
                            new WireFeed(sse, f => session.Message(false, f, 0));
                        using (var input = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                        {
                            var buffer = new byte[16384];
                            int count;
                            while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                lifetime.CancelAfter(TimeSpan.FromMinutes(5));
                                if (!models) session.HttpData(count, sse);
                                Write(local, count.ToString("X", CultureInfo.InvariantCulture) + "\r\n");
                                local.Write(buffer, 0, count);
                                Write(local, "\r\n");
                                if (feed != null) feed.Append(buffer, 0, count);
                            }
                            if (feed != null) feed.Finish();
                            if (!models) session.HttpEnd(sse);
                            Write(local, "0\r\n\r\n");
                        }
                    }
                }
                catch (Exception)
                {
                    if (!stop.IsCancellationRequested) health.Record(RelayIssue.Http,
                        sentHeaders ? "HTTP 传输中断" : models ? "模型列表未收到上游响应" : "未收到上游 HTTP 响应");
                    if (!models) session.Fault(stop.IsCancellationRequested ? "已停止转发" : "转发失败，请检查上游地址、证书或网络");
                    if (!sentHeaders && !stop.IsCancellationRequested) Error(local, 502);
                }
                finally
                {
                    req.Headers.Clear();
                    if (req.Body != null) Array.Clear(req.Body, 0, req.Body.Length);
                }
            }
        }

        public void Dispose() { client.Dispose(); }
    }
}
