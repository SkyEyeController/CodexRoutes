using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CodexRoutes
{
    // An explicit provider for a single configured origin. No system proxy,
    // certificate installation, CONNECT, absolute request targets or discovery.
    internal sealed class WireProxy : IDisposable
    {
        // Codex model-provider-info's CHATGPT_CODEX_BASE_URL. This is a
        // selectable default, never an instruction to obtain credentials.
        internal const string ChatGptBase = "https://chatgpt.com/backend-api/codex";
        private readonly Uri upstream;
        private readonly WireHistory history = new WireHistory();
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        private WireHttp http;
        private string prefix, authority;
        private volatile bool running;
        public string LocalBase { get; private set; }
        public bool Running { get { return running; } }
        public int Active { get { lock (clients) return clients.Count; } }

        public WireProxy(string upstream) : this(upstream, false) { }

        // Plain HTTP is only available to the synthetic loopback test harness.
        internal WireProxy(string address, bool test)
        {
            string value = (address ?? "").Trim().TrimEnd('/');
            if (value.Length > 512 || !Regex.IsMatch(value,
                    @"\Ahttps?://[a-zA-Z0-9.-]+(?::[0-9]{1,5})?(?:/[a-zA-Z0-9._~-]+)*\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || !Uri.TryCreate(value, UriKind.Absolute, out upstream) || upstream.Port < 1 ||
                (upstream.Scheme != "https" && !(test && upstream.Host == "127.0.0.1"))
                || value.Split('/').Any(s => s == "." || s == "..")
                || Regex.IsMatch(value, @"/(?:responses(?:/compact)?|models)$", RegexOptions.IgnoreCase))
                throw new ArgumentException("请输入服务提供商的 HTTPS 基础地址。");
        }

        public void Start()
        {
            lock (clients)
            {
                if (running || stop.IsCancellationRequested) throw new InvalidOperationException();
                try
                {
                    byte[] random = new byte[20];
                    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
                    prefix = "/" + BitConverter.ToString(random).Replace("-", "").ToLowerInvariant();
                    listener.ExclusiveAddressUse = true;
                    listener.Start(16);
                    authority = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                    LocalBase = "http://" + authority + prefix;
                    http = new WireHttp();
                    running = true;
                    new Thread(Accept) { IsBackground = true, Name = "CodexRoutes loopback" }.Start();
                }
                catch { Dispose(); throw; }
            }
        }

        public WireRow[] Snapshot() { return history.Snapshot(); }

        private void Accept()
        {
            try
            {
                while (running)
                {
                    var client = listener.AcceptTcpClient();
                    lock (clients)
                    {
                        if (!running || clients.Count >= 16) { client.Close(); continue; }
                        clients.Add(client);
                    }
                    new Thread(() => Handle(client)) { IsBackground = true }.Start();
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally { if (running) Dispose(); }
        }

        private void Handle(TcpClient client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 20000;
                client.SendTimeout = 30000;
                NetworkStream stream = client.GetStream();
                LocalRequest req;
                try { req = LocalRequest.Read(stream, authority, prefix); }
                catch (InvalidDataException) { WireHttp.Error(stream, 400); return; }
                if (req == null) { WireHttp.Error(stream, 403); return; }
                var target = new Uri(upstream.AbsoluteUri.TrimEnd('/') + req.Path);
                if (req.Socket)
                {
                    client.ReceiveTimeout = 0;
                    using (var session = new WireSession(history, true, req.Path))
                        WireSocket.Relay(stream, target, req.Headers, session, stop.Token);
                }
                else http.Relay(client, target, req, history, stop.Token);
            }
            catch (Exception) { /* A broken local socket must never leak payloads or stop the listener. */ }
            finally
            {
                client.Close();
                lock (clients) clients.Remove(client);
            }
        }

        public void Dispose()
        {
            lock (clients)
            {
                if (stop.IsCancellationRequested) return;
                running = false;
                history.Close();
                listener.Stop();
                foreach (var client in clients) client.Close();
                stop.Cancel();
                if (http != null) http.Dispose();
            }
        }
    }

    // One HTTP/1.1 transaction per connection. Reframe requests before forwarding,
    // reject ambiguous lengths and never let a local caller choose the destination.
    internal sealed class LocalRequest
    {
        private const int MaxBody = 16 * 1024 * 1024;
        private static readonly Regex Allowed = new Regex(
            @"\A(?:authorization|api-key|x-api-key|accept|user-agent|content-type|content-encoding|x-client-request-id|x-request-id|x-codex-[a-z0-9-]+|x-openai-[a-z0-9-]+|openai-[a-z0-9-]+|chatgpt-account-id|originator|version|session[_-]id|conversation[_-]id|traceparent|tracestate)\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public readonly Dictionary<string,string> Headers = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        public string Path;
        public bool Socket;
        public byte[] Body;

        private static string Line(Stream s, ref int budget)
        {
            var line = new StringBuilder();
            while (--budget > 0)
            {
                int ch = s.ReadByte();
                if (ch == '\r' && s.ReadByte() == '\n') return line.ToString();
                if (ch < 32 || ch > 126) throw new InvalidDataException();
                line.Append((char)ch);
            }
            throw new InvalidDataException();
        }

        private static void ReadFully(Stream s, byte[] buffer, int offset, int n)
        {
            while (n > 0)
            {
                int read = s.Read(buffer, offset, n);
                if (read <= 0) throw new InvalidDataException();
                n -= read;
                offset += read;
            }
        }

        private static byte[] ReadChunks(Stream s)
        {
            int budget = 64 * 1024;
            using (var body = new MemoryStream())
            {
                while (true)
                {
                    int size;
                    if (!Int32.TryParse(Line(s, ref budget), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out size) || size < 0 || size > MaxBody - body.Length)
                        throw new InvalidDataException();
                    int offset = (int)body.Length;
                    body.SetLength(offset + size);
                    ReadFully(s, body.GetBuffer(), offset, size);
                    if (Line(s, ref budget).Length != 0) throw new InvalidDataException();
                    if (size == 0) return body.ToArray();
                }
            }
        }

        public static LocalRequest Read(Stream s, string authority, string prefix)
        {
            int budget = 32768;
            var start = Line(s, ref budget).Split(' ');
            var h = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            for (;;)
            {
                string line = Line(s, ref budget);
                if (line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (colon <= 0 || h.Count >= 128) throw new InvalidDataException();
                string name = line.Substring(0, colon);
                if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]+\z") || h.ContainsKey(name))
                    throw new InvalidDataException();
                h.Add(name, line.Substring(colon + 1).Trim());
            }
            string host, upgrade, length, encoding, expect, connection;
            if (!h.TryGetValue("Host", out host) || host != authority || h.ContainsKey("Origin") ||
                h.ContainsKey("Sec-Fetch-Site") || h.ContainsKey("Proxy-Authorization")) return null;
            if (start.Length != 3 || start[2] != "HTTP/1.1" ||
                !start[1].StartsWith(prefix + "/", StringComparison.Ordinal)) return null;
            string path = start[1].Substring(prefix.Length);
            bool models = start[0] == "GET" && Regex.IsMatch(path, @"\A/models(?:\?client_version=[A-Za-z0-9_.+-]{1,96})?\z");
            bool ws = start[0] == "GET" && path == "/responses";
            if (!models && !ws && (start[0] != "POST" || (path != "/responses" && path != "/responses/compact"))) return null;
            var req = new LocalRequest { Path = path, Socket = ws };
            foreach (var header in h)
                if (Allowed.IsMatch(header.Key) || (ws && Regex.IsMatch(header.Key,
                    @"\Asec-websocket-(?:key|version|protocol)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                    req.Headers.Add(header.Key, header.Value);
            int n = 0;
            bool sized = h.TryGetValue("Content-Length", out length);
            bool chunked = h.TryGetValue("Transfer-Encoding", out encoding);
            if ((sized && (!Int32.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out n) || n > MaxBody))
                || (chunked && (sized || !String.Equals(encoding, "chunked", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException();
            bool upgrading = h.TryGetValue("Upgrade", out upgrade);
            if (ws != upgrading) return null;
            if (ws && (!String.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) ||
                !h.TryGetValue("Connection", out connection) ||
                !connection.Split(',').Any(x => x.Trim().Equals("Upgrade", StringComparison.OrdinalIgnoreCase)))) return null;
            if (ws || models) return chunked || n != 0 ? null : req;
            if (!chunked && n == 0) throw new InvalidDataException();
            if (h.TryGetValue("Expect", out expect))
            {
                if (!expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase)) return null;
                WireHttp.Write(s, "HTTP/1.1 100 Continue\r\n\r\n");
            }
            if (chunked) req.Body = ReadChunks(s);
            else { req.Body = new byte[n]; ReadFully(s, req.Body, 0, n); }
            return req;
        }
    }
}
