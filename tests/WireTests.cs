using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace CodexRoutes
{
    internal static class WireTests
    {
        private const string Request = "{\"model\":\"demo\",\"reasoning\":{\"effort\":\"high\"},\"input\":\"private input\"}";
        private const string Reply = "{\"id\":\"resp_one\",\"model\":\"other\",\"service_tier\":\"default\"," +
            "\"output\":[{\"text\":\"private output\"}],\"usage\":{\"input_tokens\":10,\"output_tokens\":5," +
            "\"total_tokens\":15,\"output_tokens_details\":{\"reasoning_tokens\":3}}}";
        private static void Check(bool test, string message)
        {
            if (!test) throw new Exception("WireTests: " + message);
        }

        public static void Run()
        {
            TestScope();
            TestPairing();
            TestUntrustedCertificate();
            foreach (string mode in new[] { "json", "sse", "redirect", "error" }) TestExchange(mode);
            TestHistory();
        }

        // An ephemeral, untrusted server certificate. Nothing is installed in
        // the trust store. Neither transport may send HTTP data over this link.
        private static void TestUntrustedCertificate()
        {
            using (var rsa = new RSACng(2048))
            {
                var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var names = new SubjectAlternativeNameBuilder();
                names.AddIpAddress(IPAddress.Loopback);
                request.CertificateExtensions.Add(names.Build());
                // Windows Schannel needs a key container for its server handle.
                // Reimport without PersistKeySet and dispose immediately after the test.
                using (var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1)))
                using (var cert = new X509Certificate2(generated.Export(X509ContentType.Pfx)))
                {
                    foreach (var websocket in new[] { false, true })
                    {
                        var fake = new TcpListener(IPAddress.Loopback, 0);
                        fake.Start();
                        try
                        {
                            using (var proxy = new WireProxy("https://127.0.0.1:" + ((IPEndPoint)fake.LocalEndpoint).Port + "/v1"))
                            {
                                proxy.Start();
                                Uri local = new Uri(proxy.LocalBase + "/responses");
                                using (var client = new TcpClient("127.0.0.1", local.Port))
                                {
                                    var s = client.GetStream();
                                    s.ReadTimeout = 5000;
                                    WireHttp.Write(s, (websocket ? "GET " : "POST ") + local.AbsolutePath +
                                        " HTTP/1.1\r\nHost: " + local.Authority + "\r\n" + (websocket ?
                                        "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\n" +
                                        "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n" : "Content-Length: 2\r\n\r\n{}"));
                                    var accept = fake.AcceptTcpClientAsync();
                                    Check(accept.Wait(5000), "TLS connection");
                                    using (var remote = accept.Result)
                                    using (var tls = new SslStream(remote.GetStream()))
                                    {
                                        tls.ReadTimeout = 5000;
                                        tls.AuthenticateAsServer(cert, false, SslProtocols.Tls12, false);
                                        Check(tls.SslProtocol == SslProtocols.Tls12, "TLS 1.2 handshake");
                                        try { Check(tls.ReadByte() < 0, "data sent to untrusted server"); }
                                        catch (IOException) { } // TLS alert from the client.
                                    }
                                    fake.Stop();
                                    Check(Line(s).Contains("502"), "reject untrusted upstream " + (websocket ? "WS" : "HTTP"));
                                }
                            }
                        }
                        finally { fake.Stop(); }
                    }
                }
            }
        }

        private static void TestScope()
        {
            foreach (string bad in new[] { "", "ftp://host", "http://127.0.0.1", "http://host",
                "https://user:password@host", "https://host/token?a=x", "https://host/#key",
                "https://host/v1/responses", "https://host/a/../b", "https://host:99999" })
            {
                try { using (new WireProxy(bad)) { } }
                catch (ArgumentException) { continue; }
                throw new Exception("WireTests: invalid base accepted");
            }
            using (var relay = new WireProxy("https://api.example.com/v1/"))
            {
                Check(!relay.Running && relay.LocalBase == null, "opt-in");
                relay.Start();
                var url = new Uri(relay.LocalBase);
                Check(url.Host == "127.0.0.1" && url.AbsolutePath.Length >= 33, "private listener");
                foreach (string test in new[] { "POST /responses", "POST " + url.AbsolutePath + "/unknown",
                    "CONNECT example.com:443", "POST " + url.AbsolutePath + "/responses?to=elsewhere",
                    "POST https://example.com", "POST " + url.AbsolutePath + "/responses" })
                using (var local = new TcpClient("127.0.0.1", url.Port))
                {
                    Stream s = local.GetStream();
                    s.ReadTimeout = 4000;
                    string origin = test == "POST " + url.AbsolutePath + "/responses" ? "Origin: https://example.com\r\n" : "";
                    WireHttp.Write(s, test + " HTTP/1.1\r\nHost: " + url.Authority + "\r\n" + origin + "\r\n");
                    Check(Line(s).Contains("403"), "blocked local request");
                }
                Check(relay.Snapshot().Length == 0, "rejection before forwarding");
            }
            foreach (string extra in new[] { "Host: other\r\n", "Content-Length: 4\r\n",
                "Transfer-Encoding: chunked\r\n", "Content-Length: -1\r\n" })
            {
                string text = "POST /test/responses HTTP/1.1\r\nHost: local\r\nContent-Length: 1\r\n" + extra + "\r\nx";
                try { LocalRequest.Read(new MemoryStream(Encoding.ASCII.GetBytes(text)), "local", "/test"); }
                catch (InvalidDataException) { continue; }
                throw new Exception("WireTests: ambiguous request accepted");
            }
        }

        private static void TestPairing()
        {
            var history = new WireHistory();
            using (var idle = new WireSession(history, true, "/responses")) idle.Handshake(101, "global");
            Check(history.Snapshot().Length == 0, "idle connection");
            using (var s = new WireSession(history, true, "/responses"))
            {
                s.Handshake(101, "connection-only");
                s.Message(true, new WireFields { Type="response.create", Warmup=true }, 4);
                s.Message(false, new WireFields { Type="response.completed", ResponseId="warm" }, 5);
                Check(history.Snapshot().Length == 0, "warmup filtered");
                foreach (string stream in new[] { "one", "two" })
                    s.Message(true, new WireFields { Type="response.create", StreamId=stream, Model=stream }, 10);
                s.Message(false, new WireFields { Type="response.metadata", Model="ambiguous" }, 5);
                Check(history.Snapshot().All(x => x.BodyModel == null && x.HeaderModel == null), "do not guess");
                s.Message(false, new WireFields { Type="response.created", StreamId="two", ResponseId="B" }, 12);
                s.Message(false, new WireFields { Type="response.completed", Model="two", ResponseId="B" }, 5);
                s.Message(false, new WireFields { Type="response.completed", Model="late", ResponseId="B" }, 5);
                s.Message(false, new WireFields { Type="response.metadata", StreamId="one", HeaderModel="three" }, 4);
                s.Message(false, new WireFields { Type="response.completed", Model="one", ResponseId="A" }, 12);
                var rows = history.Snapshot();
                Check(rows.Length == 2 && !rows[0].Different && rows[0].Received == 17 && rows[0].BodyModel == "two"
                    && rows[1].ResponseId == "A" && rows[1].HeaderModel == "three" && rows[1].Different, "multiplex");
                rows[1].RequestModel = "changed";
                Check(history.Snapshot()[1].RequestModel == "one", "detached snapshot");
            }
        }

        private static string Line(Stream s)
        {
            var line = new StringBuilder();
            while (line.Length < 32768)
            {
                int c = s.ReadByte();
                if (c < 0) throw new EndOfStreamException();
                if (c == '\n') return line.ToString().TrimEnd('\r');
                line.Append((char)c);
            }
            throw new InvalidDataException();
        }

        private static string Body(Stream s, int len)
        {
            var bytes = new byte[len];
            for (int n = 0; n < len;)
            {
                int read = s.Read(bytes, n, len - n);
                Check(read > 0, "truncated");
                n += read;
            }
            return Encoding.UTF8.GetString(bytes);
        }

        private static string Headers(Stream s)
        {
            string line, block = "";
            while ((line = Line(s)).Length != 0) block += line + "\n";
            return block;
        }

        private static string Part(Stream s, int expected)
        {
            string data = "";
            while (data.Length < expected)
            {
                int n = Int32.Parse(Line(s), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                Check(n > 0, "missing chunk");
                data += Body(s, n);
                Check(Line(s) == "", "chunk terminator");
            }
            return data;
        }

        private static void TestExchange(string mode)
        {
            var fake = new TcpListener(IPAddress.Loopback, 0);
            fake.Start();
            try
            {
                using (var relay = new WireProxy("http://127.0.0.1:" + ((IPEndPoint)fake.LocalEndpoint).Port + "/v1", true))
                {
                    relay.Start();
                    var url = new Uri(relay.LocalBase + "/responses");
                    using (var client = new TcpClient("127.0.0.1", url.Port))
                    {
                        Stream s = client.GetStream();
                        s.ReadTimeout = 5000;
                        bool sse = mode == "sse";
                        string framing = sse ? "Transfer-Encoding: chunked\r\n\r\n" +
                            Request.Length.ToString("x") + "\r\n" + Request + "\r\n0\r\n\r\n" :
                            "Content-Length: " + Request.Length + "\r\n\r\n" + Request;
                        WireHttp.Write(s, "POST " + url.AbsolutePath + " HTTP/1.1\r\nHost: " + url.Authority +
                            "\r\nAuthorization: Bearer synthetic-only\r\nCookie: private\r\nContent-Type: application/json\r\n" + framing);
                        var accept = fake.AcceptTcpClientAsync();
                        Check(accept.Wait(5000), "local HTTP upstream");
                        using (var endpoint = accept.Result)
                        {
                            Stream upstream = endpoint.GetStream();
                            upstream.ReadTimeout = 5000;
                            string request = Headers(upstream).ToLowerInvariant();
                            Check(request.StartsWith("post /v1/responses http/1.1") && !request.Contains("cookie:") &&
                                request.Contains("authorization: bearer synthetic-only") && Body(upstream, Request.Length) == Request,
                                "preserve request body and configured authentication");
                            if (mode == "redirect")
                            {
                                WireHttp.Write(upstream, "HTTP/1.1 307 Moved\r\nLocation: http://127.0.0.1:" +
                                    ((IPEndPoint)fake.LocalEndpoint).Port + "/other\r\nContent-Length: 0\r\n\r\n");
                                Check(Line(s).Contains("502") && !fake.Pending(), "no redirect");
                                return;
                            }
                            string first = sse ? "data: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_one\"}}\n\n" : "";
                            string last = sse ? "data: {\"type\":\"response.completed\",\"response\":" + Reply + "}\n\n" :
                                mode == "error" ? "{\"error\":{\"message\":\"private error\"}}" : Reply;
                            string code = mode == "error" ? "429" : "200";
                            WireHttp.Write(upstream, "HTTP/1.1 " + code + " Reply\r\nContent-Type: " +
                                (sse ? "text/event-stream; charset=utf-8" : "application/json") + "\r\nContent-Length: " +
                                (first.Length + last.Length) + "\r\nSet-Cookie: hidden\r\nOpenAI-Model: demo\r\n\r\n" + first);
                            string reply = Headers(s).ToLowerInvariant();
                            Check(reply.StartsWith("http/1.1 " + code) && !reply.Contains("set-cookie:") &&
                                reply.Contains("openai-model: demo"), "preserve response metadata");
                            // The upstream has NOT sent the completion yet. A buffering relay would time out.
                            if (sse) Check(Part(s, first.Length) == first, "first event streamed");
                            WireHttp.Write(upstream, last);
                            Check(Part(s, last.Length) == last && Line(s) == "0", "payload integrity");
                            WireRow row = relay.Snapshot().Single();
                            Check(row.Sent == Request.Length && row.Received == first.Length + last.Length &&
                                row.RequestModel == "demo" && row.Effort == "high" && row.FirstMs.HasValue &&
                                row.DurationMs.HasValue && row.HeaderModel == "demo", "measurement");
                            if (mode == "error") Check(row.State == "请求失败" && row.Status == 429, "HTTP error");
                            else Check(row.State == "已完成" && row.BodyModel == "other" && row.Different &&
                                row.Total == 15 && row.Reasoning == 3 && row.Tier == "default" &&
                                row.Transport == (sse ? "SSE" : "HTTP"), "response fields");
                            if (sse) ObserveWithoutLogFiles(relay);
                        }
                    }
                }
            }
            finally { fake.Stop(); }
        }

        private static void ObserveWithoutLogFiles(WireProxy relay)
        {
            string home = Path.GetFullPath(Path.Combine("build", "wire-ui-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(home);
            var panel = new Dashboard(home, null);
            try
            {
                var monitor = new Monitor(home, null);
                WireRow[] records = relay.Snapshot();
                panel.UpdateConnection(records);
                panel.Accept(monitor.Poll(records));
                var rows = (System.Windows.Controls.ListBox)panel.View.FindName("Rows");
                var body = (System.Windows.Controls.TextBlock)panel.View.FindName("BodyModel");
                var status = (System.Windows.Controls.TextBlock)panel.View.FindName("Connection");
                Check(rows.Items.Count == 1 && ((Call)rows.Items[0]).WireOnly && body.Text.Contains("other") &&
                    status.Text.Contains("已收到通信"), "loopback SSE -> monitor -> dashboard without database");
                panel.Accept(monitor.Poll(null));
                Check(rows.Items.Count == 0 && body.Text == "—", "remove communication when listener stops");
            }
            finally
            {
                panel.Shutdown();
                Directory.Delete(home);
            }
        }

        private static void TestHistory()
        {
            var t = DateTime.UtcNow;
            var h = new History();
            var request = new Request { Id=9, Utc=t, Thread="a", Turn="b", Model="demo", Transport="HTTP" };
            var usage = new Usage { Response="resp_12345678", Utc=t.AddSeconds(2), Thread="a", Turn="b", Model="demo" };
            var row = new WireRow { Utc=t, Key=1, ResponseId="diff_12345678", RequestModel="demo",
                BodyModel="other", State="已完成" };
            var requests = new[] { request };
            var uses = new[] { usage };
            h.Add(requests, uses, t, capture:new[] { row });
            Check(h.Items.Count == 2 && h.Items.Single(c => c.Use != null).ServerModel == null &&
                h.Items.Single(c => c.WireOnly).ServerModel == "other", "no suffix matching");
            row.ResponseId = usage.Response;
            h.Add(requests, uses, t, capture:new[] { row });
            Check(h.Items.Single().Different && h.Items.Single().ServerModel == "other", "ID correlation");
            var duplicate = row.Copy();
            duplicate.Key = 2;
            h.Add(requests, uses, t, capture:new[] { row, duplicate });
            Check(h.Items.Single(c => c.Use != null).Wire == null && h.Items.Count(c => c.WireOnly) == 2, "ambiguous ID");
            h.Add(requests, uses, t, capture:new[] { row });
            h.Add(requests, uses, t);
            Check(!h.Items.Single().Different && h.Items.Single().Wire == null, "stopping clears attribution");
        }
    }
}
