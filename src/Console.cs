using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexRoutes
{
    // One JSON object per line. A second line with the same key updates the first.
    internal static class ConsoleProgram
    {
        public static int Main(string[] args)
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            int limit = 12;
            int seconds = 0;
            bool watch = false, anomalies = false, memory = false;
            string filter = "";
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--watch") watch = true;
                else if (args[i] == "--anomalies") anomalies = true;
                else if (args[i] == "--memory") memory = true;
                else if (args[i] == "--once") watch = false;
                else if (args[i] == "--filter" && i + 1 < args.Length) filter = args[++i];
                else if (args[i] == "--seconds" && i + 1 < args.Length &&
                         Int32.TryParse(args[++i], out seconds) && seconds > 0) watch = true;
                else if (args[i] == "--limit" && i + 1 < args.Length &&
                         Int32.TryParse(args[++i], out limit) && limit >= 0 && limit <= 1500) { }
                else
                {
                    Console.Error.WriteLine("RouteCli [--once|--watch|--seconds N] [--limit 0..1500] [--filter 模型名或会话ID] [--anomalies] [--memory]");
                    return 2;
                }
            }
            var monitor = new Monitor(Monitor.DefaultHome, memory ? null : DataFiles.DefaultDirectory);
            var json = new JavaScriptSerializer();
            Dictionary<string, string> previous = null;
            string status = null;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            do
            {
                Snapshot snapshot = monitor.Poll();
                if (status != snapshot.Status)
                {
                    Console.Error.WriteLine(snapshot.Status);
                    status = snapshot.Status;
                }
                if (snapshot.Updated)
                {
                    var current = new Dictionary<string, string>();
                    var rows = snapshot.Items.Where(c => (!anomalies || c.Anomaly) && c.Matches(filter)).ToList();
                    foreach (Call c in rows)
                    {
                        current.Add(c.Key, json.Serialize(new {
                            key = c.Req == null ? "usage-" + Call.Short(c.Use.Response) : c.Key,
                            local_time = c.Utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
                            thread = c.ShortId, turn = Call.Short(c.Turn), role = c.Role, state = c.State,
                            request_model = c.RequestModel, server_model = c.ServerModel,
                            evidence = c.Evidence, usage_model = c.UsageModel,
                            endpoint = c.Endpoint, transport = c.Protocol, effort = c.Effort,
                            http_url = c.Req == null ? null : c.Req.Address,
                            provider = c.Use == null ? null : c.Use.Provider,
                            http_status = c.Req == null ? null : c.Req.HttpStatus,
                            total_tokens = c.Use == null ? (long?)null : c.Use.Total,
                            input_tokens = c.Use == null ? (long?)null : c.Use.Input,
                            cached_input_tokens = c.Use == null ? (long?)null : c.Use.Cached,
                            output_tokens = c.Use == null ? (long?)null : c.Use.Output,
                            reasoning_tokens = c.Use == null ? null : c.Use.Reasoning,
                            turn_first_token_ms = c.Timing == null ? (long?)null : c.Timing.FirstTokenMs,
                            first_item_kind = c.Perf.Kind,
                            first_item_seconds = c.Perf.First.Value,
                            elapsed_seconds = c.Perf.Seconds,
                            output_tokens_per_second = c.Perf.Speed.Value,
                            reasoning_percent = c.Perf.Reason.Value,
                            anomaly = c.Anomaly, performance = c.Perf.Summary,
                            references = c.Perf.Metrics.Select(m => new { metric = m.Name, unit = m.Unit,
                                samples = m.Reference.Length, median = m.Median, alert = m.Alert }).ToArray()
                        }));
                    }
                    var output = previous == null ? rows.Take(limit) : rows.Where(c =>
                        !previous.ContainsKey(c.Key) || previous[c.Key] != current[c.Key]);
                    foreach (Call c in output.Reverse()) Console.WriteLine(current[c.Key]);
                    previous = current;
                }
                if (seconds > 0 && elapsed.Elapsed.TotalSeconds >= seconds) break;
                if (watch) System.Threading.Thread.Sleep(1000);
            } while (watch);
            return 0;
        }
    }
}
