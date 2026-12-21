using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace CodexRoutes
{
    internal static class BenchmarkTests
    {
        private static void Check(bool ok, string reason)
        {
            if (!ok) throw new Exception("Benchmarks: " + reason);
        }

        private static void Malformed(string answer)
        {
            try { Benchmarks.Grade(false, answer); }
            catch (FormatException) { return; }
            throw new Exception("Benchmarks: malformed input accepted");
        }

        // Resolve the queries from the actual displayed table, independently of its generator.
        private static string[] ResolveTable(string prompt)
        {
            int section = 0;
            var table = prompt.Split('\n')
                .Where(line => {
                    if (line.StartsWith("[第 ", StringComparison.Ordinal)) section++;
                    return line.StartsWith("R", StringComparison.Ordinal) && line.Contains("|");
                })
                .Select(line => line.Split('|'))
                .Select(row => new {
                    Section = section, Id = row[0], Next = row[1], Group = row[2],
                    In = Int32.Parse(row[3], CultureInfo.InvariantCulture),
                    Out = Int32.Parse(row[4], CultureInfo.InvariantCulture)
                })
                .Select(r => new { r.Section, r.Id, r.Next, r.Group, r.In, r.Out, Net = r.In - r.Out })
                .ToDictionary(r => r.Id);
            Check(section == 20 && table.Count == 960, "record count");
            Check(table.Values.All(r => table.ContainsKey(r.Next)), "broken link");
            Check(table.Values.GroupBy(r => r.Section).All(g => g.Select(r => r.Group).Distinct().Count() == 48),
                "each group once per section");

            var first = table[table[table[table["R0059"].Next].Next].Next];
            var a = table[table[table["R0011"].Next].Next];
            var b = table[table[table["R0772"].Next].Next];
            var best = table.Values.Where(r => r.Group == "G31" && new[] {2, 8, 13, 19}.Contains(r.Section))
                .OrderByDescending(r => r.Net).ToArray();
            Check(best.Length == 4 && best[0].Net > best[1].Net, "unique max");
            var start = table.Values.Single(r => r.Group == "G24" && r.Section == 6);
            var mid = table[start.Next];
            var end = table[mid.Next];
            var wins = new[] {2, 6, 9, 13, 16, 19}
                .Where(n => table.Values.Single(r => r.Section == n && r.Group == "G03").Net >
                            table.Values.Single(r => r.Section == n && r.Group == "G22").Net)
                .Select(n => n.ToString("00", CultureInfo.InvariantCulture));
            var positive = table.Values.Where(r => r.Group == table["R0644"].Group && r.Net > 0).ToArray();
            return new[] {
                first.Id + "," + first.Net, (a.In + b.In) + "," + (a.Out + b.Out),
                best[0].Id + "," + best[0].Net, end.Id + "," + (start.Net + mid.Net + end.Net),
                String.Join(",", wins), positive.Length + "," + positive.Sum(r => r.Net)
            };
        }

        public static void Run()
        {
            string simple = Benchmarks.Prompt(false);
            string large = Benchmarks.Prompt(true);
            Check(simple == Benchmarks.Prompt(false) && large == Benchmarks.Prompt(true), "repeatability");
            int bytes = Encoding.UTF8.GetByteCount(large);
            Check(bytes >= 20 * 1024 && bytes < 40 * 1024, "long prompt size");
            var shortKey = new[] { "23,4,1,1,11,2", "11,9,8", "11,27,32,5", "CFBADE", "ABD", "564" };
            foreach (bool lengthy in new[] { false, true })
            {
                string[] key = lengthy ? ResolveTable(large) : shortKey;
                string prompt = lengthy ? large : simple;
                Check(!key.Any(value => prompt.Contains(value)), "answers exposed");
                var lines = key.Select((s, i) => (i + 1) + "=" + s).ToArray();
                foreach (string newline in new[] { "\n", "\r", "\r\n" })
                {
                    string content = String.Join(newline, lines.Reverse()).Replace(",", "， ").Replace("=", "： ");
                    var result = Benchmarks.Grade(lengthy, "```text" + newline +
                        content.ToLowerInvariant() + newline + "```");
                    Check(result.Length == 6 && result.All(x => x == null), "valid code fence or answers");
                }
                lines[3] = "4=?";
                var partial = Benchmarks.Grade(lengthy, String.Join("\n", lines));
                Check(partial.Count(s => s != null) == 1 && partial[3].Contains(key[3]), "per-question feedback");
            }
            Malformed(null);
            Malformed(new string('1', 5000));
            Malformed("1=a\n2=b\n3=c\n4=d\n5=e");
            Malformed("1=a\n2=b\n3=c\n4=d\n5=e\n5=f");
            Malformed("1=a\n2=b\n3=c\n4=d\n5=e\n6= ");
            Malformed("1=a\n2=b\n3=c\n4=d\n5=e\n6=f\nextra");
            Malformed("```\n1=a\n2=b\n3=c\n4=d\n5=e\n6=f");
        }
    }
}
