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
            if (args.Length > 0 && args[0] == "--proxy") return Proxy(args);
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
                    Console.Error.WriteLine("RouteCli --proxy <chatgpt|https://api.example.com/v1> [--seconds N]");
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

        // Separate entry point: no polling, account discovery or baseline writes.
        private static int Proxy(string[] args)
        {
            int seconds = 0;
            if (args.Length != 2 && (args.Length != 4 || args[2] != "--seconds" ||
                !Int32.TryParse(args[3], out seconds) || seconds < 1))
            {
                Console.Error.WriteLine("RouteCli --proxy <chatgpt|https://api.example.com/v1> [--seconds N]");
                return 2;
            }
            try
            {
                using (var proxy = new WireProxy(args[1] == "chatgpt" ? WireProxy.ChatGptBase : args[1]))
                using (var quit = new System.Threading.ManualResetEvent(false))
                {
                    proxy.Start();
                    Console.Error.WriteLine("通信分析已开启，仅向指定地址转发。临时 base_url = \"" + proxy.LocalBase + "\"");
                    Console.Error.WriteLine("请勿分享此地址。结束任务后先恢复原地址，再按 Ctrl+C 停止。");
                    ConsoleCancelEventHandler cancel = (sender, e) => { e.Cancel = true; quit.Set(); };
                    Console.CancelKeyPress += cancel;
                    try
                    {
                        var json = new JavaScriptSerializer();
                        var previous = new Dictionary<long, string>();
                        var elapsed = System.Diagnostics.Stopwatch.StartNew();
                        do
                        {
                            var current = new Dictionary<long, string>();
                            foreach (var r in proxy.Snapshot().Reverse())
                            {
                                string line = json.Serialize(new {
                                    key = r.Key, utc = r.Utc.ToString("o", CultureInfo.InvariantCulture),
                                    endpoint = r.Path, transport = r.Transport, http_status = r.Status == 0 ? (int?)null : r.Status,
                                    state = r.State, request_model = r.RequestModel, header_model = r.HeaderModel,
                                    body_model = r.BodyModel, different = r.Different, service_tier = r.Tier, effort = r.Effort,
                                    input_tokens = r.Input, cached_input_tokens = r.Cached, output_tokens = r.Output,
                                    reasoning_tokens = r.Reasoning, total_tokens = r.Total, first_response_ms = r.FirstMs,
                                    duration_ms = r.DurationMs, sent_bytes = r.Sent, received_bytes = r.Received, note = r.Note
                                });
                                string prior;
                                if (!previous.TryGetValue(r.Key, out prior) || prior != line) Console.WriteLine(line);
                                current.Add(r.Key, line);
                            }
                            previous = current;
                            if (seconds > 0 && elapsed.Elapsed.TotalSeconds >= seconds) break;
                        } while (proxy.Running && !quit.WaitOne(300));
                        return proxy.Running ? 0 : 1;
                    }
                    finally { Console.CancelKeyPress -= cancel; }
                }
            }
            catch (ArgumentException) { Console.Error.WriteLine("请使用 HTTPS 基础地址，不能包含密钥、查询参数或 /responses。"); return 2; }
            catch (Exception) { Console.Error.WriteLine("通信分析未能运行，请检查本地监听权限和输出。"); return 1; }
        }
    }
}
