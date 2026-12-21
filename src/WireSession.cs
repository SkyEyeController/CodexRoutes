using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace CodexRoutes
{
    // This is the only retained representation of a request. Never store transport
    // headers, payloads, URLs, free-form errors or snippets of malformed messages.
    internal sealed class WireRow
    {
        public long Key;
        public DateTime Utc;
        public string Transport, Path, RequestModel, HeaderModel, BodyModel, Effort, Tier, State, Note;
        public int Status;
        public long? Input, Cached, Output, Total, Reasoning, FirstMs, DurationMs;
        public long Sent, Received;
        internal string ResponseId, StreamId, HandshakeModel;
        internal bool Conflict, Warmup;
        internal long Started;
        public string ResponseShort { get { return Call.Short(ResponseId); } }
        public string StreamShort { get { return Call.Short(StreamId); } }
        public bool Different
        {
            get { return Conflict || Disagree(RequestModel, HeaderModel) || Disagree(RequestModel, BodyModel)
                    || Disagree(HeaderModel, BodyModel); }
        }
        internal static bool Disagree(string a, string b)
        {
            return !String.IsNullOrEmpty(a) && !String.IsNullOrEmpty(b)
                && !String.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        internal long Elapsed { get { return (Stopwatch.GetTimestamp() - Started) * 1000 / Stopwatch.Frequency; } }
        internal WireRow Copy() { return (WireRow)MemberwiseClone(); }
    }

    internal sealed class WireHistory
    {
        private static long sequence;
        private readonly Queue<WireRow> rows = new Queue<WireRow>();
        private bool closed;
        // Caller holds this history's lock while changing any row.
        internal void Add(WireRow row)
        {
            if (closed) return;
            row.Key = Interlocked.Increment(ref sequence);
            if (rows.Count >= 500) rows.Dequeue();
            rows.Enqueue(row);
        }

        internal void Close()
        {
            lock (this) { closed = true; rows.Clear(); }
        }

        internal WireRow[] Snapshot()
        {
            lock (this) return rows.Reverse().Select(r => r.Copy()).ToArray();
        }
    }

    // One session per HTTP transaction or WS connection. WebSocket send and
    // receive run concurrently. A reused connection is not a single inference.
    internal sealed class WireSession : IDisposable
    {
        private readonly WireHistory history;
        private readonly bool ws;
        private readonly string path;
        private readonly List<WireRow> pending = new List<WireRow>();
        private readonly Queue<string> completed = new Queue<string>();
        private int status;
        private string handshake;
        private bool started, disabled;

        internal WireSession(WireHistory history, bool ws, string path)
        {
            this.history = history;
            this.ws = ws;
            this.path = path;
        }

        private WireRow Begin(WireFields f, long count)
        {
            started = true;
            var row = new WireRow { Utc = DateTime.UtcNow, Started = Stopwatch.GetTimestamp(),
                Transport = ws ? "WebSocket" : "HTTP", Path = path, Status = status, Sent = count,
                HandshakeModel = ws ? handshake : null, State = "等待响应" };
            if (f != null)
            {
                row.RequestModel = f.Model;
                row.Effort = f.Effort;
                row.StreamId = f.StreamId;
                row.Warmup = f.Warmup;
            }
            else row.Note = "请求格式或大小超出解析范围";
            if (row.HandshakeModel != null)
                row.Note = "连接握手报告 " + row.HandshakeModel + "，仅供参考";
            if (!row.Warmup) history.Add(row);
            pending.Add(row);
            return row;
        }

        internal void Handshake(int code, string model)
        {
            lock (history)
            {
                status = code;
                handshake = WireFields.SafeModel(model);
                if (ws && code != 101 && !started) Begin(null, 0);
                if (!ws && pending.Count == 1)
                {
                    pending[0].Status = code;
                    pending[0].HeaderModel = handshake;
                }
            }
        }

        internal void HttpData(int count, bool sse)
        {
            lock (history)
            {
                if (pending.Count == 0) return;
                var row = pending[0];
                if (sse) row.Transport = "SSE";
                if (count > 0 && !row.FirstMs.HasValue) row.FirstMs = row.Elapsed;
                row.Received += count;
                if (!row.DurationMs.HasValue) row.State = "接收中";
            }
        }

        private WireRow Match(WireFields f)
        {
            if (!ws) return pending.FirstOrDefault();
            if (pending.Count == 0) return null;
            string id = f == null ? null : f.ResponseId;
            string stream = f == null ? null : f.StreamId;
            if (id != null && completed.Contains(id)) return null;
            var candidates = pending.Where(r => (stream == null || stream == r.StreamId) &&
                (id == null || r.ResponseId == null || r.ResponseId == id)).ToList();
            if (id != null && candidates.Any(r => r.ResponseId == id))
                candidates.RemoveAll(r => r.ResponseId != id);
            if (candidates.Count == 1) return candidates[0];
            foreach (var r in candidates) r.Note = "并行响应缺少唯一标识，已跳过无法归属的消息";
            return null;
        }

        internal void Message(bool request, WireFields f, long bytes)
        {
            lock (history)
            {
                if (disabled) return;
                if (request)
                {
                    if (ws && f != null && f.Type != "response.create" && f.Type != "request") return;
                    if (pending.Count >= 64)
                    {
                        Fault("并行流过多，暂停解析此连接");
                        disabled = true;
                        return;
                    }
                    Begin(f, bytes);
                    return;
                }
                var row = Match(f);
                if (row == null || row.DurationMs.HasValue) return;
                row.Received += bytes;
                if (!row.FirstMs.HasValue) row.FirstMs = row.Elapsed;
                row.State = "接收中";
                if (f == null)
                {
                    row.Note = "部分消息未解析";
                    return;
                }
                if (row.ResponseId != null && f.ResponseId != null && row.ResponseId != f.ResponseId)
                {
                    row.Note = "响应标识不一致，已跳过该事件";
                    return;
                }
                row.ResponseId = row.ResponseId ?? f.ResponseId;
                row.Conflict |= WireRow.Disagree(row.HeaderModel, f.HeaderModel)
                             || WireRow.Disagree(row.BodyModel, f.Model);
                row.HeaderModel = row.HeaderModel ?? f.HeaderModel;
                row.BodyModel = f.Model ?? row.BodyModel;
                row.Tier = f.Tier ?? row.Tier;
                row.Input = f.Input ?? row.Input;
                row.Cached = f.Cached ?? row.Cached;
                row.Output = f.Output ?? row.Output;
                row.Reasoning = f.Reasoning ?? row.Reasoning;
                row.Total = f.Total ?? row.Total;
                if (row.Conflict) row.Note = "同一响应的模型字段曾发生变化";
                switch (f.Type)
                {
                    case "response.completed": case "response.done": case "response":
                        Complete(row, status >= 400 ? "请求失败" : "已完成"); break;
                    case "response.failed": case "error": Complete(row, "请求失败"); break;
                    case "response.incomplete": case "response.cancelled": Complete(row, "未完成"); break;
                }
            }
        }

        private void Complete(WireRow row, string state)
        {
            row.State = state;
            row.DurationMs = row.Elapsed;
            if (!ws) return;
            pending.Remove(row);
            if (row.ResponseId != null)
            {
                if (completed.Count >= 256) completed.Dequeue();
                completed.Enqueue(row.ResponseId);
            }
        }

        internal void HttpEnd(bool sse)
        {
            lock (history)
            {
                var row = pending.FirstOrDefault();
                if (row != null && !row.DurationMs.HasValue)
                {
                    Complete(row, status >= 400 ? "请求失败" : sse ? "未完成" : "已转发");
                    row.Note = "未解析到完整的响应对象或结束事件";
                }
                pending.Clear();
            }
        }

        internal void Fault(string reason)
        {
            lock (history)
            {
                if (!started) Begin(null, 0);
                foreach (var r in pending)
                {
                    if (r.DurationMs.HasValue) continue;
                    r.State = "已中断";
                    r.Note = reason;
                    r.DurationMs = r.Elapsed;
                }
                pending.Clear();
            }
        }

        public void Dispose()
        {
            lock (history) if (pending.Count != 0) Fault("连接已关闭");
        }
    }
}
