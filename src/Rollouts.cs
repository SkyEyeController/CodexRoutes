using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CodexRoutes
{
    internal sealed class Usage
    {
        public DateTime Utc;
        public string Thread = "", Turn = "", RootTurn = "", Response = "", Model = "";
        public string Provider = "", ContextModel = "", Effort = "", Role = "";
        public long Total, Input, Cached, Output;
        public long? Reasoning;
        public bool Raw;
    }

    internal sealed class TurnTiming
    {
        public string Thread, Turn;
        public long FirstTokenMs;
        public DateTime Utc;
    }

    // A single reader owns these cursors. Never retain a JSON object, prompt, or tool call.
    internal sealed class Rollouts
    {
        private const int Window = 4 * 1024 * 1024;
        private const int MaxLine = 128 * 1024;
        private const int MaxRecords = 4096;
        private readonly string directory;
        private readonly byte[] buffer = new byte[Window];
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { RecursionLimit = 48, MaxJsonLength = MaxLine };
        private readonly Dictionary<string, Cursor> cursors = new Dictionary<string, Cursor>(StringComparer.OrdinalIgnoreCase);
        private static readonly Regex Label = new Regex(@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
        private static readonly Regex ModelName = new Regex(@"\A[a-zA-Z0-9][a-zA-Z0-9_.:/+-]{0,127}\z", RegexOptions.CultureInvariant);

        private sealed class Cursor
        {
            public long Position, Length = -1;
            public DateTime Created;
            public bool Skip, Pending, Child, HeadRead, HasInheritedHistory;
            public string LocalTurn = "";
            public string Thread = "", Provider = "", Turn = "", RootTurn = "", Model = "", Effort = "";
        }

        public string Status { get; private set; }
        public List<TurnTiming> Timings { get; private set; }

        public Rollouts(string codexHome)
        {
            directory = Path.Combine(codexHome, "sessions");
            Status = "等待会话记录";
            Timings = new List<TurnTiming>();
        }

        private static void Discover(DirectoryInfo dir, List<FileInfo> files, int depth, ref int failures)
        {
            try
            {
                foreach (FileInfo file in dir.EnumerateFiles("rollout-*.jsonl"))
                    if ((file.Attributes & FileAttributes.ReparsePoint) == 0) files.Add(file);
                if (depth > 0)
                    foreach (DirectoryInfo child in dir.EnumerateDirectories())
                        if ((child.Attributes & FileAttributes.ReparsePoint) == 0)
                            Discover(child, files, depth - 1, ref failures);
            }
            catch (IOException) { failures++; }
            catch (UnauthorizedAccessException) { failures++; }
        }

        public List<Usage> Poll()
        {
            Timings = new List<TurnTiming>();
            var records = new Dictionary<string, Usage>(StringComparer.Ordinal);
            if (!Directory.Exists(directory))
            {
                Status = "未找到会话目录";
                return new List<Usage>();
            }
            int failures = 0, active = 0;
            var files = new List<FileInfo>();
            Discover(new DirectoryInfo(directory), files, 4, ref failures);
            files.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            var threshold = DateTime.UtcNow.AddDays(-1);
            long budget = 16L * Window;
            var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FileInfo file in files)
            {
                string path = file.FullName;
                live.Add(path);
                try
                {
                    // NTFS directory enumeration may return the previous size for
                    // a file with an active writer. Ask for its own attributes.
                    file.Refresh();
                    if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    Cursor c;
                    if (!cursors.TryGetValue(path, out c))
                    {
                        c = cursors[path] = new Cursor { Created = file.CreationTimeUtc };
                        // Keep sizes even for dormant sessions. An open Windows log may
                        // grow before its last-write timestamp has been refreshed.
                        if (file.LastWriteTimeUtc < threshold)
                        {
                            c.Length = c.Position = file.Length;
                        }
                    }
                    if (file.LastWriteTimeUtc >= threshold) active++;
                    if (budget <= 0 || records.Count + Timings.Count >= MaxRecords) continue;
                    if (file.CreationTimeUtc != c.Created)
                        c = cursors[path] = new Cursor { Created = file.CreationTimeUtc };
                    // Windows may publish an updated modification time after the data
                    // has already been read. That alone does not imply a rewrite.
                    if (!c.Pending && file.Length == c.Length) continue;
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    {
                        long end = stream.Length;
                        if (end < c.Length)
                            c = cursors[path] = new Cursor { Created = file.CreationTimeUtc };
                        if (c.Length < 0)
                        {
                            c.Position = Math.Max(0, end - Window);
                            if (c.Position > 0)
                            {
                                stream.Position = c.Position - 1;
                                c.Skip = stream.ReadByte() != 10;
                            }
                        }
                        if (c.Position > 0 && !c.HeadRead)
                        {
                            // A resumed turn can start before the tail window.
                            int head = Load(stream, 0, (int)Math.Min(end, MaxLine));
                            budget -= head;
                            Consume(c, head, null);
                        }
                        c.HeadRead = true;
                        int count = Load(stream, c.Position, (int)Math.Min(end - c.Position, Window));
                        budget -= count;
                        int consumed = Consume(c, count, records);
                        c.Pending = c.Position + count < end || records.Count + Timings.Count >= MaxRecords;
                        c.Position += consumed;
                        c.Length = end;
                    }
                }
                catch (IOException) { failures++; }
                catch (UnauthorizedAccessException) { failures++; }
            }
            if (failures == 0 && cursors.Count > live.Count)
                foreach (string key in new List<string>(cursors.Keys))
                    if (!live.Contains(key)) cursors.Remove(key);

            Status = "近 24 小时活跃文件 " + active + (failures == 0 ? "" : "，暂不可读 " + failures);
            var result = new List<Usage>(records.Values);
            result.Sort((a, b) => a.Utc.CompareTo(b.Utc));
            Timings.Sort((a, b) => a.Utc.CompareTo(b.Utc));
            return result;
        }

        private int Load(FileStream stream, long offset, int count)
        {
            stream.Position = offset;
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, read, count - read);
                if (n == 0) break;
                read += n;
            }
            return read;
        }

        // Work in bytes, advancing only through complete lines. An unfinished UTF-8
        // sequence is re-read with the rest of the line on the next append.
        private int Consume(Cursor c, int count, Dictionary<string, Usage> records)
        {
            int offset = 0;
            bool skip = records != null && c.Skip;
            try
            {
                while (offset < count)
                {
                    int lf = Array.IndexOf(buffer, (byte)10, offset, count - offset);
                    if (lf < 0)
                    {
                        if (skip || count - offset > MaxLine)
                        {
                            if (records != null) c.Skip = true;
                            return count;
                        }
                        return offset;
                    }
                    if (!skip && lf - offset <= MaxLine)
                        Parse(c, offset, lf - offset, records);
                    skip = false;
                    if (records != null) c.Skip = false;
                    offset = lf + 1;
                    if (records != null && records.Count + Timings.Count >= MaxRecords) break;
                }
                return offset;
            }
            finally { Array.Clear(buffer, 0, count); }
        }

        private void Parse(Cursor c, int offset, int count, Dictionary<string, Usage> records)
        {
            string line = Encoding.UTF8.GetString(buffer, offset, count);
            if (line.IndexOf("\"session_meta\"", StringComparison.Ordinal) < 0 &&
                line.IndexOf("\"thread_settings_applied\"", StringComparison.Ordinal) < 0 &&
                line.IndexOf("\"turn_context\"", StringComparison.Ordinal) < 0 &&
                line.IndexOf("\"task_complete\"", StringComparison.Ordinal) < 0 &&
                line.IndexOf("\"token_usage_record\"", StringComparison.Ordinal) < 0 &&
                line.IndexOf("\"raw_response_completed\"", StringComparison.Ordinal) < 0) return;

            Dictionary<string, object> row;
            try { row = json.DeserializeObject(line.TrimStart('\uFEFF')) as Dictionary<string, object>; }
            catch (ArgumentException) { return; }
            catch (InvalidOperationException) { return; }
            catch (FormatException) { return; }
            catch (OverflowException) { return; }
            var p = Child(row, "payload");
            if (p == null) return;
            string type = Text(row, "type"), ev = type == "event_msg" ? Text(p, "type") : "";
            string thread = Text(p, "thread_id");
            if (type == "session_meta")
            {
                // Forks can include another session_meta from their parent's history.
                if (c.Thread != "")
                {
                    if (Text(p, "id") != c.Thread)
                    {
                        c.HasInheritedHistory = true;
                        c.LocalTurn = "";
                    }
                    return;
                }
                c.Thread = Text(p, "id");
                c.Provider = Text(p, "model_provider");
                c.Child = Text(p, "parent_thread_id") != "";
                return;
            }
            if (thread != "" && c.Thread != "" && thread != c.Thread) return;
            if (ev == "thread_settings_applied")
            {
                string provider = Text(Child(p, "thread_settings"), "model_provider_id");
                if (provider != "") c.Provider = provider;
                return;
            }
            if (type == "turn_context")
            {
                c.Turn = Text(p, "turn_id");
                c.RootTurn = Text(p, "root_turn_id");
                c.Model = Text(p, "model");
                c.Effort = Text(p, "effort");
                return;
            }
            bool raw = ev == "raw_response_completed";
            if (records == null || (!raw && type != "token_usage_record" && ev != "task_complete")) return;
            DateTime utc;
            if (!DateTime.TryParse(Value(row, "timestamp") as string, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc)) return;

            if (ev == "task_complete")
            {
                string turn = Text(p, "turn_id");
                long? ms = OptionalNumber(p, "time_to_first_token_ms");
                if (!ms.HasValue || ms.Value < 0 || turn == "" || c.Thread == "") return;
                // A fork copies completed turns from its parent. When the event has
                // no thread ID, require independent evidence that the turn is local.
                if (thread == "" && (c.Child || c.HasInheritedHistory) && turn != c.LocalTurn) return;
                Timings.Add(new TurnTiming { Thread = c.Thread, Turn = turn, FirstTokenMs = ms.Value, Utc = utc });
                return;
            }
            string response = Text(p, "response_id");
            if (response == "" || (raw && records.ContainsKey(response))) return;
            if (!raw && thread != "" && thread == c.Thread) c.LocalTurn = Text(p, "turn_id");
            var guardian = raw ? Child(p, "guardian") : null;
            var usage = Child(p, raw ? "token_usage" : "usage");
            var item = new Usage {
                Utc = utc, Raw = raw, Response = response, Provider = c.Provider,
                Thread = thread, Turn = Text(p, "turn_id"), RootTurn = Text(p, "root_turn_id"),
                Model = Text(guardian ?? p, "model"),
                Total = Number(usage, "total_tokens"), Input = Number(usage, "input_tokens"),
                Cached = Number(usage, "cached_input_tokens"), Output = Number(usage, "output_tokens"),
                Reasoning = OptionalNumber(usage, "reasoning_output_tokens")
            };
            if (guardian != null)
            {
                // This is logged in the parent's file, not the reviewer's own turn.
                item.RootTurn = Text(guardian, "parent_turn_id");
                item.Role = "自动审核";
            }
            else
            {
                if (item.Thread == "") item.Thread = c.Thread;
                if (item.Turn != "" && item.Turn == c.Turn)
                {
                    item.ContextModel = c.Model;
                    item.Effort = c.Effort;
                    if (item.RootTurn == "") item.RootTurn = c.RootTurn;
                }
                bool sub = c.Child || (item.RootTurn != "" && item.Turn != "" && item.RootTurn != item.Turn);
                item.Role = item.Model == "codex-auto-review" || item.ContextModel == "codex-auto-review"
                    ? "自动审核" : sub ? "子代理" : "主会话";
            }
            records[response] = item;
        }

        private static object Value(Dictionary<string, object> obj, string key)
        {
            object value;
            return obj != null && obj.TryGetValue(key, out value) ? value : null;
        }

        private static Dictionary<string, object> Child(Dictionary<string, object> obj, string key)
        {
            return Value(obj, key) as Dictionary<string, object>;
        }

        private static string Text(Dictionary<string, object> obj, string key)
        {
            string s = Value(obj, key) as string;
            if (String.IsNullOrEmpty(s) || s.Length > 128 || s.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
                || s.Contains("://") || s.Contains("..")) return "";
            return (key == "model" ? ModelName : Label).IsMatch(s) ? s : "";
        }

        private static long Number(Dictionary<string, object> obj, string key)
        {
            return Math.Max(0L, OptionalNumber(obj, key) ?? 0L);
        }

        private static long? OptionalNumber(Dictionary<string, object> obj, string key)
        {
            object n = Value(obj, key);
            return n is long || n is int ? Convert.ToInt64(n) : (long?)null;
        }
    }
}
