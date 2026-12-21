using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace CodexRoutes
{
    internal static class WireSocketTests
    {
        private const string Upgrade = "HTTP/1.1 101 Switching Protocols\r\nConnection: keep-alive, Upgrade\r\n" +
            "Upgrade: websocket\r\nSec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n" +
            "Sec-WebSocket-Protocol: responses\r\nOpenAI-Model: handshake-only\r\n" +
            "X-Codex-Turn-State: sample-state\r\nSet-Cookie: discarded\r\n\r\n";

        private static void Check(bool ok, string detail)
        {
            if (!ok) throw new Exception("WireSocketTests: " + detail);
        }

        private static string Headers(Stream stream)
        {
            var raw = new StringBuilder();
            while (raw.Length < 4096)
            {
                int c = stream.ReadByte();
                if (c < 0) break;
                raw.Append((char)c);
                if (c == 10 && raw.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal)) return raw.ToString();
            }
            throw new Exception("WireSocketTests: missing HTTP header terminator");
        }

        private static byte[] Frame(byte op, bool mask, byte[] payload)
        {
            using (var stream = new MemoryStream())
            {
                stream.WriteByte(op);
                int bytes = payload.Length < 126 ? 0 : payload.Length < 65536 ? 2 : 8;
                int code = bytes == 0 ? payload.Length : bytes == 2 ? 126 : 127;
                stream.WriteByte((byte)(code | (mask ? 128 : 0)));
                for (int i = bytes - 1; i >= 0; i--) stream.WriteByte((byte)((long)payload.Length >> (i * 8)));
                byte[] key = { 0x37, 0xfa, 0x21, 0x3d };
                if (mask) stream.Write(key, 0, key.Length);
                for (int i = 0; i < payload.Length; i++)
                    stream.WriteByte(mask ? (byte)(payload[i] ^ key[i & 3]) : payload[i]);
                return stream.ToArray();
            }
        }

        private static void Expect(Stream stream, byte[] expected)
        {
            var actual = new byte[expected.Length];
            int done = 0;
            while (done < actual.Length)
            {
                int read = stream.Read(actual, done, actual.Length - done);
                Check(read > 0, "truncated frame");
                done += read;
            }
            Check(actual.SequenceEqual(expected), "frame changed in transit");
        }

        private static void Exchange(Stream from, Stream to, params byte[][] frames)
        {
            byte[] data = frames.SelectMany(frame => frame).ToArray();
            from.Write(data, 0, data.Length);
            Expect(to, data);
        }

        private sealed class Pair : IDisposable
        {
            private readonly TcpListener server = new TcpListener(IPAddress.Loopback, 0);
            private readonly TcpClient client = new TcpClient();
            private TcpClient upstream;
            public WireProxy Proxy;
            public NetworkStream Local, Remote;

            public string Connect(string reply, byte[] firstFrame = null)
            {
                server.Start();
                int port = ((IPEndPoint)server.LocalEndpoint).Port;
                Proxy = new WireProxy("http://127.0.0.1:" + port + "/v1", true);
                Proxy.Start();
                var target = new Uri(Proxy.LocalBase + "/responses");
                client.Connect(IPAddress.Loopback, target.Port);
                Local = client.GetStream();
                Local.ReadTimeout = Local.WriteTimeout = 5000;
                byte[] request = Encoding.ASCII.GetBytes("GET " + target.PathAndQuery + " HTTP/1.1\r\nHost: " +
                    target.Authority + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\n" +
                    "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Protocol: responses\r\n" +
                    "Sec-WebSocket-Extensions: permessage-deflate\r\nAuthorization: Bearer synthetic\r\nCookie: unused\r\n\r\n");
                Local.Write(request, 0, request.Length);
                var accept = server.AcceptTcpClientAsync();
                Check(accept.Wait(5000), "upstream connect");
                upstream = accept.Result;
                Remote = upstream.GetStream();
                Remote.ReadTimeout = Remote.WriteTimeout = 5000;
                string forwarded = Headers(Remote);
                Check(forwarded.StartsWith("GET /v1/responses HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n")
                    && forwarded.Contains("Authorization: Bearer synthetic\r\n") && !forwarded.Contains("Cookie:")
                    && !forwarded.Contains("Sec-WebSocket-Extensions:"), "request header filtering");
                byte[] response = Encoding.ASCII.GetBytes(reply).Concat(firstFrame ?? new byte[0]).ToArray();
                Remote.Write(response, 0, response.Length);
                return Headers(Local);
            }

            public void Dispose()
            {
                if (Proxy != null) Proxy.Dispose();
                client.Close();
                if (upstream != null) upstream.Close();
                server.Stop();
            }
        }

        public static void Run()
        {
            using (var pair = new Pair())
            {
                var ping = Frame(0x89, false, new byte[0]);
                string reply = pair.Connect(Upgrade, ping);
                Check(reply.StartsWith("HTTP/1.1 101 ") && reply.Contains("Sec-WebSocket-Protocol: responses")
                    && reply.Contains("X-Codex-Turn-State: sample-state") && !reply.Contains("Set-Cookie:"), "upgrade");
                Expect(pair.Local, ping);
                byte[] request = Encoding.UTF8.GetBytes("{\"type\":\"response.create\",\"model\":\"demo\"," +
                    "\"input\":\"" + new string('x', 150) + "例\"}");
                int split = request.Length - 4; // split inside the multibyte character
                Exchange(pair.Local, pair.Remote, Frame(1, true, request.Take(split).ToArray()),
                    Frame(0x8a, true, new byte[0]), Frame(0x80, true, request.Skip(split).ToArray()));
                byte[] response = Encoding.UTF8.GetBytes("{\"type\":\"response.completed\",\"response\":{\"id\":\"resp_one\"," +
                    "\"headers\":{\"openai-model\":\"other\"},\"model\":\"other\"}}");
                Exchange(pair.Remote, pair.Local, Frame(1, false, response.Take(10).ToArray()), ping,
                    Frame(0x80, false, response.Skip(10).ToArray()));
                var row = pair.Proxy.Snapshot().Single();
                Check(row.State == "已完成" && row.Different && row.RequestModel == "demo" &&
                    row.BodyModel == "other" && row.HeaderModel == "other" && row.HandshakeModel == "handshake-only"
                    && row.Sent == request.Length && row.Received == response.Length, "fragmented data and controls");

                var second = Encoding.UTF8.GetBytes("{\"type\":\"response.create\",\"model\":\"demo\",\"input\":\"" +
                    new string('x', 70000) + "\"}");
                Exchange(pair.Local, pair.Remote, Frame(0x81, true, second));
                Exchange(pair.Remote, pair.Local, Frame(0x81, false, Encoding.UTF8.GetBytes(
                    "{\"type\":\"response.completed\",\"response\":{\"id\":\"resp_two\",\"model\":\"demo\"}}")));
                row = pair.Proxy.Snapshot().Single(r => r.ResponseId == "resp_two");
                Check(row.RequestModel == "demo" && row.Sent == second.Length && !row.Different && row.HeaderModel == null,
                    "reused socket and extended payload length");
                Exchange(pair.Local, pair.Remote, Frame(0x88, true, new byte[] { 3, 232 }));
                Exchange(pair.Remote, pair.Local, Frame(0x88, false, new byte[] { 3, 232 }));
                Check(SpinWait.SpinUntil(() => pair.Proxy.Active == 0, 5000), "orderly shutdown");
            }
            foreach (string invalid in new[] { Upgrade.Replace("s3pPL", "xxxxx"),
                Upgrade.Replace("Protocol: responses", "Protocol: unoffered"),
                Upgrade.Replace("Set-Cookie", "Sec-WebSocket-Extensions") })
                using (var pair = new Pair())
                    Check(pair.Connect(invalid).StartsWith("HTTP/1.1 502 "), "invalid upstream accepted");
            using (var pair = new Pair())
                Check(pair.Connect("HTTP/1.1 426 Upgrade Required\r\nContent-Length: 0\r\n\r\n")
                    .StartsWith("HTTP/1.1 426 "), "HTTP fallback signal");
            using (var pair = new Pair())
            {
                Check(pair.Connect(Upgrade).StartsWith("HTTP/1.1 101 "), "invalid frame setup");
                var invalid = Frame(0x81, false, new byte[0]); // Client frames must be masked.
                pair.Local.Write(invalid, 0, invalid.Length);
                Check(SpinWait.SpinUntil(() => pair.Proxy.Active == 0, 5000), "unmasked client frame accepted");
            }
            using (var pair = new Pair())
            {
                Check(pair.Connect(Upgrade).StartsWith("HTTP/1.1 101 "), "cancellation setup");
                pair.Proxy.Dispose();
                Check(SpinWait.SpinUntil(() => pair.Proxy.Active == 0, 5000), "stop while waiting for frames");
            }
        }
    }
}
