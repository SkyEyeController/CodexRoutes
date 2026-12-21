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
    // Only fixed categories, times and counters are kept for the current listener.
    // No URLs, HTTP header values, payloads or exception messages enter diagnostics.
    internal enum RelayIssue { Busy, Invalid, Disconnected, Http, WebSocket }

    internal sealed class RelayHealth
    {
        private readonly object gate = new object();
        private readonly int[] counts = new int[Enum.GetValues(typeof(RelayIssue)).Length];
        private int peak;
        private string last;
        private DateTime at, busyAt;
        private string busy;

        internal void Connected(int total)
        {
            lock (gate) peak = Math.Max(peak, total);
        }

        internal void Record(RelayIssue issue, string description)
        {
            lock (gate)
            {
                counts[(int)issue]++;
                at = DateTime.UtcNow;
                last = description;
                if (issue == RelayIssue.Busy) { busyAt = at; busy = description; }
            }
        }

        internal string RecentLimit
        {
            get { lock (gate) return DateTime.UtcNow - busyAt < TimeSpan.FromMinutes(1) ? busy : null; }
        }

        internal string Summary
        {
            get
            {
                lock (gate) return "连接峰值 " + peak + " / " + WireProxy.MaxClients +
                    "    ·    满载 " + counts[(int)RelayIssue.Busy] + "    ·    请求拒绝 " + counts[(int)RelayIssue.Invalid] +
                    "    ·    本机中断 " + counts[(int)RelayIssue.Disconnected] + "    ·    HTTP 异常 " + counts[(int)RelayIssue.Http] +
                    "    ·    WebSocket 异常 " + counts[(int)RelayIssue.WebSocket] +
                    (last == null ? "" : "\n最近异常  " + at.ToLocalTime().ToString("HH:mm:ss") + "   " + last);
            }
        }
    }

    internal sealed class RelayLimitException : IOException
    {
        internal readonly int Status;
        internal readonly string Reason;
        internal RelayLimitException(int code, string reason) { Status = code; Reason = reason; }
    }

    // An explicit provider for a single configured origin. No system proxy,
    // certificate installation, CONNECT, absolute request targets or discovery.
    internal sealed class WireProxy : IDisposable
    {
        internal const int MaxPerProtocol = 64;
        internal const int MaxClients = 2 * MaxPerProtocol;
        // Keep the former aggregate HTTP payload allowance (16 x 16 MiB).
        private const int DefaultBodyLimit = 256 * 1024 * 1024;
        private readonly int bodyLimit;
        internal readonly RelayHealth Health = new RelayHealth();
        private int httpCount, socketCount, bodyBytes;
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
        internal string Capacity
        {
            get
            {
                lock (clients)
                {
                    int pending = clients.Count - httpCount - socketCount;
                    return "HTTP " + httpCount + " / " + MaxPerProtocol + "   ·   WebSocket " +
                        socketCount + " / " + MaxPerProtocol + (pending > 0 ? "   ·   待读取请求头 " + pending : "");
                }
            }
        }

        public WireProxy(string upstream) : this(upstream, false) { }

        // Plain HTTP is only available to the synthetic loopback test harness.
        internal WireProxy(string address, bool test, int bodyLimit = DefaultBodyLimit)
        {
            if (bodyLimit < 1 || bodyLimit > DefaultBodyLimit) throw new ArgumentOutOfRangeException("bodyLimit");
            this.bodyLimit = bodyLimit;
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
                    listener.Start(MaxClients);
                    authority = "127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
                    LocalBase = "http://" + authority + prefix;
                    http = new WireHttp(Health);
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
                    TcpClient client;
                    try { client = listener.AcceptTcpClient(); }
                    catch (SocketException e)
                    {
                        // A single peer may disappear before accept completes.
                        if (running && (e.SocketErrorCode == SocketError.ConnectionReset ||
                            e.SocketErrorCode == SocketError.ConnectionAborted))
                        {
                            Health.Record(RelayIssue.Disconnected, "本机连接在接受前中断");
                            continue;
                        }
                        throw;
                    }
                    bool full;
                    lock (clients)
                    {
                        if (!running) { client.Close(); break; }
                        full = clients.Count >= MaxClients;
                        if (!full)
                        {
                            clients.Add(client);
                            Health.Connected(clients.Count);
                        }
                    }
                    if (full)
                    {
                        Reject(client, 503, "本机连接已满", 15);
                        client.Close();
                        continue;
                    }
                    new Thread(() => Handle(client)) { IsBackground = true }.Start();
                }
            }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally { if (running) Dispose(); }
        }

        // Closing with unread data can reset the connection before the client
        // sees the HTTP response. Half-close first, then drain a bounded amount.
        private void Reject(TcpClient client, int code, string reason, int budgetMs = 100)
        {
            Health.Record(code == 503 ? RelayIssue.Busy : RelayIssue.Invalid, code + " " + reason);
            try
            {
                client.SendTimeout = 300;
                var socket = client.Client;
                if (socket == null) return;
                WireHttp.Error(client.GetStream(), code);
                socket.Shutdown(SocketShutdown.Send);
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var scratch = new byte[4096];
                for (int i = 0; i < 64; i++)
                {
                    int remaining = budgetMs - (int)timer.ElapsedMilliseconds;
                    if (remaining <= 0 || !socket.Poll(remaining * 1000, SelectMode.SelectRead) ||
                        socket.Receive(scratch) == 0) break;
                }
            }
            catch (SocketException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        private void Handle(TcpClient client)
        {
            bool? reserved = null;
            int heldBytes = 0;
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 20000;
                client.SendTimeout = 30000;
                NetworkStream stream = client.GetStream();
                LocalRequest req;
                try
                {
                    req = LocalRequest.Read(stream, authority, prefix, ws => {
                        // Reserve before reading a large POST. Keep HTTP capacity
                        // available even when all WebSocket slots are in use.
                        lock (clients)
                        {
                            if ((ws ? socketCount : httpCount) >= MaxPerProtocol)
                                throw new RelayLimitException(503, ws ? "WebSocket 连接已满" : "HTTP 连接已满");
                            if (ws) socketCount++; else httpCount++;
                            reserved = ws;
                        }
                    }, size => {
                        // Charge fixed bodies before 100 Continue and chunked bodies
                        // as each size arrives, before allocating its buffer.
                        lock (clients)
                        {
                            if (size > bodyLimit - bodyBytes)
                                throw new RelayLimitException(503, "HTTP 请求体缓冲区已满");
                            bodyBytes += size;
                            heldBytes += size;
                        }
                    });
                }
                catch (RelayLimitException e)
                {
                    Reject(client, e.Status, e.Reason);
                    return;
                }
                catch (InvalidDataException) { Reject(client, 400, "请求格式不兼容"); return; }
                if (req == null) { Reject(client, 403, "本机地址、路径或请求方式不匹配"); return; }
                var target = new Uri(upstream.AbsoluteUri.TrimEnd('/') + req.Path);
                if (req.Socket)
                {
                    client.ReceiveTimeout = 0;
                    using (var session = new WireSession(history, true, req.Path))
                        WireSocket.Relay(stream, target, req.Headers, session, stop.Token, Health);
                }
                else http.Relay(client, target, req, history, stop.Token);
            }
            catch (Exception)
            {
                if (running) Health.Record(RelayIssue.Disconnected, "本机连接在处理请求时中断");
            }
            finally
            {
                client.Close();
                lock (clients)
                {
                    if (reserved == true) socketCount--;
                    else if (reserved == false) httpCount--;
                    bodyBytes -= heldBytes;
                    clients.Remove(client);
                }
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

        private static string Line(Stream s, ref int budget, bool header = true)
        {
            var line = new StringBuilder();
            while (--budget > 0)
            {
                int ch = s.ReadByte();
                if (ch == '\r' && s.ReadByte() == '\n') return line.ToString();
                if (ch == -1) throw new EndOfStreamException();
                if (ch < 32 || ch > 126) throw new InvalidDataException();
                line.Append((char)ch);
            }
            throw header ? new RelayLimitException(431, "请求头过大") : new RelayLimitException(413, "请求体过大");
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

        private static byte[] ReadChunks(Stream s, Action<int> reserveBody)
        {
            int budget = 64 * 1024;
            using (var body = new MemoryStream())
            {
                while (true)
                {
                    int size;
                    if (!Int32.TryParse(Line(s, ref budget, false), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out size) || size < 0)
                        throw new InvalidDataException();
                    if (size > MaxBody - body.Length) throw new RelayLimitException(413, "请求体过大");
                    if (size > 0 && reserveBody != null) reserveBody(size);
                    int offset = (int)body.Length;
                    body.SetLength(offset + size);
                    ReadFully(s, body.GetBuffer(), offset, size);
                    if (Line(s, ref budget, false).Length != 0) throw new InvalidDataException();
                    if (size == 0) return body.ToArray();
                }
            }
        }

        public static LocalRequest Read(Stream s, string authority, string prefix, Action<bool> reserve = null,
            Action<int> reserveBody = null)
        {
            int budget = 32768;
            var start = Line(s, ref budget).Split(' ');
            var h = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            for (;;)
            {
                string line = Line(s, ref budget);
                if (line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (h.Count >= 128) throw new RelayLimitException(431, "请求头过大");
                if (colon <= 0) throw new InvalidDataException();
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
            if ((sized && !Int32.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out n))
                || (chunked && (sized || !String.Equals(encoding, "chunked", StringComparison.OrdinalIgnoreCase))))
                throw new InvalidDataException();
            if (n > MaxBody) throw new RelayLimitException(413, "请求体过大");
            bool upgrading = h.TryGetValue("Upgrade", out upgrade);
            if (ws != upgrading) return null;
            if (ws && (!String.Equals(upgrade, "websocket", StringComparison.OrdinalIgnoreCase) ||
                !h.TryGetValue("Connection", out connection) ||
                !connection.Split(',').Any(x => x.Trim().Equals("Upgrade", StringComparison.OrdinalIgnoreCase)))) return null;
            if ((ws || models) && (chunked || n != 0)) return null;
            if (!ws && !models && !chunked && n == 0) throw new InvalidDataException();
            if (reserve != null) reserve(ws);
            if (ws || models) return req;
            if (n > 0 && reserveBody != null) reserveBody(n);
            if (h.TryGetValue("Expect", out expect))
            {
                if (!expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase)) return null;
                WireHttp.Write(s, "HTTP/1.1 100 Continue\r\n\r\n");
            }
            if (chunked) req.Body = ReadChunks(s, reserveBody);
            else { req.Body = new byte[n]; ReadFully(s, req.Body, 0, n); }
            return req;
        }
    }
}
