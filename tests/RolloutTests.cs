using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexRoutes
{
    internal static class RolloutTests
    {
        private static void Check(bool ok, string reason)
        {
            if (!ok) throw new Exception("Rollouts: " + reason);
        }

        private static string Line(string type, object payload)
        {
            return new JavaScriptSerializer().Serialize(new {
                type, timestamp = "2026-01-01T12:23:08+08:00", payload
            }) + "\r\n";
        }

        public static void Run()
        {
            string home = Path.Combine(Path.GetTempPath(), "routes-" + Guid.NewGuid().ToString("N"));
            string dir = Path.Combine(home, "sessions");
            string path = Path.Combine(dir, "rollout-test.jsonl");
            string header = Line("session_meta", new { id = "th", model_provider = "custom", parent_thread_id = "parent" })
                + Line("session_meta", new { id = "parent", model_provider = "ignore" })
                + Line("turn_context", new { turn_id = "t", root_turn_id = "root", model = "requested", effort = "low" });
            string usage = Line("token_usage_record", new {
                thread_id = "th", turn_id = "t", response_id = "resp_a", model = "observed", ignored = "测试",
                usage = new { input_tokens = 80, cached_input_tokens = 15, output_tokens = 20,
                    reasoning_output_tokens = 13, total_tokens = 100 }
            });
            string raw = Line("event_msg", new {
                type = "raw_response_completed", response_id = "resp_a",
                guardian = new { model = "codex-auto-review", parent_turn_id = "root" },
                token_usage = new { output_tokens = 9, reasoning_output_tokens = 0 }
            });
            string complete = Line("event_msg", new {
                type = "task_complete", turn_id = "t", time_to_first_token_ms = 1250, duration_ms = 9000
            });
            Directory.CreateDirectory(dir);
            try
            {
                var reader = new Rollouts(home);
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
                {
                    Action<string> write = s => {
                        byte[] bytes = Encoding.UTF8.GetBytes(s);
                        file.Write(bytes, 0, bytes.Length);
                        file.Flush();
                    };
                    write(header + complete);
                    byte[] line = Encoding.UTF8.GetBytes(usage);
                    int cut = Array.IndexOf(line, Encoding.UTF8.GetBytes("测")[0]) + 1;
                    Check(cut > 0, "UTF-8 fixture");
                    file.Write(line, 0, cut);
                    file.Flush();
                    Check(reader.Poll().Count == 0, "partial UTF-8");
                    Check(reader.Timings.Count == 0, "inherited completion excluded");
                    file.Write(line, cut, line.Length - cut);
                    write(raw + usage);
                    var items = reader.Poll();
                    Check(items.Count == 1 && !items[0].Raw, "deduplication");
                    Usage item = items[0];
                    Check(item.Model == "observed" && item.ContextModel == "requested", "separate model fields");
                    Check(item.Role == "子代理" && item.Provider == "custom" && item.Effort == "low", "fork metadata");
                    Check(item.Utc.Kind == DateTimeKind.Utc && item.Utc.Hour == 4, "UTC");
                    Check(item.Total == 100 && item.Input == 80 && item.Cached == 15 && item.Output == 20, "usage");
                    Check(item.Reasoning == 13, "reasoning tokens in response usage");
                    write(complete + Line("event_msg", new { type = "task_complete", turn_id = "t" })
                        + Line("event_msg", new { type = "task_complete", turn_id = "t", time_to_first_token_ms = -1 })
                        + Line("event_msg", new { type = "task_complete", turn_id = "t",
                            thread_id = "parent", time_to_first_token_ms = 2222 }));
                    Check(reader.Poll().Count == 0 && reader.Timings.Count == 1, "timing only after usage");
                    TurnTiming timing = reader.Timings[0];
                    Check(timing.Thread == "th" && timing.Turn == "t" && timing.FirstTokenMs == 1250, "local timing");
                    Check(timing.Utc.Kind == DateTimeKind.Utc && timing.Utc.Hour == 4, "completion UTC");
                    Check(reader.Poll().Count == 0 && reader.Timings.Count == 0, "no replay with open writer");
                    write(new string('x', 200000));
                    Check(reader.Poll().Count == 0, "oversized partial line");
                    write("end\n" + raw.Replace("resp_a", "resp_b"));
                    items = reader.Poll();
                    Check(items.Count == 1 && items[0].Raw && items[0].Role == "自动审核", "raw review");
                    Check(items[0].Reasoning == 0, "explicit zero in raw token usage");
                    write(usage.Replace("reasoning_output_tokens", "ignored_counter").Replace("resp_a", "resp_missing"));
                    items = reader.Poll();
                    Check(items.Count == 1 && !items[0].Reasoning.HasValue, "missing reasoning stays unknown");
                    write(usage.Replace("observed", "sk-test-only").Replace("resp_a", "resp_c"));
                    items = reader.Poll();
                    Check(items.Count == 1 && items[0].Model == "", "sensitive label rejection");
                    file.SetLength(0);
                    file.Position = 0;
                    write(header + usage);
                    Check(reader.Poll().Count == 1, "truncation");
                }
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-7));
                reader = new Rollouts(home);
                Check(reader.Poll().Count == 0, "dormant file");
                File.AppendAllText(path, usage.Replace("resp_a", "resp_d"));
                var resumed = reader.Poll();
                Check(resumed.Count == 1 && resumed[0].ContextModel == "requested", "resumed file");
                File.AppendAllText(path, new string('x', 4500000) + "\n" + usage.Replace("resp_a", "resp_e"));
                var tail = new Rollouts(home).Poll();
                Check(tail.Count == 1 && tail[0].Response == "resp_e" && tail[0].ContextModel == "requested", "tail");
                File.WriteAllText(path, Line("session_meta", new { id = "main" }) + complete);
                reader = new Rollouts(home);
                Check(reader.Poll().Count == 0 && reader.Timings.Count == 1 && reader.Timings[0].Thread == "main",
                    "main session timing without usage");
            }
            finally
            {
                File.Delete(path);
                Directory.Delete(dir);
                Directory.Delete(home);
            }
        }
    }
}
