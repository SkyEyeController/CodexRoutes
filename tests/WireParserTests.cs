using System;
using System.Collections.Generic;
using System.Text;

namespace CodexRoutes
{
    internal static class WireParserTests
    {
        private static void Check(bool pass, string message)
        {
            if (!pass) throw new Exception("WireParserTests: " + message);
        }

        private static void Append(WireFeed feed, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            feed.Append(bytes, 0, bytes.Length);
        }

        public static void Run()
        {
            const string req = "{\"model\":\"vendor\\/demo\\u002Dv2\",\"reasoning\":{\"effort\":\"high\"}," +
                "\"service_tier\":\"default\",\"input\":[{\"model\":\"decoy\",\"generate\":false}]," +
                "\"headers\":{\"openai-model\":\"spoof\"},\"usage\":{\"total_tokens\":99},\"previous_response_id\":\"r0\"}";
            var r = WireFields.Parse(req, true);
            Check(r.Type == "request" && r.Model == "vendor/demo-v2" && r.Effort == "high" &&
                r.Tier == "default" && !r.Warmup && r.ResponseId == null && r.HeaderModel == null && r.Total == null,
                "outbound root fields only");
            r = WireFields.Parse("{\"type\":\"response.create\",\"model\":\"a\",\"stream_id\":\"turn:1.a-2\"," +
                "\"generate\":false}", true);
            Check(r.Type == "response.create" && r.Warmup && r.StreamId == "turn:1.a-2", "WebSocket warmup");
            Check(WireFields.Parse("{\"type\":\"response.cancel\"}", true).Type == "other", "client control");

            const string body = "{\"id\":\"resp_1\",\"model\":\"served\",\"service_tier\":\"priority\"," +
                "\"error\":null,\"headers\":{\"X-OpenAI-Model\":\"alt\",\"OPENAI-MODEL\":\"header\"}," +
                "\"output\":[{\"model\":\"wrong\",\"text\":\"合成文本\"}]," +
                "\"usage\":{\"input_tokens\":21,\"input_tokens_details\":{\"cached_tokens\":4}," +
                "\"output_tokens\":11,\"output_tokens_details\":{\"reasoning_tokens\":0},\"total_tokens\":32}}";
            var rows = new List<WireFields>();
            var feed = new WireFeed(false, rows.Add);
            Append(feed, body);
            Check(rows.Count == 0, "HTTP waits for body completion");
            feed.Finish();
            feed.Finish();
            var b = rows[0];
            Check(rows.Count == 1 && b.Type == "response" && b.Model == "served" && b.HeaderModel == "header" &&
                b.ResponseId == "resp_1" && b.Tier == "priority" && b.Input == 21 && b.Output == 11 &&
                b.Cached == 4 && b.Reasoning == 0 && b.Total == 32, "bare response");
            rows.Clear();
            feed = new WireFeed(true, rows.Add);
            byte[] sse = Encoding.UTF8.GetBytes("\uFEFFdata:{\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\"}}\r\n\r\n" +
                ": keepalive\nid: event-id\nevent: response.completed\ndata: {\"type\":\"response.completed\",\r\n" +
                "data: \"id\":\"event_id\",\"model\":\"wrong\",\"response\":" + body + "}\r\n\r\n" +
                "data: [DONE]\r\r");
            for (int i = 0; i < sse.Length; i++) feed.Append(sse, i, 1);
            Check(rows.Count == 2 && rows[0].Type == "response.created" && rows[1].Type == "response.completed" &&
                rows[1].Model == "served" && rows[1].ResponseId == "resp_1" && rows[1].Total == 32,
                "fragmented CRLF, UTF-8, multiple data lines and live SSE dispatch");
            Append(feed, "data: {bad}\n\ndata: {\"type\":\"response.failed\",\"response\":{\"id\":\"resp_2\"}}\n\n");
            feed.Finish();
            Check(rows.Count == 3 && rows[2].Type == "response.failed" && rows[2].ResponseId == "resp_2",
                "recover after malformed SSE event");
            Check(WireFields.Parse("{\"type\":\"response.metadata\",\"headers\":{\"x-openai-model\":\"m\"}}", false)
                .HeaderModel == "m", "WebSocket metadata");
            var delta = WireFields.Parse("{\"type\":\"response.output_text.delta\",\"response_id\":\"r3\"," +
                "\"model\":\"fake\",\"item\":{\"model\":\"fake\"},\"response\":{\"model\":\"fake\"}," +
                "\"delta\":\"\\\"model\\\":\\\"fake\\\"\"}", false);
            Check(delta.Model == null && delta.ResponseId == "r3", "no model from delta");
            Check(WireFields.Parse("{\"error\":{\"message\":\"private\"}}", false).Type == "error", "bare error");

            var sanitized = WireFields.Parse("{\"__type\":\"junk\",\"model\":\"sk-example\",\"id\":\"https://x\"," +
                "\"headers\":{\"openai-model\":\"private text\",\"Authorization\":\"Bearer ignored\"}," +
                "\"usage\":{\"input_tokens\":-1,\"output_tokens\":1.5,\"total_tokens\":2e+3}}", false);
            Check(sanitized.Model == null && sanitized.HeaderModel == null && sanitized.ResponseId == null &&
                sanitized.Input == null && sanitized.Output == null && sanitized.Total == null, "reject unsafe fields");
            foreach (string invalid in new[] { "", null, "[]", "{\"bad\":1,}", "{\"x\":+01}", "{\"x\":1e}",
                "{\"type\":\"response.created\",\"stream_id\":\"invalid stream\"}", "{\"model\":\"x\",\"model\":\"y\"}",
                "{\"x\":\"\\u00ZZ\"}", "{\"x\":\"\\a\"}", "{\"x\":\"unterminated", "{\"x\":false} {}",
                "{\"type\":\"response.done\",\"response_id\":\"a\",\"response\":{\"id\":\"b\"}}",
                "{\"x\":" + new string('[', 80) + new string(']', 80) + "}" })
                Check(WireFields.Parse(invalid, false) == null, "malformed or ambiguous object");

            rows.Clear();
            feed = new WireFeed(true, rows.Add);
            byte[] huge = new byte[WireFields.MaxBytes + 1];
            feed.Append(huge, 0, huge.Length);
            Append(feed, "\ndata: {\"model\":\"discard\"}\n\ndata: {\"model\":\"ignore\",\"extra\":\"");
            feed.Append(new byte[] { 255 }, 0, 1);
            Append(feed, "\"}\n\ndata: {\"type\":\"response.done\",\"response\":{\"model\":\"ok\"}}\n\n");
            feed.Finish();
            Check(rows.Count == 1 && rows[0].Model == "ok", "drop oversized or invalid UTF-8 events and resync");
        }
    }
}
