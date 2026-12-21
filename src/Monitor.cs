using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace CodexRoutes
{
    internal sealed class Call
    {
        public Request Req;
        public Request Report;
        public Usage Use;
        public WireRow Wire;
        public bool WireOnly { get { return Wire != null && Req == null && Use == null; } }
        public int? HttpStatus { get { return Req != null && Req.HttpStatus.HasValue ? Req.HttpStatus :
            Wire != null && Wire.Status > 0 ? Wire.Status : (int?)null; } }
        public FirstItem Item;
        public TurnTiming Timing;
        public Performance Perf = new Performance();
        public bool Anomaly { get { return Perf.Flagged; } }
        public string FlagTip { get { return Perf.Summary; } }
        public string RateText
        {
            get
            {
                return Perf.Speed.Value.HasValue ? Perf.Speed.Value.Value.ToString("0.0", CultureInfo.InvariantCulture) : "—";
            }
        }
        public string KnownRole;
        public DateTime Utc { get { return Req != null ? Req.Utc : Use != null ? Use.Utc :
            Wire != null ? Wire.Utc : DateTime.MinValue; } }
        public string Thread { get { return Req != null ? Req.Thread : Use != null ? Use.Thread : ""; } }
        public string Turn { get { return Req != null ? Req.Turn : Use != null ? Use.Turn : ""; } }
        public string RequestModel { get { return Req != null ? Req.Model : Wire == null ? null : Wire.RequestModel; } }
        public string UsageModel { get { return Use == null || String.IsNullOrEmpty(Use.Model) ? null : Use.Model; } }
        private string LoggedModel { get { return Report != null ? Report.Server : Req == null ? null : Req.Server; } }
        public string ServerModel { get { return Wire == null ? LoggedModel : Wire.BodyModel ?? Wire.HeaderModel ?? LoggedModel; } }
        public string Evidence
        {
            get
            {
                if (Wire != null && Wire.BodyModel != null) return WireOnly ? "通信 · 响应体" : "响应体 · 已核对响应 ID";
                if (Wire != null && Wire.HeaderModel != null) return WireOnly ? "通信 · 响应头" : "响应头 · 已核对响应 ID";
                return Report != null ? Report.Evidence : Req == null ? null : Req.Evidence;
            }
        }
        public string Role
        {
            get
            {
                if (RequestModel == "codex-auto-review" || UsageModel == "codex-auto-review") return "自动审核";
                if (WireOnly) return "通信";
                if (Use != null && !String.IsNullOrEmpty(Use.Role)) return Use.Role;
                return KnownRole ?? "任务";
            }
        }
        public bool Compared { get { return !String.IsNullOrEmpty(RequestModel) && !String.IsNullOrEmpty(UsageModel); } }
        private bool excludedByMismatch;
        public bool Different { get { return excludedByMismatch || WireRow.Disagree(RequestModel, ServerModel) ||
            (Wire != null && (Wire.Different || WireRow.Disagree(LoggedModel, ServerModel) ||
                WireRow.Disagree(RequestModel, Wire.RequestModel))); } }
        public bool UsageDiff { get { return Compared && RequestModel != UsageModel; } }
        public string State
        {
            get
            {
                if (Different) return "模型不同";
                if (WireOnly) return Wire.State ?? "通信";
                if (ServerModel != null) return "已报告";
                if (Compared) return UsageDiff ? "用量有异" : "已匹配";
                if (Req == null) return "仅用量";
                return Use == null ? "仅请求" : "缺模型";
            }
        }
        public string Endpoint { get { return Req != null ? Req.Path : Wire == null ? null : Wire.Path; } }
        public string Protocol { get { return Req != null ? Req.Transport : Wire == null ? null : Wire.Transport; } }
        public string Effort { get { return Req != null && !String.IsNullOrEmpty(Req.Effort) ? Req.Effort :
            Use != null && !String.IsNullOrEmpty(Use.Effort) ? Use.Effort : Wire != null ? Wire.Effort : null; } }
        public string TimeText { get { return Utc.ToLocalTime().ToString("HH:mm:ss"); } }
        public string Tokens
        {
            get
            {
                long? total = Use != null && Use.Total > 0 ? Use.Total : Wire == null ? null : Wire.Total;
                return total.HasValue ? total.Value.ToString("#,0", CultureInfo.InvariantCulture) : "—";
            }
        }
        public string ShortId { get { return Short(Thread); } }
        public string Route { get { return Endpoint == null ? "—" : Endpoint + "  ·  " + (Protocol == "WebSocket" ? "WS" : Protocol); } }
        public string Key { get { return Req != null ? "r" + Req.Id.ToString() + "/" + Req.Utc.Ticks :
            Use != null ? "u" + Use.Response : Wire != null ? "w" + Wire.Key.ToString(CultureInfo.InvariantCulture) : ""; } }
        public string Note
        {
            get
            {
                if (Wire != null && Different) return "模型名称存在差异。实际发送 " + (Wire.RequestModel ?? "—") +
                    "，响应头 " + (Wire.HeaderModel ?? "—") + "，响应体 " + (Wire.BodyModel ?? "—") +
                    "，日志报告 " + (LoggedModel ?? "—") + "。名称差异无法证明降级。";
                if (Different) return Evidence + "中的模型名称与请求不同。别名或版本号也可能造成差异。";
                if (WireOnly) return Wire.Note ?? ("本机通信记录 · " + State +
                    "。未与用量日志关联，无法核实服务商内部路由。");
                if (ServerModel != null) return "模型名称来自" + Evidence + "，无法核实服务商内部的物理部署。";
                if (Wire != null) return "已按响应 ID 关联通信和用量记录，本次接口未报告模型名。";
                if (Use == null) return "已检测到请求，尚未匹配用量记录。中断或重试也可能出现此状态。";
                if (Req == null) return "仅找到响应后的用量记录，无法从这条记录确认请求路径。";
                if (UsageDiff) return "请求与用量记录的模型名不同，可能与别名、日志匹配误差等因素有关。";
                if (!Compared) return "用量记录未给出模型名称。";
                return "已匹配同一会话和轮次的用量记录。两处的模型名均来自客户端。";
            }
        }

        internal static string Short(string id)
        {
            if (String.IsNullOrEmpty(id)) return "—";
            return id.Length <= 8 ? id : id.Substring(id.Length - 8);
        }
        public bool Matches(string filter)
        {
            if (String.IsNullOrWhiteSpace(filter)) return true;
            return new[] { Thread, Turn, RequestModel, ServerModel, UsageModel, Protocol, Endpoint, Role,
                Use == null ? null : Use.Response, LoggedModel, Wire == null ? null : Wire.RequestModel,
                Wire == null ? null : Wire.HeaderModel, Wire == null ? null : Wire.ResponseId,
                Wire == null ? null : Wire.StreamId }.Any(s => s != null && s.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        internal Call WithWire(WireRow row)
        {
            var result = (Call)MemberwiseClone();
            result.Wire = row;
            return result;
        }

        internal Call ForAnalysis()
        {
            // Retain the exclusion decision, never proxy-derived grouping fields.
            var copy = WithWire(null);
            copy.excludedByMismatch = Different;
            return copy;
        }

        internal static Call FromWire(WireRow row)
        {
            // Display observed values without synthesizing a log record, a first
            // token time or a baseline sample from the network measurements.
            var c = new Call { Wire = row };
            c.Perf.Excluded = "通信记录 · 不纳入基线";
            if (row.DurationMs > 0)
            {
                c.Perf.Seconds = row.DurationMs.Value / 1000.0;
                if (row.Output > 0) c.Perf.Speed.Value = row.Output.Value / c.Perf.Seconds.Value;
            }
            if (row.Output > 0 && row.Reasoning >= 0 && row.Reasoning <= row.Output)
                c.Perf.Reason.Value = 100.0 * row.Reasoning.Value / row.Output.Value;
            return c;
        }
    }

    // The two sources lack a common per-request ID. Never match by model or across turns.
    internal sealed class History
    {
        private const int Capacity = 1500;
        private readonly Dictionary<string, Request> requests = new Dictionary<string, Request>();
        private readonly Dictionary<string, Usage> usages = new Dictionary<string, Usage>();
        private readonly Dictionary<string, FirstItem> firstItems = new Dictionary<string, FirstItem>();
        private readonly Dictionary<string, TurnTiming> timings = new Dictionary<string, TurnTiming>();
        private static readonly WireRow[] NoCapture = new WireRow[0];
        private WireRow[] wire = NoCapture;
        private List<Call> logged;
        private HashSet<string> exclusions = new HashSet<string>();
        private readonly HashSet<string> ambiguousUsage = new HashSet<string>(StringComparer.Ordinal);
        public List<Call> Items { get; private set; }

        internal void ForgetWire()
        {
            wire = NoCapture;
            if (Items == null || logged == null || Items == logged) return;
            // The dashboard can be paused. Replace the contents of its active
            // snapshot now, including any in-progress rows without a log entry.
            Items.Clear();
            Items.AddRange(logged);
            if (exclusions.Count != 0) logged = null; // Re-evaluate clean logs on resume.
            exclusions.Clear();
        }

        public bool Add(IEnumerable<Request> traces, IEnumerable<Usage> responses, DateTime cutoff,
            IEnumerable<FirstItem> starts = null, IEnumerable<TurnTiming> completions = null, WireRow[] capture = null,
            Action<List<Call>> analyze = null)
        {
            bool changed = logged == null;
            if (starts != null)
                foreach (var s in starts)
                {
                    string key = s.Id + "/" + s.Utc.Ticks;
                    if (s.Utc < cutoff || firstItems.ContainsKey(key)) continue;
                    firstItems[key] = s;
                    changed = true;
                }
            if (completions != null)
                foreach (var t in completions)
                {
                    string key = t.Thread + "/" + t.Turn;
                    TurnTiming existing;
                    if (t.Utc < cutoff || t.FirstTokenMs < 0 || String.IsNullOrEmpty(t.Thread) ||
                        String.IsNullOrEmpty(t.Turn) || (timings.TryGetValue(key, out existing) && existing.Utc >= t.Utc)) continue;
                    timings[key] = t;
                    changed = true;
                }
            foreach (Request r in traces)
            {
                if (r.Utc < cutoff) continue;
                string key = r.Id + "/" + r.Utc.Ticks;
                if (requests.ContainsKey(key)) continue;
                requests.Add(key, r);
                changed = true;
            }
            foreach (Usage u in responses)
            {
                if (u.Utc < cutoff || String.IsNullOrEmpty(u.Response)) continue;
                Usage prior;
                if (usages.TryGetValue(u.Response, out prior) && (!prior.Raw || u.Raw))
                {
                    if (!prior.Raw && !u.Raw && (prior.Thread != u.Thread || prior.Turn != u.Turn))
                        changed |= ambiguousUsage.Add(u.Response);
                    continue;
                }
                usages[u.Response] = u;
                changed = true;
            }

            changed |= Prune(requests, r => r.Utc, cutoff);
            changed |= Prune(usages, u => u.Utc, cutoff);
            changed |= Prune(firstItems, s => s.Utc, cutoff, Capacity * 6);
            changed |= Prune(timings, t => t.Utc, cutoff);
            if (changed)
            {
                ambiguousUsage.RemoveWhere(id => !usages.ContainsKey(id));
                logged = BuildLog();
            }

            var next = capture == null ? NoCapture :
                capture.Where(row => !row.Warmup && row.Utc >= cutoff).ToArray();
            if (!changed && next.Length == wire.Length && next.Zip(wire, SameWire).All(equal => equal)) return false;
            wire = next.Length == 0 ? NoCapture : next.Select(row => row.Copy()).ToArray();
            Items = MergeWire(changed, analyze);
            return true;
        }

        private static bool SameWire(WireRow a, WireRow b)
        {
            return a.Key == b.Key && a.Utc == b.Utc && a.State == b.State && a.Status == b.Status &&
                a.Sent == b.Sent && a.Received == b.Received && a.FirstMs == b.FirstMs && a.DurationMs == b.DurationMs &&
                a.Transport == b.Transport && a.Path == b.Path && a.ResponseId == b.ResponseId && a.StreamId == b.StreamId &&
                a.RequestModel == b.RequestModel && a.HeaderModel == b.HeaderModel && a.BodyModel == b.BodyModel &&
                a.HandshakeModel == b.HandshakeModel && a.Conflict == b.Conflict && a.Note == b.Note &&
                a.Effort == b.Effort && a.Tier == b.Tier && a.Input == b.Input && a.Output == b.Output &&
                a.Cached == b.Cached && a.Reasoning == b.Reasoning && a.Total == b.Total;
        }

        private List<Call> MergeWire(bool changed, Action<List<Call>> analyze)
        {
            if (wire.Length == 0)
            {
                if (!changed && exclusions.Count != 0) logged = BuildLog();
                if (analyze != null && (changed || exclusions.Count != 0)) analyze(logged);
                exclusions.Clear();
                return logged;
            }
            // A matching suffix, model or nearby timestamp is never sufficient.
            // A duplicate full ID, even on a failed attempt, keeps both rows separate.
            var unique = wire.Where(row => !String.IsNullOrEmpty(row.ResponseId))
                .GroupBy(row => row.ResponseId, StringComparer.Ordinal)
                .Where(g => g.Count() == 1 && g.First().State == "已完成" && !ambiguousUsage.Contains(g.Key))
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var used = new HashSet<WireRow>();
            var all = new List<Call>(logged.Count + wire.Length);
            foreach (var c in logged)
            {
                WireRow row;
                if (c.Use != null && unique.TryGetValue(c.Use.Response, out row) &&
                    c.Use.Utc - row.Utc >= TimeSpan.FromSeconds(-1) && c.Use.Utc - row.Utc <= TimeSpan.FromHours(1) &&
                    used.Add(row))
                    all.Add(c.WithWire(row));
                else all.Add(c);
            }
            // Only re-evaluate baselines for changed logs or a changed model
            // conflict. Network byte counts and progress need no disk access.
            var excluded = new HashSet<string>(all.Where(c => c.Wire != null && c.Different).Select(c => c.Key));
            if (analyze != null && (changed || !exclusions.SetEquals(excluded)))
            {
                var samples = all.Select(c => c.ForAnalysis()).ToList();
                analyze(samples);
                // Leave any snapshot still displayed by the UI untouched.
                if (!changed) logged = logged.Select(c => c.WithWire(null)).ToList();
                for (int i = 0; i < all.Count; i++)
                {
                    logged[i].Perf = samples[i].Perf;
                    all[i] = all[i].Wire == null ? logged[i] : logged[i].WithWire(all[i].Wire);
                }
            }
            exclusions = excluded;
            foreach (var row in wire)
                if (!used.Contains(row)) all.Add(Call.FromWire(row));
            return all.OrderByDescending(c => c.Utc).ThenByDescending(c => c.Key).Take(Capacity).ToList();
        }

        private List<Call> BuildLog()
        {
            var all = requests.Values.Where(r => !r.ReportOnly).Select(r => new Call { Req = r }).ToList();
            var byTurn = all.Where(c => !String.IsNullOrEmpty(c.Thread) && !String.IsNullOrEmpty(c.Turn))
                .ToLookup(c => c.Thread + "/" + c.Turn);
            var lastUse = new Dictionary<string, DateTime>();
            foreach (Usage u in usages.Values.OrderBy(u => u.Utc))
            {
                string turn = u.Thread + "/" + u.Turn;
                DateTime previous;
                lastUse.TryGetValue(turn, out previous);
                Call found = byTurn[turn].Where(c => c.Use == null && c.Utc >= previous && c.Utc <= u.Utc &&
                        u.Utc - c.Utc <= TimeSpan.FromHours(1))
                    .OrderByDescending(c => c.Utc).ThenByDescending(c => c.Req.Id).FirstOrDefault();
                if (found != null) found.Use = u;
                else all.Add(new Call { Use = u });
                lastUse[turn] = u.Utc;
            }
            foreach (var report in requests.Values.Where(r => r.ReportOnly).OrderBy(r => r.Utc))
            {
                // Only attribute reports inside the last request's window. Never carry
                // a reported model forward to another request in the same turn.
                Call found = byTurn[report.Thread + "/" + report.Turn]
                    .Where(c => (c.Utc < report.Utc || (c.Utc == report.Utc && c.Req.Id <= report.Id)) &&
                        report.Utc - c.Utc <= TimeSpan.FromHours(1))
                    .OrderByDescending(c => c.Utc).ThenByDescending(c => c.Req.Id).FirstOrDefault();
                if (found != null && (found.Use == null || report.Utc <= found.Use.Utc) &&
                    (report.Model == null || String.Equals(found.RequestModel, report.Model, StringComparison.OrdinalIgnoreCase)) &&
                    (found.ServerModel == null || found.ServerModel == report.Server))
                    found.Report = report;
                else all.Add(new Call { Req = report });
            }
            foreach (var s in firstItems.Values.OrderBy(i => i.Utc).ThenBy(i => i.Id))
            {
                var candidate = byTurn[s.Thread + "/" + s.Turn]
                    .Where(c => (c.Utc < s.Utc || (c.Utc == s.Utc && c.Req.Id < s.Id)) &&
                        s.Utc - c.Utc < TimeSpan.FromHours(1))
                    .OrderByDescending(c => c.Utc).ThenByDescending(c => c.Req.Id).FirstOrDefault();
                if (candidate != null && candidate.Item == null &&
                    (candidate.Use == null || s.Utc <= candidate.Use.Utc))
                    candidate.Item = s;
            }
            foreach (var c in all)
            {
                TurnTiming timing;
                if (timings.TryGetValue(c.Thread + "/" + c.Turn, out timing) && timing.Utc >= c.Utc)
                    c.Timing = timing;
            }
            // Agent role belongs to a thread. Never inherit a model, endpoint, or
            // service report from a different request when filling a pending row.
            var roles = new Dictionary<string, string>();
            foreach (var u in usages.Values)
                if (!String.IsNullOrEmpty(u.Thread) && (u.Role == "主会话" || u.Role == "子代理"))
                    roles[u.Thread] = u.Role;
            foreach (Call c in all)
                if (c.Use == null && !String.IsNullOrEmpty(c.Thread)) roles.TryGetValue(c.Thread, out c.KnownRole);
            return all.OrderByDescending(c => c.Utc).ThenByDescending(c => c.Key).Take(Capacity).ToList();
        }

        private static bool Prune<T>(Dictionary<string,T> records, Func<T,DateTime> time, DateTime cutoff, int max = Capacity)
        {
            var stale = records.Where(p => time(p.Value) < cutoff).Select(p => p.Key).ToArray();
            foreach (string k in stale) records.Remove(k);
            if (records.Count <= max) return stale.Length > 0;
            foreach (var key in records.OrderByDescending(p => time(p.Value)).Skip(max).Select(p => p.Key).ToArray())
                records.Remove(key);
            return true;
        }
    }

    internal sealed class Snapshot
    {
        public List<Call> Items;
        public string Status;
        public bool DbOnline;
        public bool Updated;
    }

    internal sealed class Monitor
    {
        private readonly History history = new History();
        private readonly Requests requests;
        private readonly Rollouts rollouts;
        private readonly Analyzer analyzer;
        public static string DefaultHome
        {
            get
            {
                string home = Environment.GetEnvironmentVariable("CODEX_HOME");
                return !String.IsNullOrWhiteSpace(home) ? home :
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            }
        }

        public Monitor(string home) : this(home, DataFiles.DefaultDirectory) { }
        internal void ForgetWire() { history.ForgetWire(); }

        public Monitor(string home, string dataDirectory)
        {
            requests = new Requests(home);
            rollouts = new Rollouts(home);
            analyzer = new Analyzer(dataDirectory);
        }

        public Snapshot Poll(WireRow[] capture = null)
        {
            var r = requests.Poll();
            var u = rollouts.Poll();
            var now = DateTime.UtcNow;
            bool changed = history.Add(r, u, now.AddHours(-24), requests.FirstItems, rollouts.Timings, capture,
                rows => analyzer.Analyze(rows, now));
            return new Snapshot { Items = history.Items, Updated = changed, DbOnline = requests.Available,
                Status = requests.Status + "   ·   " + rollouts.Status + "   ·   " + analyzer.Status };
        }
    }
}
