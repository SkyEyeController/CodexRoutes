using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace CodexRoutes
{
    // Each event is a client trace, not proof of a successful response or of an upstream deployment.
    internal sealed class Request
    {
        public long Id;
        public DateTime Utc;
        public string Thread, Turn, Model, Effort, Path, Transport, Address, Server, Evidence;
        public int? HttpStatus;
        public bool ReportOnly;
    }

    // Candidate output-item starts. The first per request is selected across polling batches.
    internal sealed class FirstItem
    {
        public string Thread, Turn, Kind;
        public DateTime Utc;
        public long Id;
    }

    internal sealed class Requests
    {
        private readonly string home;
        private string current;
        private long cursor;
        public string Status { get; private set; }
        public bool Available { get; private set; }
        public List<FirstItem> FirstItems { get; private set; }
        public Requests(string codexHome) { home = codexHome; FirstItems = new List<FirstItem>(); }

        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly Regex Span = new Regex(
            @"\bmodel_client\.stream_responses_(websocket|api)\{([^{}]{1,1200})\}", RegexOptions.Compiled);
        private static readonly Regex IdPattern = new Regex(@"^[A-Za-z0-9_-]{1,100}$");
        private static readonly Regex Endpoint = new Regex(
            @"(?:^|\s)endpoint=""?(/(?:responses(?:/compact)?|chat/completions))""?(?=\s|$)");
        private static readonly Regex Address = new Regex(
            @"\burl=""?((?:https?|wss?)://[A-Za-z0-9.-]+(?::\d{1,5})?/(?:[a-zA-Z0-9._~%/-]+/)?(?:responses(?:/compact)?|chat/completions))(?=[""?\s#]|$)");
        private static readonly Regex Field = new Regex(
            @"(?:^|[\s{])(?<name>model|turn\.id|turn_id|codex.turn.reasoning_effort|transport|websocket\.warmup)=""?(?<value>[a-zA-Z0-9_./:+-]{1,140})""?(?=[\s}]|$)", RegexOptions.Compiled);

        private const string ModelPattern = @"([a-zA-Z0-9][a-zA-Z0-9_.:/+-]{0,127})";
        private static readonly Regex ServerEvent = new Regex(
            @"(?:^|: )server reported model " + ModelPattern +
            @" (?:\(matches requested model\)|while requested model was " + ModelPattern + @")\s*$");
        private static readonly Regex Header = new Regex(
            @"""(?:x-)?openai-model""\s*:\s*""" + ModelPattern + @"""", RegexOptions.IgnoreCase);
        private static readonly Regex OutputItem = new Regex(
            @": Output item item_type=(?<quote>""?)(?<kind>reasoning|message|custom_tool_call|function_call)\k<quote>(?=\s|$)",
            RegexOptions.Compiled);
        private static readonly Regex ResponseStatus = new Regex(
            @"(?:^|\s)status=([1-5][0-9]{2})(?=\s|$)");

        private static string SafeName(string value)
        {
            return String.IsNullOrEmpty(value) || value.StartsWith("sk-", StringComparison.OrdinalIgnoreCase)
                || value.Contains("://") || value.Contains("..") ? null : value;
        }

        internal static string HeaderModel(string line)
        {
            int start = line.IndexOf("headers=", StringComparison.Ordinal);
            return start < 0 ? null : SafeName(Header.Match(line, start).Groups[1].Value);
        }

        internal static int? ParseHttpStatus(string line)
        {
            if (String.IsNullOrEmpty(line)) return null;
            int headers = line.IndexOf("headers=", StringComparison.Ordinal);
            Match match = ResponseStatus.Match(line, 0, headers < 0 ? line.Length : headers);
            if (!match.Success) return null;
            return Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        internal static FirstItem ParseItem(long id, DateTime utc, string thread, string text)
        {
            if (String.IsNullOrEmpty(thread) || !IdPattern.IsMatch(thread) || String.IsNullOrEmpty(text)) return null;
            // A second trace for the completed item looks similar, but is too late to time its start.
            if (text.Contains("output_item_done") || text.Contains("codex.response.receive_wait_ms=")) return null;
            Match item = OutputItem.Match(text);
            if (!item.Success) return null;
            string prefix = text.Substring(0, item.Index);
            string turn = Last(prefix, "turn.id") ?? Last(prefix, "turn_id");
            if (String.IsNullOrEmpty(turn) || !IdPattern.IsMatch(turn)) return null;
            return new FirstItem { Id = id, Utc = utc, Thread = thread, Turn = turn, Kind = item.Groups["kind"].Value };
        }

        internal static Request ParseReport(long id, DateTime utc, string thread, string text)
        {
            if (String.IsNullOrEmpty(thread) || !IdPattern.IsMatch(thread) || String.IsNullOrEmpty(text)) return null;
            var match = ServerEvent.Match(text);
            if (!match.Success) return null;
            string server = SafeName(match.Groups[1].Value);
            if (server == null) return null;
            return new Request {
                Id = id, Utc = utc, Thread = thread, Turn = Last(text, "turn.id") ?? Last(text, "turn_id"),
                Server = server, Evidence = "Codex 服务端模型日志", ReportOnly = true,
                Model = SafeName(match.Groups[2].Value) ?? Last(text, "model")
            };
        }

        private static string Last(string fields, string name)
        {
            string value = null;
            foreach (Match match in Field.Matches(fields))
                if (match.Groups["name"].Value == name) value = match.Groups["value"].Value;
            return SafeName(value);
        }

        // Drop all credentials and query parameters. Keep only known API path segments.
        internal static string SafeAddress(string s)
        {
            Match m = Address.Match(s);
            if (!m.Success) return null;
            Uri uri;
            if (!Uri.TryCreate(m.Groups[1].Value, UriKind.Absolute, out uri) || uri.UserInfo.Length != 0) return null;
            string path = Regex.Replace(uri.AbsolutePath, @"[^/]+", match =>
                Regex.IsMatch(match.Value, @"^(v[0-9]{1,2}|backend-api|openai|codex|api|responses|compact|chat|completions)$")
                ? match.Value : "…");
            return uri.GetLeftPart(UriPartial.Authority) + path;
        }

        internal static Request Parse(long id, DateTime time, string thread, string text)
        {
            if (String.IsNullOrEmpty(thread) || !IdPattern.IsMatch(thread) || String.IsNullOrEmpty(text)) return null;
            MatchCollection spans = Span.Matches(text);
            Match endpoint = Endpoint.Match(text);
            if (spans.Count == 0 || !endpoint.Success) return null;
            Match span = spans[spans.Count - 1];
            string fields = span.Groups[2].Value;
            bool ws = span.Groups[1].Value == "websocket";
            string warmup = Last(fields, "websocket.warmup");
            if (warmup == "true" || (ws && warmup != "false")) return null;
            string model = Last(fields, "model");
            if (String.IsNullOrEmpty(model)) return null;
            string prefix = text.Substring(0, span.Index);
            return new Request {
                Id = id, Utc = time, Thread = thread, Model = model,
                Turn = Last(prefix, "turn.id") ?? Last(prefix, "turn_id"),
                Effort = Last(prefix, "codex.turn.reasoning_effort"),
                Transport = ws ? "WebSocket" : "HTTP",
                Path = endpoint.Groups[1].Value, Address = SafeAddress(text)
            };
        }

        private static string FindDb(string path)
        {
            if (!Directory.Exists(path)) return null;
            return Directory.EnumerateFiles(path, "logs_*.sqlite")
                .Where(p => Regex.IsMatch(Path.GetFileName(p), @"^logs_\d+\.sqlite$"))
                .OrderByDescending(p => File.GetLastWriteTimeUtc(p)).FirstOrDefault();
        }

        private const string Query =
            "SELECT id,ts,ts_nanos,thread_id,target," +
            "substr(feedback_log_body,1,12000) FROM logs WHERE id > {0} AND id <= {1} " +
            "AND thread_id IS NOT NULL AND (" +
            "(target='feedback_tags' AND instr(feedback_log_body,'model_client.stream_responses_')>0 " +
            "AND instr(feedback_log_body,'endpoint=')>0) OR " +
            "(target='codex_http_client::client' AND instr(feedback_log_body,'model_client.stream_responses_api')>0 " +
            "AND (instr(feedback_log_body,'url=')>0 OR instr(feedback_log_body,'status=')>0)) OR " +
            "(target='codex_core::stream_events_utils' AND instr(feedback_log_body,': Output item item_type=')>0 " +
            "AND instr(feedback_log_body,'output_item_done')=0 AND instr(feedback_log_body,'codex.response.receive_wait_ms=')=0) OR " +
            "(target LIKE 'codex_core::%' AND instr(feedback_log_body,'server reported model ')>0)) ORDER BY id";

        // Read only the committed WAL view. Don't use immutable=1 on a live database.
        public List<Request> Poll()
        {
            var result = new List<Request>();
            FirstItems = new List<FirstItem>();
            Available = false;
            try
            {
                string path = FindDb(home);
                if (path == null) { Status = "未找到请求库"; return result; }
                using (var db = new ReadDb(path))
                {
                    long max = 0;
                    db.Each("SELECT max(id) FROM logs", row => max = ReadDb.Number(row, 0));
                    bool reset = path != current || max < cursor || cursor == 0;
                    if (reset) http.Clear();
                    long start = reset ? Math.Max(0, max - 250000) : cursor;
                    if (max > start)
                    {
                        db.Each(String.Format(CultureInfo.InvariantCulture, Query, start, max), row => {
                            string thread = ReadDb.Text(row, 3);
                            string body = ReadDb.Text(row, 5);
                            var utc = Epoch.AddSeconds(ReadDb.Number(row, 1)).AddTicks(ReadDb.Number(row, 2) / 100);
                            string target = ReadDb.Text(row, 4);
                            if (target == "codex_core::stream_events_utils")
                            {
                                var item = ParseItem(ReadDb.Number(row, 0), utc, thread, body);
                                if (item != null) { FirstItems.Add(item); return; }
                            }
                            if (target.StartsWith("codex_core::", StringComparison.Ordinal))
                            {
                                var report = ParseReport(ReadDb.Number(row, 0), utc, thread, body);
                                if (report != null) result.Add(report);
                                return;
                            }
                            if (target == "codex_http_client::client")
                            {
                                string address = SafeAddress(body);
                                int? status = ParseHttpStatus(body);
                                if (address != null || status.HasValue) http[thread] = new Http { At = utc, Address = address,
                                    Server = HeaderModel(body), Status = status,
                                    Turn = Last(body, "turn.id") ?? Last(body, "turn_id") };
                                return;
                            }
                            var r = Parse(ReadDb.Number(row, 0), utc, thread, body);
                            if (r == null) return;
                            Http h;
                            // HTTP records are emitted as adjacent events by the same turn.
                            if (r.Transport == "HTTP" && r.Turn != null && http.TryGetValue(thread, out h) &&
                                h.Turn == r.Turn && utc >= h.At && (utc - h.At).TotalMilliseconds < 100)
                            {
                                r.Address = h.Address ?? r.Address;
                                r.Server = h.Server;
                                r.HttpStatus = h.Status;
                                if (r.Server != null) r.Evidence = "HTTP 响应头";
                                http.Remove(thread);
                            }
                            result.Add(r);
                        });
                    }
                    cursor = max;
                    current = path;
                }
                Available = true;
                Status = "请求库在线";
            }
            catch (DbError e) { Status = "请求库暂不可读 (" + e.Code + ")"; }
            catch (DllNotFoundException) { Status = "缺少系统 SQLite"; }
            catch (EntryPointNotFoundException) { Status = "系统 SQLite 版本过低"; }
            catch (IOException) { Status = "请求库读取中断"; }
            catch (UnauthorizedAccessException) { Status = "请求库无读取权限"; }
            catch (ArgumentOutOfRangeException) { Status = "请求库时间字段异常"; }
            if (!Available) { result.Clear(); FirstItems.Clear(); }
            if (http.Count > 128) http.Clear();
            return result;
        }

        private class Http { public DateTime At; public string Address, Turn, Server; public int? Status; }
        private readonly Dictionary<string, Http> http = new Dictionary<string, Http>();
    }

    internal sealed class DbError : Exception
    {
        public readonly int Code;
        public DbError(int code) { Code = code; }
    }

    // Windows 10/11 system SQLite. Never issue a write statement or open a DB with CREATE.
    internal sealed class ReadDb : IDisposable
    {
        private const string Sql = "winsqlite3.dll";
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_busy_timeout(IntPtr db, int ms);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int size, out IntPtr stmt, IntPtr tail);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl, EntryPoint = "sqlite3_column_int64")]
        internal static extern long Number(IntPtr stmt, int column);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr sqlite3_column_text(IntPtr stmt, int column);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_column_bytes(IntPtr stmt, int column);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Sql, CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_close(IntPtr db);

        private IntPtr db;
        public ReadDb(string path)
        {
            int rc = sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out db, 1 /* SQLITE_OPEN_READONLY */, IntPtr.Zero);
            if (rc != 0) { Dispose(); throw new DbError(rc); }
            sqlite3_busy_timeout(db, 120);
        }

        internal static string Text(IntPtr stmt, int column)
        {
            IntPtr p = sqlite3_column_text(stmt, column);
            if (p == IntPtr.Zero) return null;
            int n = sqlite3_column_bytes(stmt, column);
            byte[] bytes = new byte[n];
            Marshal.Copy(p, bytes, 0, n);
            return Encoding.UTF8.GetString(bytes);
        }

        internal void Each(string query, Action<IntPtr> visitor)
        {
            IntPtr stmt;
            int rc = sqlite3_prepare_v2(db, Encoding.UTF8.GetBytes(query + "\0"), -1, out stmt, IntPtr.Zero);
            if (rc != 0) throw new DbError(rc);
            try
            {
                while ((rc = sqlite3_step(stmt)) == 100) visitor(stmt);
                if (rc != 101) throw new DbError(rc);
            }
            finally { sqlite3_finalize(stmt); }
        }
        public void Dispose()
        {
            if (db != IntPtr.Zero) { sqlite3_close(db); db = IntPtr.Zero; }
        }
    }
}
