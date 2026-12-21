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
            TestBodyBudget();
            TestScope();
            TestConnectionCapacity(Load.Idle);
            TestConnectionCapacity(Load.WebSocket);
            TestConnectionCapacity(Load.Http);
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
                foreach (int code in new[] { 400, 413, 431 })
                {
                    using (var client = new TcpClient("127.0.0.1", url.Port))
                    {
                        Stream s = client.GetStream();
                        s.ReadTimeout = 5000;
                        string header = code == 431 ? "X-Example: " + new string('a', 33500) :
                            code == 413 ? "Content-Length: 16777217" : "Content-Length: 1\r\nContent-Length: 1";
                        WireHttp.Write(s, "POST " + url.AbsolutePath + "/responses HTTP/1.1\r\nHost: " +
                            url.Authority + "\r\n" + header + "\r\n\r\n" + new string('x', 8192));
                        Check(Headers(s).StartsWith("HTTP/1.1 " + code + " ") && s.ReadByte() < 0,
                            "return a clear error and EOF with unread body " + code);
                    }
                }
                Check(relay.Health.Summary.Contains("431") && !relay.Health.Summary.Contains(url.AbsolutePath)
                    && relay.Health.RecentLimit == null, "sanitized rejection diagnostics");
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

        private static void TestBodyBudget()
        {
            var fake = new TcpListener(IPAddress.Loopback, 0);
            fake.Start();
            try
            {
                // Exercise the aggregate limit with small requests. Leave one byte
                // available so the second chunk must fail after reserving the first.
                using (var relay = new WireProxy("http://127.0.0.1:" + ((IPEndPoint)fake.LocalEndpoint).Port +
                    "/v1", true, 8))
                {
                    relay.Start();
                    var url = new Uri(relay.LocalBase + "/responses");
                    string start = "POST " + url.AbsolutePath + " HTTP/1.1\r\nHost: " + url.Authority + "\r\n";
                    using (var held = new TcpClient("127.0.0.1", url.Port))
                    {
                        Stream input = held.GetStream();
                        input.ReadTimeout = 5000;
                        WireHttp.Write(input, start + "Content-Length: 7\r\nExpect: 100-continue\r\n\r\n");
                        Check(Headers(input).StartsWith("HTTP/1.1 100 "), "reserve before continue");
                        foreach (string message in new[] {
                            "Content-Length: 2\r\nExpect: 100-continue\r\n\r\n",
                            "Transfer-Encoding: chunked\r\n\r\n1\r\na\r\n1\r\n" })
                        using (var client = new TcpClient("127.0.0.1", url.Port))
                        {
                            Stream local = client.GetStream();
                            local.ReadTimeout = 5000;
                            WireHttp.Write(local, start + message);
                            string reply = Headers(local);
                            Check(reply.StartsWith("HTTP/1.1 503 ") && reply.Contains("Retry-After: 1") &&
                                relay.Health.RecentLimit == "503 HTTP 请求体缓冲区已满" && !fake.Pending(),
                                "reject excess payload before reading it");
                        }
                    }
                    Check(SpinWait.SpinUntil(() => relay.Active == 0, 5000), "release partial uploads");
                    foreach (string message in new[] {
                        "Transfer-Encoding: chunked\r\n\r\n4\r\n1234\r\n4\r\n5678\r\n0\r\n\r\n",
                        "Content-Length: 8\r\n\r\n12345678" })
                    using (var client = new TcpClient("127.0.0.1", url.Port))
                    {
                        Stream local = client.GetStream();
                        local.ReadTimeout = 5000;
                        WireHttp.Write(local, start + message);
                        using (var remote = AcceptUpstream(fake))
                        {
                            Stream upstream = remote.GetStream();
                            Check(Headers(upstream).Contains("Content-Length: 8") && Body(upstream, 8) == "12345678",
                                "budget available for exact-size payload");
                            WireHttp.Write(upstream, "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n");
                            Check(Headers(local).StartsWith("HTTP/1.1 204 "), "forward after budget recovery");
                        }
                        Check(SpinWait.SpinUntil(() => relay.Active == 0, 5000), "release completed upload");
                    }
                }
            }
            finally { fake.Stop(); }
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

        private static TcpClient AcceptUpstream(TcpListener fake)
        {
            var accept = fake.AcceptTcpClientAsync();
            Check(accept.Wait(5000), "expected connection to mock upstream");
            var peer = accept.Result;
            peer.ReceiveTimeout = peer.SendTimeout = 5000;
            return peer;
        }

        private enum Load { Idle, WebSocket, Http }

        // Probe a full TCP listener with GET /models. The protocol limits are
        // tested with real upgrade requests and complete POST /responses bodies.
        private static Stream SendProbe(TcpClient client, Uri url, Load load)
        {
            var local = client.GetStream();
            local.ReadTimeout = local.WriteTimeout = 5000;
            string request = load == Load.Http ? "POST " : "GET ";
            request += url.AbsolutePath + (load == Load.Idle ? "/models" : "/responses") +
                " HTTP/1.1\r\nHost: " + url.Authority + "\r\n";
            if (load == Load.WebSocket)
                request += "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\n" +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n";
            else if (load == Load.Http)
                request += "Content-Type: application/json\r\nContent-Length: " + Request.Length + "\r\n\r\n" + Request;
            else request += "\r\n";
            WireHttp.Write(local, request);
            return local;
        }

        private static void CheckUpstream(Stream upstream, Load load)
        {
            string expected = load == Load.Idle ? "GET /v1/models" :
                load == Load.Http ? "POST /v1/responses" : "GET /v1/responses";
            Check(Headers(upstream).StartsWith(expected + " HTTP/1.1"), "forwarded request " + expected);
            if (load == Load.Http)
                Check(Body(upstream, Request.Length) == Request, "forwarded inference body");
        }

        private static void CompleteHttp(Stream upstream, Stream local, Load load)
        {
            string body = load == Load.Http ? Reply : "{\"models\":[]}";
            WireHttp.Write(upstream, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/json\r\n" +
                "Content-Length: " + body.Length + "\r\n\r\n" + body);
            Check(Headers(local).StartsWith("HTTP/1.1 200 ") && Part(local, body.Length) == body &&
                Line(local) == "0", "HTTP response while other connections remain open");
        }

        private static void CheckHttpCapacity(Uri url, TcpListener fake, Load load)
        {
            using (var client = new TcpClient("127.0.0.1", url.Port))
            {
                var local = SendProbe(client, url, load);
                using (var peer = AcceptUpstream(fake))
                {
                    var upstream = peer.GetStream();
                    CheckUpstream(upstream, load);
                    CompleteHttp(upstream, local, load);
                }
            }
        }

        private static void WaitForClients(WireProxy relay, int count)
        {
            Check(SpinWait.SpinUntil(() => relay.Active == count, 5000),
                "expected " + count + " active connections, got " + relay.Active);
        }

        // Exercise both pools on the same listener with all WebSockets upgraded.
        private static void FillRemainingHttpSlots(WireProxy relay, TcpListener fake, Uri url)
        {
            int limit = WireProxy.MaxPerProtocol;
            var clients = new TcpClient[limit];
            var peers = new TcpClient[limit];
            try
            {
                for (int i = 0; i < limit; i++)
                {
                    clients[i] = new TcpClient("127.0.0.1", url.Port);
                    SendProbe(clients[i], url, Load.Http);
                    peers[i] = AcceptUpstream(fake);
                    CheckUpstream(peers[i].GetStream(), Load.Http);
                }
                WaitForClients(relay, WireProxy.MaxClients);
                Check(relay.Capacity.Contains("HTTP " + limit + " / " + limit) &&
                    relay.Capacity.Contains("WebSocket " + limit + " / " + limit), "mixed load counters");
                using (var extra = new TcpClient("127.0.0.1", url.Port))
                    Check(Headers(SendProbe(extra, url, Load.Http)).StartsWith("HTTP/1.1 503 ") &&
                        relay.Health.RecentLimit == "503 本机连接已满" && !fake.Pending(), "mixed load limit");
                for (int i = 0; i < limit; i++)
                    CompleteHttp(peers[i].GetStream(), clients[i].GetStream(), Load.Http);
                WaitForClients(relay, limit);
            }
            finally
            {
                foreach (var client in clients) if (client != null) client.Close();
                foreach (var peer in peers) if (peer != null) peer.Close();
            }
        }

        private static void TestConnectionCapacity(Load load)
        {
            var fake = new TcpListener(IPAddress.Loopback, 0);
            int limit = load == Load.Idle ? WireProxy.MaxClients : WireProxy.MaxPerProtocol;
            var clients = new TcpClient[limit];
            var peers = new TcpClient[limit];
            fake.Start();
            try
            {
                using (var relay = new WireProxy("http://127.0.0.1:" + ((IPEndPoint)fake.LocalEndpoint).Port + "/v1", true))
                {
                    relay.Start();
                    var url = new Uri(relay.LocalBase);
                    var probe = load == Load.Idle ? Load.Idle : Load.Http;
                    for (int i = 0; i < limit; i++)
                    {
                        clients[i] = new TcpClient("127.0.0.1", url.Port);
                        if (load != Load.Idle)
                        {
                            var local = SendProbe(clients[i], url, load);
                            // Wait for each request at the upstream, but withhold all
                            // HTTP responses so a smaller HttpClient pool fails here.
                            peers[i] = AcceptUpstream(fake);
                            var upstream = peers[i].GetStream();
                            CheckUpstream(upstream, load);
                            if (load == Load.WebSocket)
                            {
                                WireHttp.Write(upstream, "HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\n" +
                                    "Upgrade: websocket\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n");
                                Check(Headers(local).StartsWith("HTTP/1.1 101 "), "WebSocket upgrade " + i);
                            }
                        }
                        if (i == 15)
                        {
                            // The original listener silently dropped its 17th client.
                            WaitForClients(relay, 16);
                            CheckHttpCapacity(url, fake, probe);
                            WaitForClients(relay, 16);
                        }
                    }
                    WaitForClients(relay, limit);
                    using (var extra = new TcpClient("127.0.0.1", url.Port))
                    {
                        var local = SendProbe(extra, url, load);
                        string reply = Headers(local);
                        Check(reply.StartsWith("HTTP/1.1 503 ") && reply.Contains("Retry-After: 1") &&
                            local.ReadByte() < 0 && !fake.Pending(), "clean " + load + " capacity rejection");
                    }
                    WaitForClients(relay, limit);
                    string reason = load == Load.Idle ? "503 本机连接已满" :
                        load == Load.WebSocket ? "503 WebSocket 连接已满" : "503 HTTP 连接已满";
                    Check(relay.Health.RecentLimit == reason, load + " capacity diagnostic");
                    if (load == Load.WebSocket)
                    {
                        // All WebSocket slots are still occupied. HTTP must be independent.
                        FillRemainingHttpSlots(relay, fake, url);
                        CheckHttpCapacity(url, fake, Load.Http);
                        WaitForClients(relay, limit);
                        return;
                    }

                    if (load == Load.Idle)
                    {
                        Check(relay.Health.Summary.Contains(limit + " / " + limit), "listener peak diagnostic");
                        clients[0].Close();
                    }
                    else CompleteHttp(peers[0].GetStream(), clients[0].GetStream(), load);
                    WaitForClients(relay, limit - 1);
                    CheckHttpCapacity(url, fake, probe);
                    WaitForClients(relay, limit - 1);
                    if (load == Load.Http)
                    {
                        for (int i = 1; i < limit; i++)
                            CompleteHttp(peers[i].GetStream(), clients[i].GetStream(), load);
                        WaitForClients(relay, 0);
                    }
                }
            }
            finally
            {
                foreach (var client in clients) if (client != null) client.Close();
                foreach (var peer in peers) if (peer != null) peer.Close();
                fake.Stop();
            }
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
