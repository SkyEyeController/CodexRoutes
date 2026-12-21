using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace CodexRoutes
{
    // Only invoked by the desktop opt-in flow. No config is created or copied.
    // Limit editing to an unambiguous subset of TOML. A general TOML rewrite
    // could silently discard comments, nested settings or other recent edits.
    internal sealed class DesktopLink
    {
        private const string Marker = "# CodexRoutes temporary desktop link v1";
        private const string Url = @"http://127\.0\.0\.1:(?<port>[1-9][0-9]{0,4})/[0-9a-f]{40}";
        private static readonly Regex Endpoint = new Regex(@"\A" + Url + @"\z");
        private static readonly Regex Entry = new Regex("\\Abase_url = \"(?<url>" + Url + ")\" " + Marker + "\\z");
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private const string Quoted = @"""(?:[^""\\]|\\.)*""|'[^']*'";
        private const string Part = "(?:[a-zA-Z0-9_-]+|" + Quoted + ")";
        private const string Key = @"(?<first>" + Part + @")(?:\s*\.\s*" + Part + @")*";
        private static readonly Regex Section = new Regex(@"\A\s*" + Key + @"\s*\z");
        private static readonly Regex Setting = new Regex(@"\A(?<key>" + Key + @")\s*=\s*(?<value>.+)\z");
        private static readonly Regex Scalar = new Regex(@"\A(?:" + Quoted +
            @"|true|false|[+-]?\d[\d_]*(?:\.\d+)?(?:[eE][+-]?\d+)?|0x[0-9a-fA-F_]+)\z");
        private static readonly Regex ArrayValue = new Regex(@"\A\[\s*(?:(?:" + Quoted +
            @")\s*(?:,\s*(?:" + Quoted + @")\s*)*,?\s*)?\]\z");
        private readonly string file;
        private string owned, seenStale;
        private readonly object gate = new object();

        public DesktopLink(string home)
        {
            if (String.IsNullOrWhiteSpace(home) || !Regex.IsMatch(home, @"\A[a-zA-Z]:[\\/]")) return;
            try { file = Path.GetFullPath(Path.Combine(home, "config.toml")); }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (IOException) { }
        }

        public bool Attached { get { lock (gate) return owned != null; } }
        public bool Eligible { get { return Apply(Action.Check, null); } }
        public bool HasStaleEntry { get { return Apply(Action.Stale, null); } }
        public bool Attach(string localBase) { return Apply(Action.Attach, localBase); }
        public bool Restore() { return Apply(Action.Restore, null); }
        public bool RemoveStaleEntry() { return Apply(Action.Remove, null); }

        private enum Action { Check, Stale, Attach, Restore, Remove }

        private static int Port(string url)
        {
            Match m = Endpoint.Match(url ?? "");
            if (!m.Success) return 0;
            int port = Int32.Parse(m.Groups["port"].Value, CultureInfo.InvariantCulture);
            return port > 65535 ? 0 : port;
        }

        private bool Apply(Action action, string localBase)
        {
            lock (gate)
            {
                if (action == Action.Restore && owned == null) return true;
                if (file == null || (owned != null && action != Action.Restore) ||
                    (action == Action.Attach && Port(localBase) == 0)) return false;
                try
                {
                    bool write = action != Action.Check && action != Action.Stale;
                    if (!PlainPath()) return false;
                    using (var stream = new FileStream(file, FileMode.Open, write ? FileAccess.ReadWrite : FileAccess.Read,
                        write ? FileShare.None : FileShare.Read, 4096, write ? FileOptions.WriteThrough : FileOptions.None))
                    {
                        // Leave headroom for a marker inserted at the size boundary.
                        int limit = action == Action.Check || action == Action.Attach ? 1024 * 1024 : 2 * 1024 * 1024;
                        if (!SameFile(stream) || stream.Length > limit) return false;
                        byte[] before = new byte[(int)stream.Length];
                        int pos = 0;
                        while (pos < before.Length)
                        {
                            int n = stream.Read(before, pos, before.Length - pos);
                            if (n == 0) return false;
                            pos += n;
                        }
                        string text = Utf8.GetString(before);
                        // A user may remove the temporary setting manually and
                        // then switch to a provider outside our editable subset.
                        // If both the URL and marker are gone, release ownership
                        // without rewriting the new configuration.
                        if (action == Action.Restore && !text.Contains(Marker) &&
                            !text.Contains(owned.Substring(owned.LastIndexOf('/') + 1)))
                        {
                            owned = null;
                            return true;
                        }
                        var layout = new Layout();
                        if (!layout.Scan(text)) return false;
                        if (action == Action.Check) return layout.Link == null;
                        if (action == Action.Attach)
                        {
                            if (layout.Link != null) return false;
                            string line = "base_url = \"" + localBase + "\" " + Marker + layout.Newline;
                            Rewrite(stream, before, text.Insert(layout.Insert, line));
                            owned = localBase;
                            return true;
                        }
                        if (action == Action.Restore)
                        {
                            if (layout.Link != null && layout.Link != owned) return false;
                            if (layout.Link != null)
                                Rewrite(stream, before, text.Remove(layout.Start, layout.Length));
                            owned = null;
                            return true;
                        }
                        if (layout.Link == null || (action == Action.Remove && seenStale != null && seenStale != layout.Link))
                            return false;
                        // An exclusive bind tests for an unused port without sending
                        // traffic and keeps it unoccupied throughout removal.
                        using (var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                        {
                            reservation.ExclusiveAddressUse = true;
                            reservation.Bind(new IPEndPoint(IPAddress.Loopback, Port(layout.Link)));
                            if (action == Action.Stale) seenStale = layout.Link;
                            else
                            {
                                Rewrite(stream, before, text.Remove(layout.Start, layout.Length));
                                seenStale = null;
                            }
                            return true;
                        }
                    }
                }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
                catch (SocketException) { return false; }
                catch (DecoderFallbackException) { return false; }
                catch (System.Security.SecurityException) { return false; }
            }
        }

        // Keep the same exclusively locked file handle and ACL. No on-disk
        // backup containing the user's unrelated settings. Flush before success.
        private static void Rewrite(FileStream stream, byte[] before, string updated)
        {
            byte[] after = Utf8.GetBytes(updated);
            int start = 0;
            while (start < before.Length && start < after.Length && before[start] == after[start]) start++;
            try { WriteTail(stream, after, start); }
            catch
            {
                WriteTail(stream, before, start);
                throw;
            }
        }

        private static void WriteTail(FileStream stream, byte[] bytes, int start)
        {
            if (stream.Length < bytes.Length) stream.SetLength(bytes.Length);
            stream.Position = start;
            stream.Write(bytes, start, bytes.Length - start);
            stream.SetLength(bytes.Length);
            stream.Flush(true);
        }

        private bool PlainPath()
        {
            if (file.IndexOf(':', 2) != -1 || new DriveInfo(file.Substring(0, 3)).DriveType == DriveType.Network)
                return false;
            string path = Path.GetPathRoot(file);
            foreach (string segment in file.Substring(path.Length).Split(Path.DirectorySeparatorChar))
            {
                path = Path.Combine(path, segment);
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoNative
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

        private bool SameFile(FileStream stream)
        {
            FileInfoNative info;
            var path = new StringBuilder(1024);
            uint n = GetFinalPathNameByHandle(stream.SafeFileHandle, path, (uint)path.Capacity, 0);
            return n > 0 && n < path.Capacity && String.Equals(path.ToString(), @"\\?\" + file,
                StringComparison.OrdinalIgnoreCase) && GetFileInformationByHandle(stream.SafeFileHandle, out info)
                && info.Links == 1;
        }

        private sealed class Layout
        {
            public int Insert, Start, Length;
            public string Newline, Link;
            private readonly HashSet<string> fields = new HashSet<string>();
            private bool root = true, selected, custom;
            private string array;

            // Comments and quoted '#' must be distinguished. Reject multiline
            // strings so a header inside a prompt can never be mistaken for TOML.
            private static string Code(string raw)
            {
                char quote = '\0';
                for (int i = 0; i < raw.Length; i++)
                {
                    char c = raw[i];
                    if ((c < 32 && c != '\t') || c == 127) return null;
                    if (quote != 0)
                    {
                        if (quote == '"' && c == '\\') i++;
                        else if (quote == c) quote = '\0';
                    }
                    else if (c == '#') return raw.Substring(0, i).Trim();
                    else if (c == '"' || c == '\'')
                    {
                        if (i + 2 < raw.Length && raw[i + 1] == c && raw[i + 2] == c) return null;
                        quote = c;
                    }
                }
                return quote == 0 ? raw.Trim() : null;
            }

            private static bool Reserved(string name)
            {
                switch (name.Trim('"', '\''))
                {
                    case "model_provider": case "model_providers": case "openai_base_url":
                    case "chatgpt_base_url": case "profile": case "profiles": case "gateway":
                    case "config_server": case "base_url": case "auth": case "env_key":
                    case "requires_openai_auth": case "api_key": case "openai_api_key":
                    case "experimental_bearer_token": return true;
                    default: return name.Contains("\\");
                }
            }

            public bool Scan(string text)
            {
                if (text.IndexOf('\0') >= 0) return false;
                int pos = text.StartsWith("\uFEFF", StringComparison.Ordinal) ? 1 : 0;
                while (pos < text.Length)
                {
                    int start = pos, lf = text.IndexOf('\n', pos);
                    pos = lf < 0 ? text.Length : lf + 1;
                    bool crlf = lf > start && text[lf - 1] == '\r';
                    int end = lf < 0 ? text.Length : crlf ? lf - 1 : lf;
                    string raw = text.Substring(start, end - start);
                    if (raw.IndexOf('\r') >= 0 || (raw.Contains(Marker) && (!custom || !Entry.IsMatch(raw))))
                        return false;
                    string line = Code(raw);
                    if (line == null) return false;
                    if (line.Length == 0) continue;
                    if (array != null)
                    {
                        array += " " + line;
                        if (array.Length > 32768) return false;
                        if (line.EndsWith("]", StringComparison.Ordinal))
                        {
                            if (!ArrayValue.IsMatch(array)) return false;
                            array = null;
                        }
                        continue;
                    }
                    if (line[0] == '[')
                    {
                        root = false;
                        int edge = line.StartsWith("[[", StringComparison.Ordinal) ? 2 : 1;
                        if (line.Length <= edge * 2 || !line.EndsWith(edge == 2 ? "]]" : "]", StringComparison.Ordinal))
                            return false;
                        var name = Section.Match(line.Substring(edge, line.Length - edge * 2));
                        if (!name.Success) return false;
                        custom = line == "[model_providers.custom]";
                        if (!custom && Reserved(name.Groups["first"].Value)) return false;
                        if (custom)
                        {
                            if (Insert != 0 || lf < 0) return false;
                            Insert = pos;
                            Newline = crlf ? "\r\n" : "\n";
                        }
                        continue;
                    }
                    var setting = Setting.Match(line);
                    if (!setting.Success) return false;
                    string key = setting.Groups["key"].Value, value = setting.Groups["value"].Value;
                    if (custom)
                    {
                        if (!fields.Add(key)) return false;
                        switch (key)
                        {
                            case "name":
                                if (!Regex.IsMatch(value, @"\A(?:""[^""\\]+""|'[^']+')\z")) return false;
                                break;
                            case "requires_openai_auth": case "supports_websockets":
                                if (value != "true") return false;
                                break;
                            case "wire_api":
                                if (value != "\"responses\"" && value != "'responses'") return false;
                                break;
                            case "base_url":
                                var marker = Entry.Match(raw);
                                if (!marker.Success || Port(marker.Groups["url"].Value) == 0) return false;
                                Link = marker.Groups["url"].Value;
                                Start = start;
                                Length = pos - start;
                                break;
                            default: return false;
                        }
                    }
                    else if (root && key == "model_provider")
                    {
                        if (selected || (value != "\"custom\"" && value != "'custom'")) return false;
                        selected = true;
                    }
                    else
                    {
                        if (root && Reserved(setting.Groups["first"].Value)) return false;
                        if (value.StartsWith("[", StringComparison.Ordinal) && !value.EndsWith("]", StringComparison.Ordinal))
                            array = value;
                        else if (!Scalar.IsMatch(value) && !ArrayValue.IsMatch(value)) return false;
                    }
                }
                return array == null && selected && Insert != 0 && fields.Contains("name")
                    && fields.Contains("wire_api") && fields.Contains("requires_openai_auth");
            }
        }
    }
}
