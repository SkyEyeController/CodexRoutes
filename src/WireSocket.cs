using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodexRoutes
{
    // The local client explicitly selected this Responses provider. There is no
    // CONNECT handler, destination supplied by the request, or TLS interception.
    internal static class WireSocket
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Regex Token = new Regex(@"\A[!#$%&'*+.^_`|~0-9A-Za-z-]+\z");
        private static readonly Regex Printable = new Regex(@"\A[\t -~]*\z");
        private static readonly HashSet<string> Metadata = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "openai-model", "x-openai-model", "x-request-id", "x-codex-turn-state",
            "x-codex-models-etag", "x-models-etag", "openai-processing-ms", "retry-after"
        };

        private static string Get(Dictionary<string,string> h, string name)
        {
            string value;
            return h.TryGetValue(name, out value) ? value : null;
        }

        private static bool ContainsToken(string list, string match, StringComparison comparison)
        {
            if (list != null)
                foreach (string value in list.Split(','))
                    if (String.Equals(value.Trim(), match, comparison)) return true;
            return false;
        }

        // RFC 6455 handshake. The client key and frame bytes are relayed unchanged.
        private static string Accept(string key)
        {
            if (key == null || key.Length != 24) return null;
            try { if (Convert.FromBase64String(key).Length != 16) return null; }
            catch (FormatException) { return null; }
            using (var sha = SHA1.Create())
                return Convert.ToBase64String(sha.ComputeHash(
                    Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        }

        private static void SendUpgrade(Stream stream, Uri target, Dictionary<string,string> headers)
        {
            var host = target.HostNameType == UriHostNameType.IPv6 ? target.Host : target.IdnHost;
            if (!target.IsDefaultPort) host += ":" + target.Port.ToString(CultureInfo.InvariantCulture);
            var request = new StringBuilder("GET ").Append(target.PathAndQuery)
                .Append(" HTTP/1.1\r\nHost: ").Append(host).Append("\r\nConnection: Upgrade\r\nUpgrade: websocket\r\n");
            foreach (var header in headers)
            {
                // Caller already filtered the provider's end-to-end headers. Never
                // negotiate compression since observations need plain UTF-8 messages.
                switch (header.Key.ToLowerInvariant())
                {
                    case "host": case "upgrade": case "connection": case "sec-websocket-extensions":
                    case "content-length": case "transfer-encoding": case "proxy-authorization": continue;
                }
                if (!Token.IsMatch(header.Key) || !Printable.IsMatch(header.Value)) throw new InvalidDataException();
                request.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            }
            WireHttp.Write(stream, request.Append("\r\n").ToString());
        }

        private static int ReadUpgrade(Stream input, Dictionary<string,string> response)
        {
            var raw = new byte[32768];
            int n = 0;
            do
            {
                if (n == raw.Length) throw new InvalidDataException();
                int b = input.ReadByte();
                if (b < 0 || b > 127) throw new InvalidDataException();
                raw[n++] = (byte)b;
            } while (n < 4 || raw[n - 4] != 13 || raw[n - 3] != 10 || raw[n - 2] != 13 || raw[n - 1] != 10);
            string[] lines = Encoding.ASCII.GetString(raw, 0, n - 4).Split(new[] { "\r\n" }, StringSplitOptions.None);
            Match status = Regex.Match(lines[0], @"\AHTTP/1\.1 ([1-5][0-9][0-9])(?: [ -~]*)?\z");
            if (!status.Success) throw new InvalidDataException();
            for (int i = 1; i < lines.Length; i++)
            {
                int split = lines[i].IndexOf(':');
                if (split <= 0) throw new InvalidDataException();
                string name = lines[i].Substring(0, split);
                string value = lines[i].Substring(split + 1).Trim(' ', '\t');
                if (!Token.IsMatch(name) || !Printable.IsMatch(value)) throw new InvalidDataException();
                if (!Metadata.Contains(name) && !name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) continue;
                if (response.ContainsKey(name))
                {
                    if (name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException();
                    if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) response[name] += "," + value;
                    continue;
                }
                response.Add(name, value);
            }
            return Int32.Parse(status.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        private static string UpgradeReply(Dictionary<string,string> h, string accept, string protocols)
        {
            string selected = Get(h, "Sec-WebSocket-Protocol");
            if (!String.Equals(Get(h, "Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase)
                || !ContainsToken(Get(h, "Connection"), "upgrade", StringComparison.OrdinalIgnoreCase)
                || Get(h, "Sec-WebSocket-Accept") != accept || h.ContainsKey("Sec-WebSocket-Extensions")
                || (selected != null && (!Token.IsMatch(selected)
                    || !ContainsToken(protocols, selected, StringComparison.Ordinal))))
                throw new InvalidDataException();
            var reply = new StringBuilder("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n")
                .Append("Sec-WebSocket-Accept: ").Append(accept).Append("\r\n");
            if (selected != null) reply.Append("Sec-WebSocket-Protocol: ").Append(selected).Append("\r\n");
            foreach (var header in h)
                if (Metadata.Contains(header.Key)) reply.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
            return reply.Append("\r\n").ToString();
        }

        private static void Close(IDisposable stream)
        {
            try { stream.Dispose(); } catch (IOException) { } catch (SocketException) { }
        }

        internal static void Relay(Stream local, Uri target, Dictionary<string,string> headers,
            WireSession session, CancellationToken stop, RelayHealth health)
        {
            bool replied = false;
            try
            {
                string accept = Accept(Get(headers, "Sec-WebSocket-Key"));
                if (accept == null || Get(headers, "Sec-WebSocket-Version") != "13")
                {
                    health.Record(RelayIssue.Invalid, "400 WebSocket 握手参数无效");
                    session.Fault("WebSocket 握手参数无效");
                    WireHttp.Error(local, 400);
                    return;
                }
                IPAddress address;
                if (target.UserInfo.Length != 0 || target.Fragment.Length != 0 ||
                    (target.Scheme != "https" && !(target.Scheme == "http" &&
                        IPAddress.TryParse(target.DnsSafeHost, out address) && IPAddress.IsLoopback(address))))
                    throw new InvalidDataException();

                using (var tcp = new TcpClient(target.HostNameType == UriHostNameType.IPv6 ?
                    AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork))
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop))
                using (deadline.Token.Register(() => Close(tcp)))
                using (stop.Register(() => Close(local)))
                {
                    deadline.CancelAfter(30000);
                    tcp.NoDelay = true;
                    tcp.ConnectAsync(target.IdnHost, target.Port).Wait(deadline.Token);
                    Stream channel = tcp.GetStream();
                    if (target.Scheme == "https")
                    {
                        var tls = new SslStream(channel, false);
                        channel = tls;
                        tls.AuthenticateAsClient(target.IdnHost, null, SslProtocols.None, true);
                    }
                    // Read buffering is one-way. The first frame may share a TLS
                    // record with the handshake and must stay available to Pump.
                    using (var input = new BufferedStream(channel, 16384))
                    {
                        // The caller owns a fresh dictionary per connection. Release
                        // authentication and other request headers before the long-lived relay.
                        string protocols = Get(headers, "Sec-WebSocket-Protocol");
                        try { SendUpgrade(channel, target, headers); }
                        finally { headers.Clear(); }
                        var response = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                        int status = ReadUpgrade(input, response);
                        string model = WireFields.SafeModel(Get(response, "openai-model")) ??
                            WireFields.SafeModel(Get(response, "x-openai-model"));
                        if (status != 101)
                        {
                            health.Record(RelayIssue.WebSocket, "上游 WebSocket 握手 HTTP " + status);
                            session.Handshake(status, model);
                            session.Fault("上游拒绝 WebSocket 握手");
                            WireHttp.Error(local, status >= 400 ? status : 502);
                            return;
                        }
                        string reply = UpgradeReply(response, accept, protocols);
                        deadline.CancelAfter(Timeout.Infinite);
                        session.Handshake(101, model);
                        replied = true;
                        WireHttp.Write(local, reply);
                        var send = Pump(local, channel, true, session);
                        var receive = Pump(input, local, false, session);
                        try
                        {
                            var first = Task.WhenAny(send, receive).GetAwaiter().GetResult();
                            if (first.GetAwaiter().GetResult())
                            {
                                // Allow a peer to complete the close handshake.
                                var last = first == send ? receive : send;
                                last.Wait(1500, stop);
                            }
                        }
                        finally
                        {
                            Close(tcp);
                            Close(local);
                            try { Task.WaitAll(new Task[] { send, receive }, 2000); }
                            catch (AggregateException) { }
                        }
                    }
                }
            }
            catch (Exception)
            {
                if (stop.IsCancellationRequested) return;
                health.Record(RelayIssue.WebSocket, replied ? "WebSocket 传输中断" : "WebSocket 上游连接或握手失败");
                session.Fault(replied ? "WebSocket 传输中断" : "WebSocket 上游连接或握手失败");
                if (!replied) try { WireHttp.Error(local, 502); } catch (IOException) { } catch (ObjectDisposedException) { }
            }
        }

        private static async Task ReadExactly(Stream stream, byte[] bytes, int pos, int count)
        {
            while (count > 0)
            {
                int n = await stream.ReadAsync(bytes, pos, count).ConfigureAwait(false);
                if (n == 0) throw new EndOfStreamException();
                pos += n;
                count -= n;
            }
        }

        // Only a bounded copy of text payloads is unmasked for parsing. Original
        // frames, including control messages and oversized data, pass byte-for-byte.
        private static async Task<bool> Pump(Stream from, Stream to, bool request, WireSession session)
        {
            var header = new byte[14];
            var buffer = new byte[16384];
            MemoryStream text = null;
            long total = 0;
            bool pending = false;
            while (true)
            {
                int n = await from.ReadAsync(header, 0, 2).ConfigureAwait(false);
                if (n == 0) return false;
                if (n == 1) await ReadExactly(from, header, 1, 1).ConfigureAwait(false);
                bool fin = (header[0] & 128) != 0;
                int op = header[0] & 15, code = header[1] & 127;
                bool control = op >= 8;
                if ((header[0] & 112) != 0 || ((header[1] & 128) != 0) != request ||
                    (control ? (!fin || op > 10 || code > 125 || (op == 8 && code == 1)) :
                        (op > 2 || (op == 0) != pending))) throw new InvalidDataException();
                int ext = code == 127 ? 8 : code == 126 ? 2 : 0;
                int size = 2 + ext + (request ? 4 : 0);
                if (size > 2) await ReadExactly(from, header, 2, size - 2).ConfigureAwait(false);
                long length = ext == 0 ? code : 0;
                for (int i = 0; i < ext; i++) length = (length << 8) | header[2 + i];
                if ((ext == 8 && length < 65536) || (ext == 2 && length < 126))
                    throw new InvalidDataException();
                if (!control)
                {
                    if (op != 0)
                    {
                        total = 0;
                        text = op == 1 && length <= WireFields.MaxBytes ? new MemoryStream((int)length) : null;
                    }
                    pending = !fin;
                    total = length > Int64.MaxValue - total ? Int64.MaxValue : total + length;
                    if (total > WireFields.MaxBytes) text = null;
                }
                await to.WriteAsync(header, 0, size).ConfigureAwait(false);
                long offset = 0;
                do
                {
                    int count = 0;
                    if (length != 0)
                    {
                        count = await from.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, length - offset))
                            .ConfigureAwait(false);
                        if (count == 0) throw new EndOfStreamException();
                    }
                    if (!control && text != null)
                    {
                        int index = (int)text.Length;
                        text.Write(buffer, 0, count);
                        if (request)
                        {
                            byte[] copy = text.GetBuffer();
                            for (int i = 0; i < count; i++)
                                copy[index + i] ^= header[2 + ext + (int)((offset + i) & 3)];
                        }
                    }
                    offset += count;
                    if (!control && fin && offset == length)
                    {
                        WireFields fields = null;
                        if (text != null)
                        {
                            try { fields = WireFields.Parse(Utf8.GetString(text.GetBuffer(), 0, (int)total), request); }
                            catch (DecoderFallbackException) { }
                            text = null;
                        }
                        session.Message(request, fields, total);
                    }
                    if (count != 0) await to.WriteAsync(buffer, 0, count).ConfigureAwait(false);
                } while (offset != length);
                if (op == 8) return true;
            }
        }
    }
}
