using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexRoutes
{
    // The only data passed from a wire message to analysis. IDs are for in-memory
    // correlation, never for diagnostics. No arbitrary headers, text, or tool fields.
    internal sealed class WireFields
    {
        internal const int MaxBytes = 4 * 1024 * 1024;
        public string Type, Model, HeaderModel, ResponseId, StreamId, Effort, Tier;
        public long? Input, Output, Reasoning, Cached, Total;
        public bool Warmup;

        private static readonly Regex Name = new Regex(@"\A[a-zA-Z0-9][a-zA-Z0-9_.:/+-]{0,127}\z");
        private static readonly Regex Id = new Regex(@"\A[a-zA-Z0-9_-][a-zA-Z0-9_.:/+-]{0,191}\z");
        private static readonly Regex Label = new Regex(@"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,31}\z");
        private static readonly Regex Secret = new Regex(@"\A(?:sk[-_]|sess-|gh[pousr]_|github_pat_|eyJ[^.]*\.)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly HashSet<string> ResponseEvents = new HashSet<string>(StringComparer.Ordinal) {
            "response.created", "response.queued", "response.in_progress", "response.metadata",
            "response.completed", "response.done", "response.failed", "response.incomplete", "response.cancelled"
        };
        private static readonly HashSet<string> OtherEvents = new HashSet<string>(StringComparer.Ordinal) {
            "error", "response.output_item.added", "response.output_item.done", "response.content_part.added",
            "response.content_part.done", "response.output_text.delta", "response.output_text.done",
            "response.reasoning_summary_text.delta", "response.reasoning_text.delta",
            "response.function_call_arguments.delta", "response.function_call_arguments.done"
        };

        private static string Safe(string value, Regex pattern)
        {
            return !String.IsNullOrEmpty(value) && pattern.IsMatch(value) && !Secret.IsMatch(value)
                && !value.Contains("..") && !value.Contains("://") ? value : null;
        }

        internal static string SafeModel(string value) { return Safe(value, Name); }

        internal static WireFields Parse(string json, bool request)
        {
            if (String.IsNullOrEmpty(json) || json.Length > MaxBytes ||
                Encoding.UTF8.GetByteCount(json) > MaxBytes) return null;
            try { return new Reader(json, request).Parse(); }
            catch (FormatException) { return null; }
        }

        // A bounded, forward-only JSON reader. Skip unknown subtrees without
        // allocating their values or interpreting any CLR type metadata.
        private sealed class Reader
        {
            private enum Scope { Root, Body, Headers, Reasoning, Usage, Input, Output, Skip }
            private readonly string text;
            private readonly bool request;
            private readonly WireFields root = new WireFields(), body = new WireFields();
            private int pos;
            private string responseId;
            private bool error;

            internal Reader(string text, bool request) { this.text = text; this.request = request; }

            internal WireFields Parse()
            {
                Take('\uFEFF');
                Space();
                Require(Take('{'));
                Object(Scope.Root, root, 1);
                Space();
                Require(pos == text.Length);
                if (request)
                {
                    if (root.Type == null) root.Type = "request";
                    // A valid client-side control message must not open a pending
                    // inference just because its type is outside the allowlist.
                    else if (root.Type != "response.create") return new WireFields { Type = "other" };
                    return root;
                }
                if (root.Type == null && !error)
                {
                    root.Type = "response";
                    return root;
                }
                if (root.Type == null) root.Type = "error";
                // A stream envelope's top-level id may identify the event itself.
                // Never infer a model from top-level "model" or "item.model" here.
                if (OtherEvents.Contains(root.Type))
                    return new WireFields { Type = root.Type, StreamId = root.StreamId, ResponseId = responseId };
                if (!ResponseEvents.Contains(root.Type)) return null;
                body.Type = root.Type;
                body.StreamId = root.StreamId;
                body.HeaderModel = body.HeaderModel ?? root.HeaderModel;
                if (body.ResponseId != null && responseId != null && body.ResponseId != responseId) return null;
                body.ResponseId = body.ResponseId ?? responseId;
                return body;
            }

            private static void Require(bool ok) { if (!ok) throw new FormatException(); }
            private char Peek { get { return pos == text.Length ? '\0' : text[pos]; } }
            private bool Take(char c) { if (Peek != c) return false; pos++; return true; }
            private void Space() { while (Take(' ') || Take('\t') || Take('\r') || Take('\n')) { } }

            private void Object(Scope scope, WireFields fields, int depth)
            {
                Space();
                if (Take('}')) return;
                var seen = scope == Scope.Skip ? null : new HashSet<string>(
                    scope == Scope.Headers ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                do
                {
                    Space();
                    string key = StringValue(seen == null ? 0 : 64);
                    if (seen != null && key != null) Require(seen.Count < 512 && seen.Add(key));
                    Space();
                    Require(Take(':'));
                    Space();
                    Value(scope, key, fields, depth + 1);
                    Space();
                } while (Take(','));
                Require(Take('}'));
            }

            private Scope Child(Scope scope, string key)
            {
                if (!request && scope == Scope.Root && key == "response") return Scope.Body;
                if (scope == Scope.Root || scope == Scope.Body)
                {
                    if (key == "reasoning") return Scope.Reasoning;
                    if (!request && key == "headers") return Scope.Headers;
                    if (!request && key == "usage") return Scope.Usage;
                }
                if (scope == Scope.Usage && key == "input_tokens_details") return Scope.Input;
                if (scope == Scope.Usage && key == "output_tokens_details") return Scope.Output;
                return Scope.Skip;
            }

            private void Value(Scope scope, string key, WireFields fields, int depth)
            {
                Require(depth <= 64);
                if (scope == Scope.Root)
                {
                    if (key == "type") Require(Peek == '"');
                    if (key == "stream_id") Require(Peek == '"' || Peek == 'n');
                    if (key == "error" && Peek != 'n') error = true;
                }
                if (Take('{'))
                {
                    Scope child = Child(scope, key);
                    Object(child, child == Scope.Body ? body : fields, depth);
                }
                else if (Take('['))
                {
                    Space();
                    if (Take(']')) return;
                    do { Space(); Value(Scope.Skip, null, fields, depth + 1); Space(); } while (Take(','));
                    Require(Take(']'));
                }
                else if (Peek == '"')
                {
                    bool header = scope == Scope.Headers &&
                        (String.Equals(key, "openai-model", StringComparison.OrdinalIgnoreCase) ||
                        String.Equals(key, "x-openai-model", StringComparison.OrdinalIgnoreCase));
                    if (header)
                    {
                        string model = SafeModel(StringValue(128));
                        if (fields.HeaderModel == null || (model != null &&
                            key.Equals("openai-model", StringComparison.OrdinalIgnoreCase))) fields.HeaderModel = model;
                    }
                    else if (scope == Scope.Reasoning && key == "effort") fields.Effort = Safe(StringValue(32), Label);
                    else if (scope == Scope.Root && key == "type") { root.Type = StringValue(64); Require(root.Type != null); }
                    else if (scope == Scope.Root && key == "stream_id")
                    {
                        root.StreamId = Safe(StringValue(192), Id);
                        Require(root.StreamId != null);
                    }
                    else if (!request && scope == Scope.Root && key == "response_id") responseId = Safe(StringValue(192), Id);
                    else if ((scope == Scope.Root || scope == Scope.Body) && key == "model") fields.Model = SafeModel(StringValue(128));
                    else if ((scope == Scope.Root || scope == Scope.Body) && key == "service_tier") fields.Tier = Safe(StringValue(32), Label);
                    else if (!request && (scope == Scope.Root || scope == Scope.Body) && key == "id") fields.ResponseId = Safe(StringValue(192), Id);
                    else StringValue(0);
                }
                else if (Peek == 'f' || Peek == 't' || Peek == 'n')
                {
                    string token = Peek == 'f' ? "false" : Peek == 't' ? "true" : "null";
                    foreach (char c in token) Require(Take(c));
                    if (request && scope == Scope.Root && key == "generate") fields.Warmup = token == "false";
                }
                else
                {
                    long? value = Number(scope == Scope.Usage || scope == Scope.Output || scope == Scope.Input);
                    if (scope == Scope.Usage)
                    {
                        if (key == "input_tokens") fields.Input = value;
                        if (key == "output_tokens") fields.Output = value;
                        if (key == "total_tokens") fields.Total = value;
                    }
                    if (scope == Scope.Input && key == "cached_tokens") fields.Cached = value;
                    if (scope == Scope.Output && key == "reasoning_tokens") fields.Reasoning = value;
                }
            }

            private void Digits()
            {
                int start = pos;
                while (Peek >= '0' && Peek <= '9') pos++;
                Require(pos != start);
            }

            private long? Number(bool capture)
            {
                int start = pos;
                if (Take('-')) capture = false;
                if (!Take('0')) Digits();
                if (Take('.')) { Digits(); capture = false; }
                if (Take('e') || Take('E'))
                {
                    if (!Take('+')) Take('-');
                    Digits();
                    capture = false;
                }
                long result;
                return capture && pos - start <= 19 && Int64.TryParse(text.Substring(start, pos - start),
                    NumberStyles.None, CultureInfo.InvariantCulture, out result) ? result : (long?)null;
            }

            private string StringValue(int limit)
            {
                Require(Take('"'));
                var value = limit == 0 ? null : new StringBuilder();
                while (!Take('"'))
                {
                    Require(Peek >= ' ');
                    char c = text[pos++];
                    if (c == '\\')
                    {
                        if (Take('u'))
                        {
                            Require(pos + 4 <= text.Length);
                            int code = 0;
                            for (int i = 0; i < 4; i++)
                            {
                                char ch = text[pos++];
                                int digit = ch >= '0' && ch <= '9' ? ch - '0' :
                                    ch >= 'A' && ch <= 'F' ? ch - 'A' + 10 :
                                    ch >= 'a' && ch <= 'f' ? ch - 'a' + 10 : -1;
                                Require(digit >= 0);
                                code = (code << 4) | digit;
                            }
                            c = (char)code;
                        }
                        else
                        {
                            int i = "\"\\/bfnrt".IndexOf(Peek);
                            Require(i >= 0);
                            c = "\"\\/\b\f\n\r\t"[i];
                            pos++;
                        }
                    }
                    if (value != null && value.Length == limit) value = null;
                    if (value != null) value.Append(c);
                }
                return value == null ? null : value.ToString();
            }
        }
    }

    // Tap a response without delaying forwarding until the whole stream ends.
    // Keep at most one bounded JSON body or SSE event, not an entire transcript.
    internal sealed class WireFeed
    {
        private static readonly UTF8Encoding Strict = new UTF8Encoding(false, true);
        private readonly Action<WireFields> receive;
        private readonly bool sse;
        private readonly MemoryStream buffer = new MemoryStream();
        private int lineStart;
        private bool firstLine = true, previousCr, dropping, hasBytes, finished;

        public WireFeed(bool sse, Action<WireFields> receive)
        {
            this.sse = sse;
            this.receive = receive;
        }

        public void Append(byte[] bytes, int offset, int count)
        {
            if (finished || count == 0) return;
            if (!sse) { Add(bytes, offset, count); return; }

            int end = offset + count;
            while (offset < end)
            {
                if (previousCr)
                {
                    previousCr = false;
                    if (bytes[offset] == '\n') { offset++; continue; }
                }
                int start = offset;
                while (offset < end && bytes[offset] != '\r' && bytes[offset] != '\n') offset++;
                if (offset > start)
                {
                    hasBytes = true;
                    Add(bytes, start, offset - start);
                }
                if (offset == end) return;
                previousCr = bytes[offset++] == '\r';
                EndLine();
            }
        }

        private void Add(byte[] bytes, int offset, int count)
        {
            if (dropping) return;
            if (buffer.Length + count > WireFields.MaxBytes)
            {
                // Do not parse a valid-looking suffix of an oversized event.
                dropping = true;
                Reset();
                return;
            }
            buffer.Write(bytes, offset, count);
        }

        private void EndLine()
        {
            if (!hasBytes) { Dispatch(); firstLine = false; return; }
            hasBytes = false;
            bool bom = firstLine;
            firstLine = false;
            if (dropping) return;
            byte[] raw = buffer.GetBuffer();
            int start = lineStart, end = (int)buffer.Length;
            if (bom && end >= 3 && raw[0] == 0xef && raw[1] == 0xbb && raw[2] == 0xbf) start += 3;
            // Compact only "data" fields into JSON. Ignore comments, event
            // names, retry hints and SSE IDs, none of which are response IDs.
            if (end - start >= 4 && raw[start] == 'd' && raw[start + 1] == 'a' &&
                raw[start + 2] == 't' && raw[start + 3] == 'a' &&
                (end == start + 4 || raw[start + 4] == ':'))
            {
                start = Math.Min(end, start + 5);
                if (start < end && raw[start] == ' ') start++;
                Buffer.BlockCopy(raw, start, raw, lineStart, end - start);
                lineStart += end - start;
                raw[lineStart++] = (byte)'\n';
            }
            Array.Clear(raw, lineStart, end - lineStart);
            buffer.SetLength(lineStart);
        }

        private void Reset()
        {
            Array.Clear(buffer.GetBuffer(), 0, (int)buffer.Length);
            buffer.SetLength(0);
            lineStart = 0;
        }

        private void Dispatch()
        {
            WireFields fields = null;
            try
            {
                if (!dropping && buffer.Length != 0)
                {
                    string data = Strict.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
                    if (data != "[DONE]\n") fields = WireFields.Parse(data, false);
                }
            }
            catch (DecoderFallbackException) { } // Invalid UTF-8 cannot support a reliable comparison.
            finally { Reset(); dropping = false; }
            if (fields != null) receive(fields);
        }

        public void Finish()
        {
            if (finished) return;
            finished = true;
            if (sse && hasBytes) EndLine();
            Dispatch();
        }
    }
}
