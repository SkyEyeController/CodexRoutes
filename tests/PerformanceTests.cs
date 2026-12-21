using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CodexRoutes
{
    internal static class PerformanceTests
    {
        private static readonly DateTime Start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Now = Start.AddHours(2);

        private static void Check(bool ok, string detail)
        {
            if (!ok) throw new Exception("PerformanceTests: " + detail);
        }

        private static Call Make(int n)
        {
            DateTime at = Start.AddMinutes(n);
            var r = new Request { Id = n, Utc = at, Thread = "private-thread", Turn = "private-turn-" + n,
                Model = "demo", Path = "/responses", Transport = "WebSocket", Effort = "high",
                Address = "https://private-host.invalid/v1/responses" };
            return new Call { Req = r,
                Use = new Usage { Thread = r.Thread, Turn = r.Turn, Response = "private-response-" + n,
                    RootTurn = "private-root", Model = r.Model, Provider = "sample", Role = "main",
                    Utc = at.AddSeconds(10), Input = 10000, Cached = 8000, Output = 200, Reasoning = 100 },
                Item = new FirstItem { Thread = r.Thread, Turn = r.Turn, Kind = "reasoning", Utc = at.AddSeconds(2) } };
        }

        public static void Run()
        {
            const string prefix = "turn{turn.id=one}:try_run_sampling_request{turn_id=one model=demo}";
            const string suffix = @": Output item item_type=""reasoning"" item_id=ignored";
            foreach (var kind in new[] { "reasoning", "message", "custom_tool_call", "function_call" })
            {
                var item = Requests.ParseItem(4, Start, "alpha", prefix + suffix.Replace("reasoning", kind));
                Check(item != null && item.Kind == kind && item.Turn == "one" && item.Thread == "alpha" &&
                    item.Id == 4 && item.Utc == Start, "first item");
            }
            foreach (var bad in new[] { null, suffix, prefix + ":handle_output_item_done" + suffix,
                prefix + ":handle_responses{codex.response.receive_wait_ms=1.2}" + suffix,
                prefix + suffix.Replace("reasoning", "unknown") })
                Check(Requests.ParseItem(1, Start, "alpha", bad) == null, "invalid or completed item");
            Check(Requests.ParseHttpStatus("url=https://example.test/v1/responses status=429 Too Many Requests") == 429,
                "HTTP error");
            Check(Requests.ParseHttpStatus("status=200 OK headers={ status=401 }") == 200, "HTTP success");
            foreach (var bad in new[] { null, "status=999", "status=2001", "headers={ status=401 }", "?status=500" })
                Check(!Requests.ParseHttpStatus(bad).HasValue, "invalid HTTP status");
            Metrics();
            Comparisons();
            Persistence();
        }

        private static void Metrics()
        {
            var few = new Metric("time", "s") { Value = 50 };
            few.Compare(Enumerable.Repeat(1.0, Metric.Minimum - 1), false);
            Check(!few.Ready && few.Alert == null, "small reference");
            var low = new Metric("speed", "tok/s") { Value = 2 };
            low.Compare(Enumerable.Repeat(20.0, 80), false);
            Check(low.Median == 20 && low.Alert != null && low.Reference.Length == Metric.MaxPoints, "slow outlier");
            var small = new Metric("time", "s") { Value = 0.6 };
            small.Compare(Enumerable.Repeat(0.1, 12), false);
            Check(small.Ready && small.Alert == null, "small absolute delay");
            foreach (bool sustained in new[] { false, true })
            {
                var ratio = new Metric("share", "%") { Value = 95 };
                ratio.Compare(Enumerable.Repeat(sustained ? 90.0 : 50.0, 2).Concat(Enumerable.Repeat(50.0, 12)), true);
                Check(ratio.Median == 50 && (ratio.Alert != null) == sustained, "reasoning share needs three changes");
            }
        }

        private static void Comparisons()
        {
            var calls = Enumerable.Range(1, 32).Select(Make).ToList();
            calls[12].Req.Transport = "HTTP";
            calls[13].Req.Effort = "low";
            calls[14].Req.Path = "/responses/compact";
            calls[15].Use.Provider = "other";
            calls[16].Use.Role = "other";
            calls[17].Req.Model = calls[17].Use.Model = "other";
            calls[18].Use.Cached = 0;
            calls[19].Use.Input = 100000;
            calls[20].Use.Raw = true;
            calls[21].Req.HttpStatus = 503;
            calls[22].Req.Server = "other";
            calls[23].Use.Model = "other";
            calls[24].Use = null;
            calls[25].Req = null;
            calls[26].Use.Output = 0;
            calls[27].Use.Cached = 11000;
            calls[28].Use.Utc = Start.AddMinutes(30); // Completes exactly at the test request's start.
            var current = calls[29];
            current.Item.Utc = current.Utc.AddSeconds(8);
            current.Use.Utc = current.Utc.AddSeconds(40);
            current.Use.Reasoning = null;
            calls[30].Item = null;
            calls[31].Use.Output = 20;
            var unnamed = Make(33);
            unnamed.Use.Model = "";
            calls.Add(unnamed);
            new Analyzer(null).Analyze(calls.AsEnumerable().Reverse().ToList(), Now);
            var p = current.Perf;
            Check(p.First.Reference.Length == 12 && p.First.Median == 2 && p.First.Value == 8 && p.First.Alert != null,
                "separate groups, reject simultaneous and future completions");
            Check(p.Speed.Reference.Length == 12 && p.Speed.Median == 20 && p.Speed.Value == 5 && p.Speed.Alert != null,
                "speed reference");
            Check(!p.Reason.Value.HasValue && !calls[30].Perf.First.Value.HasValue, "missing metrics");
            Check(!calls[31].Perf.Speed.Ready && !calls[31].Perf.Reason.Value.HasValue, "short output, invalid reasoning");
            Check(!String.IsNullOrEmpty(unnamed.Perf.Excluded) && !unnamed.Perf.Speed.Ready, "missing model");
            Check(calls.Skip(20).Take(8).All(c => !c.Perf.Flagged && !String.IsNullOrEmpty(c.Perf.Excluded)),
                "incomplete, failed or mismatched calls");
        }

        private static void Persistence()
        {
            string dir = Path.Combine(Path.GetTempPath(), "route-tests-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, "baseline-v1.tsv");
            try
            {
                var history = Enumerable.Range(1, 12).Select(Make).ToList();
                foreach (Call c in history)
                    c.Timing = new TurnTiming { Thread = c.Thread, Turn = c.Turn, Utc = c.Use.Utc, FirstTokenMs = 1000 };
                var analyzer = new Analyzer(dir);
                analyzer.Analyze(history.Take(8).ToList(), Now);
                analyzer.Analyze(history.Skip(4).ToList(), Now);
                var current = Make(20);
                var next = Make(21);
                next.Req.Turn = next.Use.Turn = next.Item.Turn = current.Turn;
                next.Timing = current.Timing = new TurnTiming { Thread = current.Thread, Turn = current.Turn,
                    Utc = next.Use.Utc, FirstTokenMs = 6000 };
                history[11].Item = null; // Re-reading a trace without its item must preserve its saved latency.
                new Analyzer(dir).Analyze(new List<Call> { next, history[11], current }, Now);
                Check(current.Perf.Turn.Reference.Length == 12 && current.Perf.Turn.Median == 1 &&
                    current.Perf.Turn.Alert != null && next.Perf.Turn.Value == 6 && next.Perf.Turn.Alert == null,
                    "one alert per turn");
                Check(current.Perf.First.Reference.Length == 12, "first-item reference survives restart");
                string text = File.ReadAllText(path);
                Check(!text.Contains("private-"), "no session IDs, response IDs or hostnames on disk");
                var store = new SampleStore(dir);
                store.Load(Now);
                Check(store.Values.Count(s => s.IsTurn) == 13 && store.Values.Count(s => !s.IsTurn) == 14,
                    "deduplicate overlapping batches and restarts");
                Check(Sample.Decode("bad") == null && Sample.Decode("r1/2\tx\t1\t2\t0\t0\t1\t0\t0") == null,
                    "reject malformed storage");
                current.Req.Server = "different";
                new Analyzer(dir).Analyze(new List<Call> { current, next }, Now);
                store = new SampleStore(dir);
                store.Load(Now);
                Check(store.Values.Count(s => s.IsTurn) == 12 && !store.Values.Any(s => s.Key == current.Key),
                    "late model mismatch withdraws both request and turn");
                store.Save(Now.AddDays(31));
                Check(!store.Values.Any(), "retention");
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                if (Directory.Exists(dir)) Directory.Delete(dir);
            }
        }
    }
}
