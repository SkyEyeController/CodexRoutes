using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace CodexRoutes
{
    internal static class DesktopLinkTests
    {
        private const string Provider = "[model_providers.custom]";
        private const string Example = "model_provider = \"custom\"\nnotify = [\"notify\", \"a#b\"]\n" +
            "# a local comment\n" + Provider + " # synthetic\n" +
            "name = \"Custom\"\nwire_api = \"responses\"\nrequires_openai_auth = true\nsupports_websockets = true\n" +
            "[projects.'D:\\Example 项目']\ntrust_level = \"trusted\"\n[features]\n" +
            "labels = [\n  \"first\",\n  'second',\n]\nflag = false";
        private const string PathPart = "/0123456789abcdef0123456789abcdef01234567";
        private const string Loopback = "http://127.0.0.1:";
        private static readonly Encoding NoBom = new UTF8Encoding(false);

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("DesktopLinkTests: " + name);
        }

        public static void Run()
        {
            string home = Path.GetFullPath(Path.Combine("build", "desktop-link-" + Guid.NewGuid().ToString("N")));
            string file = Path.Combine(home, "config.toml");
            Directory.CreateDirectory(home);
            var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
            try
            {
                var link = new DesktopLink(home);
                listener.Start();
                string url = Loopback + ((IPEndPoint)listener.LocalEndpoint).Port + PathPart;
                Check(!link.Eligible && !link.Attach(url) && !File.Exists(file), "absent file");
                foreach (string nl in new[] { "\r\n", "\n" })
                foreach (bool bom in new[] { false, true })
                {
                    var encoding = new UTF8Encoding(bom);
                    string source = Example.Replace("\n", nl);
                    File.WriteAllText(file, source, encoding);
                    byte[] before = File.ReadAllBytes(file);
                    Check(link.Eligible && !link.Attached && !link.HasStaleEntry, "eligible");
                    Check(link.Attach(url) && link.Attached && !link.Eligible && !link.Attach(url), "attach once");
                    string after = File.ReadAllText(file);
                    Check(after.Contains("base_url = \"" + url + "\" # CodexRoutes") &&
                        after.Split('\n').Length == source.Split('\n').Length + 1, "one line only");
                    var other = new DesktopLink(home);
                    Check(!other.HasStaleEntry && !other.RemoveStaleEntry() && !other.Attach(url), "protect live relay");
                    Check(link.Restore() && link.Restore() && !link.Attached, "restore");
                    Check(before.SequenceEqual(File.ReadAllBytes(file)), "preserve original bytes");
                }

                foreach (string bad in new[] {
                    Example.Replace("custom", "other"), Example.Replace("true", "false"),
                    Example.Replace("wire_api", "other"), Example.Replace("responses", "chat"),
                    Example.Replace("name =", "env_key = 'key'\nname ="),
                    Example.Replace("name =", "base_url = 'https://example.test'\nname ="),
                    Example.Replace("name =", "name = 'duplicate'\nname ="),
                    Example + "\n" + Provider, Example + "\n[model_providers.custom.auth]\ncommand = 'test'",
                    Example + "\n[model_providers.elsewhere]", Example + "\n[profiles.work]",
                    "model_provider = 'custom'\n" + Example, "profile = 'test'\n" + Example,
                    "openai_base_url = 'https://example.test'\n" + Example,
                    "\"chatgpt_base_url\" = 'https://example.test'\n" + Example,
                    "model_providers.custom.base_url = 'https://example.test'\n" + Example,
                    "text = \"\"\"\n" + Example + "\n\"\"\"", Example + "\nmalformed",
                    Example + "\nunknown = 'unfinished", Example.Replace("labels = [", "labels = [\n["),
                    Example + "\n[features.", Example + "\n\0"
                })
                {
                    File.WriteAllText(file, bad, NoBom);
                    Check(!link.Eligible && !link.Attach(url) && File.ReadAllText(file) == bad, "refuse unsupported config");
                }
                File.WriteAllText(file, Example, NoBom);
                foreach (string badUrl in new[] { "https://example.test", Loopback + "65536" + PathPart,
                    Loopback + "0" + PathPart, url + "/", url + "\n", url.ToUpperInvariant(),
                    url.Replace("127.0.0.1", "localhost"), url.Replace("127.0.0.1", "127.0.0.2") })
                    Check(!link.Attach(badUrl) && File.ReadAllText(file) == Example, "reject invalid URL");

                using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    Check(!link.Attach(url), "concurrent reader");
                var second = new DesktopLink(home);
                bool one = false, two = false;
                Parallel.Invoke(() => one = link.Attach(url), () => two = second.Attach(url));
                Check(one != two, "only one owner");
                var owner = one ? link : second;
                string changed = File.ReadAllText(file).Replace("flag = false", "flag = true") + "\n# Independent edit";
                File.WriteAllText(file, changed, NoBom);
                Check(owner.Restore() && File.ReadAllText(file) ==
                    Example.Replace("flag = false", "flag = true") + "\n# Independent edit", "preserve independent edits");
                Check(owner.Attach(url), "reattach");
                string intact = File.ReadAllText(file);
                string conflict = intact.Replace(url, "https://example.test");
                File.WriteAllText(file, conflict, NoBom);
                Check(!owner.Restore() && File.ReadAllText(file) == conflict, "never overwrite edited entry");
                string alternate = Example.Replace("custom", "other");
                File.WriteAllText(file, alternate, NoBom);
                Check(owner.Restore() && !owner.Attached && File.ReadAllText(file) == alternate,
                    "user removed entry and changed providers");
                File.WriteAllText(file, intact, NoBom);
                listener.Stop();
                var recovery = new DesktopLink(home);
                Check(recovery.HasStaleEntry && recovery.RemoveStaleEntry() && recovery.Eligible &&
                    !recovery.HasStaleEntry && !recovery.RemoveStaleEntry(), "remove dead relay only");
                Check(Directory.GetFiles(home).Length == 1, "no backups");
            }
            finally
            {
                listener.Stop();
                File.Delete(file);
                Directory.Delete(home);
            }
        }
    }
}
