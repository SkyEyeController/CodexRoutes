using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexRoutes
{
    // Only numeric measurements and sanitized grouping fields leave memory.
    // T records are whole turns, R records are individual matched requests.
    internal sealed class Sample
    {
        public string Key, Group;
        public long Start, End, Input, Cached, Output, Reason = -1, FirstMs = -1;
        public bool IsTurn { get { return Key.StartsWith("t", StringComparison.Ordinal); } }
        public double Seconds { get { return (End - Start) / (double)TimeSpan.TicksPerSecond; } }
        public double Speed { get { return Output / Seconds; } }
        public double Share { get { return 100.0 * Reason / Output; } }

        public bool SimilarInput(Sample other)
        {
            return Math.Max(4096, Math.Max(Input, other.Input)) <= 2.5 * Math.Max(4096, Math.Min(Input, other.Input)) &&
                (Input < 8192 || other.Input < 8192 || (Cached >= .75 * Input) == (other.Cached >= .75 * other.Input));
        }

        public bool SimilarOutput(Sample other)
        {
            return Math.Max(Output, other.Output) <= 2.5 * Math.Max(64, Math.Min(Output, other.Output));
        }

        public string Encode()
        {
            return String.Join("\t", Key, Group, Start, End, Input, Cached, Output, Reason, FirstMs);
        }

        public static Sample Decode(string line)
        {
            if (String.IsNullOrEmpty(line) || line.Length > 600) return null;
            string[] parts = line.Split('\t');
            if (parts.Length != 9 || !Regex.IsMatch(parts[0], @"^(r\d+/\d+|t\d+)$")
                || !Regex.IsMatch(parts[1], @"^[\w.|:/+-]{1,460}$")) return null;
            long[] n = new long[7];
            for (int i = 0; i < n.Length; i++)
                if (!Int64.TryParse(parts[i+2], NumberStyles.Integer, CultureInfo.InvariantCulture, out n[i])) return null;
            var p = new Sample { Key = parts[0], Group = parts[1], Start = n[0], End = n[1], Input = n[2],
                Cached = n[3], Output = n[4], Reason = n[5], FirstMs = n[6] };
            if (p.Start <= 0 || p.End < p.Start || p.End > DateTime.MaxValue.Ticks ||
                p.FirstMs < -1 || p.FirstMs > 86400000 || p.Cached < 0 || p.Input < p.Cached ||
                p.Reason < -1 || p.Reason > p.Output || (!p.IsTurn && (p.Output <= 0 || p.Seconds < 0.1 || p.Seconds > 3600)))
                return null;
            return p;
        }
    }

    internal static class DataFiles
    {
        public static string DefaultDirectory
        {
            get
            {
                string setting = Environment.GetEnvironmentVariable("CODEX_ROUTES_DATA");
                if (String.Equals(setting, "off", StringComparison.OrdinalIgnoreCase)) return null;
                if (!String.IsNullOrWhiteSpace(setting)) return setting;
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                return String.IsNullOrEmpty(root) ? null : Path.Combine(root, "CodexRoutes");
            }
        }
    }

    internal sealed class SampleStore
    {
        internal const int Capacity = 10000;
        private readonly string directory;
        private string file;
        private bool loaded, dirty;
        private readonly Dictionary<string, Sample> points = new Dictionary<string, Sample>();
        public string Status { get; private set; }
        public IEnumerable<Sample> Values { get { return points.Values; } }

        public SampleStore(string path) { directory = path; Status = "内存基线"; }
        public void Upsert(Sample point)
        {
            Sample old;
            if (points.TryGetValue(point.Key, out old))
            {
                if (old.End == point.End && point.FirstMs < 0) point.FirstMs = old.FirstMs;
                if (old.Encode() == point.Encode()) return;
            }
            dirty = true;
            points[point.Key] = point;
        }

        public void Remove(string key) { dirty |= points.Remove(key); }

        public void Load(DateTime now)
        {
            if (loaded) return;
            loaded = true;
            if (directory == null) return;
            try
            {
                file = Path.Combine(directory, "baseline-v1.tsv");
                if (File.Exists(file))
                {
                    var info = new FileInfo(file);
                    if (info.Length > 12 * 1024 * 1024) throw new IOException();
                    foreach (string line in File.ReadLines(file, Encoding.UTF8).Take(Capacity + 1))
                    {
                        var p = Sample.Decode(line);
                        if (p != null && p.End <= now.Ticks) points[p.Key] = p;
                    }
                }
                Status = "本地基线";
            }
            catch (Exception) { file = null; Status = "基线文件不可读，使用内存"; }
        }

        public void Save(DateTime now)
        {
            long cutoff = now.AddDays(-30).Ticks;
            foreach (var p in points.Values.Where(s => s.End < cutoff).ToList()) Remove(p.Key);
            if (points.Count > Capacity)
                foreach (var p in points.Values.OrderByDescending(s => s.End).Skip(Capacity).ToList()) Remove(p.Key);
            if (!dirty || file == null) return;
            string temp = null;
            try
            {
                Directory.CreateDirectory(directory);
                temp = Path.Combine(directory, "baseline-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
                    foreach (var p in points.Values) writer.WriteLine(p.Encode());
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
                temp = null;
                dirty = false;
                Status = "本地基线";
            }
            catch (Exception) { Status = "基线暂未保存"; }
            finally
            {
                if (temp != null) try { File.Delete(temp); } catch (Exception) { }
            }
        }
    }

    internal sealed class Metric
    {
        public const int Minimum = 12, MaxPoints = 60;
        public string Name, Unit, Alert;
        public string SharedAlert;
        public double? Value, Median;
        public double[] Reference = new double[0]; // newest first
        public double[] Recent = new double[0]; // excluded when testing a sustained shift
        public bool Ready { get { return Median.HasValue; } }
        public string Format(double d) { return d.ToString(Unit == "s" ? "0.00" : "0.0", CultureInfo.InvariantCulture)
            + (Unit == "%" ? "%" : " " + Unit); }
        public string Text { get { return Value.HasValue ? Format(Value.Value) : "—"; } }
        public string ReferenceText
        {
            get
            {
                if (!Value.HasValue) return "暂无记录";
                if (!Ready) return "可比样本 " + Reference.Length + " / " + Minimum;
                return "中位 " + Format(Median.Value) + "   ·   " + Reference.Length + " 条";
            }
        }

        public Metric(string name, string unit) { Name = name; Unit = unit; }
        private static double Middle(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            return (sorted[(sorted.Length-1)/2] + sorted[sorted.Length/2]) / 2;
        }

        // A conservative display rule, not a classifier of model identity.
        public void Compare(IEnumerable<double> prior, bool ratio)
        {
            if (!Value.HasValue) return;
            var recent = prior.Take(MaxPoints + (ratio ? 2 : 0)).ToArray();
            bool sustained = ratio && recent.Length >= Minimum + 2;
            if (sustained) Recent = recent.Take(2).ToArray();
            Reference = sustained ? recent.Skip(2).ToArray() : recent.Take(MaxPoints).ToArray();
            if (Reference.Length < Minimum) return;
            double center = Middle(Reference);
            Median = center;
            if (ratio)
            {
                if (!sustained) return;
                double mad = Middle(Reference.Select(v => Math.Abs(v - center)));
                double margin = Math.Max(30, 3.5 * 1.4826 * mad);
                double[] changes = { Value.Value-center, recent[0]-center, recent[1]-center };
                if (changes.All(x => x >= margin)) Alert = "推理占比持续升高";
                if (changes.All(x => x <= -margin)) Alert = "推理占比持续降低";
                return;
            }
            if (center <= 0 || Value.Value <= 0) return;
            double spread = Middle(Reference.Select(v => Math.Abs(Math.Log(v / center))));
            double diff = Math.Log(Value.Value / center);
            if (Math.Abs(diff) < Math.Max(Math.Log(2.5), 3.5 * 1.4826 * spread)) return;
            if (Unit == "s" && Math.Abs(Value.Value - center) < 1) return;
            Alert = Name + (diff > 0 ? "偏高" : "偏低");
        }
    }

    internal sealed class Performance
    {
        public Metric Turn = new Metric("本轮首 token", "s");
        public Metric First = new Metric("首输出项延迟", "s");
        public Metric Speed = new Metric("平均输出速度", "tok/s");
        public Metric Reason = new Metric("推理占比", "%");
        public double? Seconds;
        public string Kind, Excluded;
        public IEnumerable<Metric> Metrics { get { return new[] { Turn, First, Speed, Reason }; } }
        public string Alert { get { return String.Join("、", Metrics.Where(m => m.Alert != null).Select(m => m.Alert)); } }
        public bool Flagged { get { return Metrics.Any(m => m.Alert != null); } }
        public string Summary
        {
            get
            {
                if (Flagged) return Alert;
                if (Turn.SharedAlert != null) return Turn.SharedAlert + "（整轮）";
                if (!String.IsNullOrEmpty(Excluded)) return Excluded;
                return Metrics.Any(m => m.Ready) ? "未见显著偏离" : "积累基线中";
            }
        }
    }

    internal sealed class Analyzer
    {
        private readonly SampleStore store;
        public string Status { get { return store.Status; } }
        public Analyzer(string directory) { store = new SampleStore(directory); }

        private static Sample Measure(Call c)
        {
            var m = c.Perf;
            var u = c.Use;
            if (u != null && u.Reasoning.HasValue && u.Output > 0 && u.Reasoning >= 0 && u.Reasoning <= u.Output)
                m.Reason.Value = 100.0 * u.Reasoning.Value / u.Output;
            if (c.Item != null && c.Req != null)
            {
                m.First.Value = (c.Item.Utc - c.Utc).TotalSeconds;
                m.Kind = c.Item.Kind;
            }
            if (u == null || c.Req == null || c.Req.ReportOnly)
            {
                m.Excluded = u == null ? "等待用量记录" : "缺少请求记录";
                return null;
            }
            var point = new Sample {
                Key = c.Key, Start = c.Utc.Ticks, End = u.Utc.Ticks,
                Group = String.Join("|", c.RequestModel, c.Protocol, c.Endpoint, c.Effort, u.Provider, c.Role),
                Input = u.Input, Cached = u.Cached, Output = u.Output, Reason = m.Reason.Value.HasValue ? u.Reasoning.Value : -1,
                FirstMs = m.First.Value.HasValue ? (long)Math.Round(1000 * m.First.Value.Value) : -1
            };
            if (point.Seconds >= .1 && point.Seconds <= 3600)
            {
                m.Seconds = point.Seconds;
                if (u.Output > 0) m.Speed.Value = point.Speed;
            }
            if (!c.Compared || c.Different || c.UsageDiff || c.Use.Raw || c.Req.HttpStatus >= 400 || !m.Speed.Value.HasValue ||
                point.Input < point.Cached || String.IsNullOrEmpty(c.RequestModel) || String.IsNullOrEmpty(c.Protocol))
            {
                m.Excluded = "不纳入基线";
                return null;
            }
            return point;
        }

        public void Analyze(List<Call> calls, DateTime now)
        {
            store.Load(now);
            var samples = new Dictionary<Call, Sample>();
            foreach (Call c in calls)
            {
                c.Perf = new Performance();
                Sample p = Measure(c);
                if (p != null) { samples.Add(c, p); store.Upsert(p); }
                else if (c.Req != null && c.Use != null) store.Remove(c.Key);
            }

            // Only one reference sample per completed turn. Display the turn value
            // on all associated calls but flag an unusual turn on one row only.
            var turns = new Dictionary<Call, Sample>();
            foreach (var pair in calls.Where(c => c.Timing != null).GroupBy(c => c.Timing))
            {
                TurnTiming t = pair.Key;
                foreach (var c in pair) c.Perf.Turn.Value = t.FirstTokenMs / 1000.0;
                var first = pair.Where(samples.ContainsKey).OrderBy(c => c.Utc).FirstOrDefault();
                if (first == null || t.FirstTokenMs <= 0 || first.Utc > t.Utc ||
                    pair.Any(c => c.Different || c.UsageDiff || (c.RequestModel != null && c.RequestModel != first.RequestModel)))
                {
                    if (pair.Any(c => c.Req != null && c.Use != null)) store.Remove("t" + t.Utc.Ticks);
                    continue;
                }
                var whole = new Sample { Key = "t" + t.Utc.Ticks, Group = samples[first].Group, Start = first.Utc.Ticks,
                    End = t.Utc.Ticks, FirstMs = t.FirstTokenMs };
                store.Upsert(whole);
                turns[first] = whole;
            }
            store.Save(now);
            // Strictly earlier completions only. Never use a future response or
            // the test point itself to compute its reference distribution.
            var groups = store.Values.OrderByDescending(s => s.End).ToLookup(s => s.Group);
            foreach (var pair in samples)
            {
                var p = pair.Value;
                Performance m = pair.Key.Perf;
                var history = groups[p.Group].Where(q => !q.IsTurn && q.End < p.Start &&
                    p.Start - q.End <= TimeSpan.TicksPerDay * 30L && p.SimilarInput(q));
                if (p.FirstMs > 0)
                    m.First.Compare(history.Where(q => q.FirstMs > 0).Select(q => q.FirstMs / 1000.0), false);
                if (p.Output < 32) continue;
                var similar = history.Where(q => q.Output >= 32 && p.SimilarOutput(q)).Take(100).ToArray();
                m.Speed.Compare(similar.Select(q => q.Speed), false);
                m.Reason.Compare(similar.Where(q => q.Reason >= 0).Select(q => q.Share), true);
            }
            foreach (var pair in turns)
            {
                var sample = pair.Value;
                var ttft = pair.Key.Perf.Turn;
                ttft.Compare(groups[sample.Group].Where(q => q.IsTurn && q.FirstMs > 0 && q.End < sample.Start)
                    .Select(q => q.FirstMs / 1000.0), false);
                foreach (var other in calls.Where(c => c.Timing == pair.Key.Timing && c != pair.Key))
                {
                    other.Perf.Turn.Reference = ttft.Reference;
                    other.Perf.Turn.Median = ttft.Median;
                    other.Perf.Turn.SharedAlert = ttft.Alert;
                }
            }
        }
    }
}
