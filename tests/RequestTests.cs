using System;
using System.Linq;

namespace CodexRoutes
{
    internal static class RequestTests
    {
        private static readonly DateTime Start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private const string Prefix = "turn{turn.id=one model=outer codex.turn.reasoning_effort=high}:";
        private const string Socket = Prefix + "model_client.stream_responses_websocket{model=client " +
            "transport=\"responses_websocket\" websocket.warmup=false api.path=\"/responses\"}: endpoint=\"/responses\"";
        private const string Http = "request{turn_id=one}:model_client.stream_responses_api{" +
            "model=\"client\" wire_api=responses transport=\"responses_http\"}: endpoint=/responses";
        private const string Report = Prefix + " server reported model backend while requested model was client";

        private static void Check(bool ok, string detail)
        {
            if (!ok) throw new Exception("RequestTests: " + detail);
        }

        private static Usage Use(int seconds, string id, string model = "client", string thread = "alpha", string turn = "one")
        {
            return new Usage { Utc = Start.AddSeconds(seconds), Thread = thread, Turn = turn, Response = id, Model = model };
        }

        public static void Run()
        {
            var ws = Requests.Parse(1, Start, "alpha", Socket);
            Check(ws != null && ws.Transport == "WebSocket" && ws.Path == "/responses" && ws.Address == null, "socket");
            Check(ws.Model == "client" && ws.Turn == "one" && ws.Effort == "high", "nested model");
            foreach (var bad in new[] { Socket.Replace("false", "true"), Socket.Replace("websocket.warmup=false", ""),
                Socket.Replace("/responses", "/models"), Socket.Replace("model=client", ""),
                Socket.Replace("model=client", "model=sk-example"), "endpoint=/responses", null })
                Check(Requests.Parse(1, Start, "alpha", bad) == null, "invalid or prewarm");
            Check(Requests.Parse(1, Start, null, Socket) == null, "missing session");
            var http = Requests.Parse(2, Start.AddSeconds(5), "alpha", Http);
            Check(http != null && http.Transport == "HTTP" && http.Turn == "one" && http.Model == "client", "HTTP");
            Check(Requests.SafeAddress("url=https://example.test/tenant/v1/responses?ignore=1#x") ==
                "https://example.test/\u2026/v1/responses", "redacted URL");
            Check(Requests.SafeAddress("url=https://user@example.test/v1/responses") == null, "URL user info");
            foreach (string path in new[] { "/responses", "/responses/compact" })
            {
                var local = Requests.SafeAddress("url=http://127.0.0.1:49152/" + new string('f', 40) + path);
                Check(local == null || !local.Contains("ffff"), "loopback path redaction");
            }
            Check(Requests.HeaderModel("headers={\"OpenAI-Model\": \"backend\"}") == "backend", "model header");
            Check(Requests.HeaderModel("headers={\"x-openai-model\":\"backend-v2\"}") == "backend-v2", "alternate header");
            Check(Requests.HeaderModel("\"openai-model\":\"fake\" headers={\"x-models-etag\":\"fake\"}") == null, "unrelated header");
            Check(Requests.HeaderModel("headers={\"openai-model\":\"sk-example\"}") == null, "invalid header");
            var headerRequest = Requests.Parse(7, Start, "alpha", Http);
            headerRequest.Server = Requests.HeaderModel("headers={\"openai-model\":\"client\"}");
            headerRequest.Evidence = "HTTP";
            var headerCall = new Call { Req = headerRequest };
            Check(headerCall.ServerModel == "client" && headerCall.Evidence == "HTTP" && !headerCall.Different, "header evidence");
            var report = Requests.ParseReport(3, Start.AddSeconds(2), "alpha", Report);
            Check(report != null && report.ReportOnly && report.Server == "backend" && report.Model == "client" &&
                report.Turn == "one" && !String.IsNullOrEmpty(report.Evidence), "model report");
            var same = Requests.ParseReport(4, Start, "alpha", Prefix + " server reported model outer (matches requested model)");
            Check(same != null && same.Model == same.Server && same.Model == "outer", "matching report");
            Check(Requests.ParseReport(4, Start, "alpha", Report + " extra") == null, "malformed report");

            var history = new History();
            var requests = new[] { http, report, ws };
            var responses = new[] { Use(8, "res2", "usage-model"), Use(3, "res1") };
            history.Add(requests, responses, Start);
            Check(history.Items.Count == 2 && !history.Add(requests, responses, Start), "idempotent poll");
            var first = history.Items.Single(c => c.Req == ws);
            var next = history.Items.Single(c => c.Req == http);
            Check(first.Use.Response == "res1" && first.Report == report && first.ServerModel == "backend" &&
                first.Different && !first.UsageDiff, "server difference");
            Check(next.Use.Response == "res2" && next.Compared && next.UsageDiff && !next.Different &&
                next.ServerModel == null, "usage difference independent from server report");

            history = new History();
            var none = new Request[0];
            var isolated = new[] { Use(2, "other-thread", thread: "beta"), Use(3, "other-turn", turn: "two"),
                Use(4, "no-turn", turn: ""), Use(5, ""), Use(3601, "late") };
            history.Add(new[] { ws }, isolated, Start);
            Check(history.Items.Count == 5 && history.Items.Single(c => c.Req == ws).Use == null, "no unsafe pairing");
            history.Add(none, new Usage[0], Start.AddHours(2));
            Check(history.Items.Count == 0, "expired samples");

            history = new History();
            var raw = Use(7, "retry", "");
            raw.Raw = true;
            history.Add(none, new[] { raw }, Start);
            Check(history.Items.Single().Req == null, "usage before request");
            history.Add(new[] { ws, http }, new Usage[0], Start);
            Check(history.Items.Single(c => c.Req == ws).Use == null, "unmatched attempt");
            var attempt = history.Items.Single(c => c.Req == http);
            Check(attempt.Use == raw && !attempt.Compared && !attempt.Different, "nearest attempt and missing model");
            var full = Use(7, "retry");
            history.Add(none, new[] { full }, Start);
            Check(history.Items.Single(c => c.Req == http).Use == full &&
                !history.Add(none, new[] { raw }, Start), "prefer complete usage");
            var after = Requests.ParseReport(5, Start.AddSeconds(9), "alpha", Report);
            var other = Requests.ParseReport(6, Start.AddSeconds(6), "beta", Report);
            history.Add(new[] { after, other }, new Usage[0], Start);
            Check(history.Items.Where(c => c.Req == ws || c.Req == http).All(c => c.ServerModel == null),
                "no report after usage or from another session");
        }
    }
}
