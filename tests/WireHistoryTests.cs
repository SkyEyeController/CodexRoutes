using System;
using System.Collections.Generic;
using System.Linq;

namespace CodexRoutes
{
    internal static class WireHistoryTests
    {
        private static readonly DateTime T = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        private static readonly Request[] NoRequests = new Request[0];
        private static readonly Usage[] NoUsage = new Usage[0];

        private static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("WireHistoryTests: " + name);
        }

        public static void Run()
        {
            var h = new History();
            int analyses = 0;
            int excluded = 0;
            Action<List<Call>> analyze = rows => {
                Check(rows.All(r => r.Wire == null), "analysis sees log data only");
                excluded = rows.Count(r => r.Different);
                analyses++;
            };
            var active = new WireRow { Utc = T, Key = 11, Transport = "WebSocket", Status = 101,
                Path = "/responses", StreamId = "stream-one", RequestModel = "sent", State = "等待响应", Effort = "high" };
            var capture = new[] { active };
            h.Add(NoRequests, NoUsage, T, capture:capture, analyze:analyze);
            var first = h.Items.Single();
            Check(first.WireOnly && first.Utc == T && first.Key == "w11" && first.Role == "通信" &&
                first.Req == null && first.Use == null && first.State == "等待响应" && first.Matches("stream-one") &&
                first.ShortId == "—" && String.IsNullOrEmpty(first.Turn) && first.ServerModel == null &&
                first.Protocol == "WebSocket" && first.Route == "/responses  ·  WS" && first.HttpStatus == 101 &&
                first.RequestModel == "sent" && first.RateText == "—" && first.Effort == "high" && first.Tokens == "—",
                "wire before any log or response");
            Check(!h.Add(NoRequests, NoUsage, T, capture:new[] { active.Copy() }, analyze:analyze), "stable snapshot");
            active.State = "接收中";
            active.ResponseId = "resp-unique";
            active.HeaderModel = "header";
            active.Received = 20;
            Check(h.Add(NoRequests, NoUsage, T, capture:capture, analyze:analyze) && first.ServerModel == null &&
                h.Items.Single().Key == first.Key && h.Items.Single().ServerModel == "header" &&
                !h.Items.Single().Evidence.Contains("已核对"), "detached live update");
            active.Received++;
            Check(h.Add(NoRequests, NoUsage, T, capture:capture, analyze:analyze) &&
                h.Items.Single().Wire.Received == 21 && analyses == 1, "bytes change without reanalysis");
            active.State = "已完成";
            active.BodyModel = "body";
            active.Output = 30;
            active.Reasoning = 15;
            active.Total = 1234;
            active.DurationMs = 2000;
            h.Add(NoRequests, NoUsage, T, capture:capture, analyze:analyze);
            var completed = h.Items.Single();
            Check(completed.WireOnly && completed.Different && completed.Tokens == "1,234" &&
                completed.RateText == "15.0" && completed.Perf.Reason.Value == 50 &&
                completed.Perf.First.Value == null && completed.Perf.Turn.Value == null && completed.Matches("header"),
                "wire metrics do not imply first token or first item");

            var req = new Request { Utc = T, Id = 1, Thread = "one", Turn = "two", Model = "logged", Server = "logged",
                Evidence = "日志", Transport = "HTTP", Path = "/responses" };
            var u = new Usage { Utc = T.AddSeconds(2), Thread = "one", Turn = "two", Model = "logged",
                Role = "主会话", Response = active.ResponseId, Total = 1222 };
            h.Add(new[] { req }, NoUsage, T, capture:capture, analyze:analyze);
            Check(h.Items.Count == 2, "request without response ID stays separate");
            h.Add(NoRequests, new[] { u }, T, capture:capture, analyze:analyze);
            var matched = h.Items.Single();
            Check(!matched.WireOnly && matched.Wire.Key == 11 && matched.Req == req && matched.Use == u &&
                matched.Tokens == "1,222" && matched.Role == "主会话" &&
                matched.RequestModel == "logged" && matched.UsageModel == "logged" && matched.ServerModel == "body" &&
                matched.Different && matched.Evidence.Contains("已核对") &&
                matched.Matches("sent") && analyses == 3 && excluded == 1, "one ID match retains all sources");

            var failed = new WireRow { Key = 12, Utc = T.AddSeconds(5), State = "请求失败",
                Status = 503, RequestModel = "codex-auto-review", Note = "失败" };
            h.Add(NoRequests, NoUsage, T, capture:new[] { active, failed }, analyze:analyze);
            var visible = h.Items;
            Check(visible.Count == 2 && visible[0].WireOnly && visible[0].Role == "自动审核" &&
                visible[0].State == "请求失败" && visible[0].Note == "失败" && analyses == 3, "failed without ID");
            h.ForgetWire();
            Check(visible.Single().Wire == null && visible.Single().ServerModel == "logged" && !visible.Single().Different &&
                visible.Single().Effort == null && h.Items.Single().Req == req, "stopping while paused");
            h.ForgetWire();
            h.Add(NoRequests, NoUsage, T, analyze:analyze);
            Check(excluded == 0 && analyses == 4, "restore log-only baseline on resume");
            h.Add(NoRequests, NoUsage, T, capture:capture, analyze:analyze);
            Check(excluded == 1 && analyses == 5 && h.Items.Single().Different, "late mismatch excludes sample");
            h.Add(NoRequests, NoUsage, T, analyze:analyze);
            Check(excluded == 0 && analyses == 6 && !h.Items.Single().Different, "capture detached");

            active.State = "接收中";
            h.Add(NoRequests, NoUsage, T, capture:capture);
            Check(h.Items.Count == 2, "incomplete response is not an ID match");
            active.State = "已完成";
            active.ResponseId = u.Response.ToUpperInvariant();
            h.Add(NoRequests, NoUsage, T, capture:capture);
            Check(h.Items.Count == 2, "case-sensitive IDs");
            active.ResponseId = u.Response;
            h.Add(NoRequests, new[] { new Usage { Utc = u.Utc, Thread = "other", Turn = "two", Response = u.Response } },
                T, capture:capture);
            Check(h.Items.Count == 2 && h.Items.Single(c => c.Use != null).Wire == null, "ambiguous usage ID");
            var only = new History();
            only.Add(NoRequests, NoUsage, T, capture:new[] { failed });
            only.ForgetWire();
            Check(only.Items.Count == 0, "no empty call after stop");
            only.Add(NoRequests, NoUsage, T.AddHours(24), capture:capture);
            Check(only.Items.Count == 0, "expired wire row");
        }
    }
}
