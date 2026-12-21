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
        public DateTime Utc { get { return Req != null ? Req.Utc : Use.Utc; } }
        public string Thread { get { return Req != null ? Req.Thread : Use.Thread; } }
        public string Turn { get { return Req != null ? Req.Turn : Use.Turn; } }
        public string RequestModel { get { return Req == null ? null : Req.Model; } }
        public string UsageModel { get { return Use == null || String.IsNullOrEmpty(Use.Model) ? null : Use.Model; } }
        public string ServerModel { get { return Report != null ? Report.Server : Req == null ? null : Req.Server; } }
        public string Evidence { get { return Report != null ? Report.Evidence : Req == null ? null : Req.Evidence; } }
        public string Role
        {
            get
            {
                if (RequestModel == "codex-auto-review" || UsageModel == "codex-auto-review") return "自动审核";
                if (Use != null && !String.IsNullOrEmpty(Use.Role)) return Use.Role;
                return KnownRole ?? "任务";
            }
        }
        public bool Compared { get { return !String.IsNullOrEmpty(RequestModel) && !String.IsNullOrEmpty(UsageModel); } }
        public bool Different { get { return !String.IsNullOrEmpty(ServerModel) && !String.IsNullOrEmpty(RequestModel)
            && !String.Equals(RequestModel, ServerModel, StringComparison.OrdinalIgnoreCase); } }
        public bool UsageDiff { get { return Compared && RequestModel != UsageModel; } }
        public string State
        {
            get
            {
                if (Different) return "模型不同";
                if (ServerModel != null) return "已报告";
                if (Compared) return UsageDiff ? "用量有异" : "已匹配";
                if (Req == null) return "仅用量";
                return Use == null ? "仅请求" : "缺模型";
            }
        }
        public string Endpoint { get { return Req == null ? null : Req.Path; } }
        public string Protocol { get { return Req == null ? null : Req.Transport; } }
        public string Effort { get { return (Req != null ? Req.Effort : null) ?? (Use != null ? Use.Effort : null); } }
        public string TimeText { get { return Utc.ToLocalTime().ToString("HH:mm:ss"); } }
        public string Tokens { get { return Use != null && Use.Total > 0 ? Use.Total.ToString("#,0", CultureInfo.InvariantCulture) : "—"; } }
        public string ShortId { get { return Short(Thread); } }
        public string Route { get { return Endpoint == null ? "—" : Endpoint + "  ·  " + (Protocol == "WebSocket" ? "WS" : Protocol); } }
        public string Key { get { return Req != null ? "r" + Req.Id.ToString() + "/" + Req.Utc.Ticks : "u" + Use.Response; } }
        public string Note
        {
            get
            {
                if (Different) return Evidence + "中的模型名称与请求不同。别名或版本号也可能造成差异。";
                if (ServerModel != null) return "模型名称来自" + Evidence + "，无法核实服务商内部的物理部署。";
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
                Use == null ? null : Use.Response }.Any(s => s != null && s.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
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
        public List<Call> Items { get; private set; }

        public bool Add(IEnumerable<Request> traces, IEnumerable<Usage> responses, DateTime cutoff,
            IEnumerable<FirstItem> starts = null, IEnumerable<TurnTiming> completions = null)
        {
            bool changed = false;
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
                if (usages.TryGetValue(u.Response, out prior) && (!prior.Raw || u.Raw)) continue;
                usages[u.Response] = u;
                changed = true;
            }

            changed |= Prune(requests, r => r.Utc, cutoff);
            changed |= Prune(usages, u => u.Utc, cutoff);
            changed |= Prune(firstItems, s => s.Utc, cutoff, Capacity * 6);
            changed |= Prune(timings, t => t.Utc, cutoff);
            if (!changed && Items != null) return false;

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
            Items = all.OrderByDescending(c => c.Utc).ThenByDescending(c => c.Key).Take(Capacity).ToList();
            return true;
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

        public Monitor(string home, string dataDirectory)
        {
            requests = new Requests(home);
            rollouts = new Rollouts(home);
            analyzer = new Analyzer(dataDirectory);
        }

        public Snapshot Poll()
        {
            var r = requests.Poll();
            var u = rollouts.Poll();
            var now = DateTime.UtcNow;
            bool changed = history.Add(r, u, now.AddHours(-24), requests.FirstItems, rollouts.Timings);
            if (changed) analyzer.Analyze(history.Items, now);
            return new Snapshot { Items = history.Items, Updated = changed, DbOnline = requests.Available,
                Status = requests.Status + "   ·   " + rollouts.Status + "   ·   " + analyzer.Status };
        }
    }
}
