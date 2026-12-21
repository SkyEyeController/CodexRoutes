using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace CodexRoutes
{
    internal static class IntegratedTests
    {
        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception("IntegratedTests: " + message);
        }
        public static void Run()
        {
            string dir = Path.GetFullPath(Path.Combine("build", "integrated-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "config.toml");
            string config = "model_provider = \"custom\"\n[model_providers.custom]\nname = \"demo\"\n" +
                "wire_api = \"responses\"\nrequires_openai_auth = true\nsupports_websockets = true\n";
            File.WriteAllText(file, config);
            var preference = new DesktopPreference(dir, dir);
            Dashboard panel = null;
            try
            {
                panel = new Dashboard(dir, dir);
                panel.StartAccess(true);
                Check(panel.ActiveWireRows() != null && !panel.ActiveWireRows().Any(), "automatic listener");
                Check(File.ReadAllText(file) == config && !preference.Enabled, "no consent, no config changes");
                Check(((TextBlock)panel.View.FindName("Connection")).Text.Contains("尚未收到"), "ready is not connected");
                panel.Shutdown();
                Check(panel.ActiveWireRows() == null, "stop on shutdown");
                Check(!new DesktopPreference(dir, null).Set(true), "no consent file in memory-only mode");
                Check(preference.Set(true) && !new DesktopPreference(dir + "-other", dir).Enabled, "scope by home");
                panel = new Dashboard(dir, dir);
                panel.StartAccess(false);
                Check(panel.ActiveWireRows() == null && File.ReadAllText(file) == config, "logs-only overrides consent");
                panel.Shutdown();
                panel = new Dashboard(dir, dir);
                panel.StartAccess(true);
                bool overridden = new[] { "OPENAI_BASE_URL", "CODEX_OPENAI_BASE_URL", "CHATGPT_BASE_URL" }
                    .Any(key => !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key)));
                if (overridden) Check(File.ReadAllText(file) == config, "environment override");
                else Check(File.ReadAllText(file).Contains("base_url = \"http://127.0.0.1:"), "automatic opt-in");
                Check(panel.CanExit(null), "normal clean exit");
                panel.Shutdown();
                Check(preference.Enabled && File.ReadAllText(file) == config, "restore and remember");
                panel = new Dashboard(dir, dir);
                panel.StartAccess(true);
                Display(panel);
                panel.Shutdown();
                Check(File.ReadAllText(file) == config, "restore on shutdown");
                Check(preference.Set(false) && !preference.Enabled, "opt-out");
            }
            finally
            {
                if (panel != null) panel.Shutdown();
                preference.Set(false);
                File.Delete(file);
                Directory.Delete(dir);
            }
        }
        private static void Display(Dashboard panel)
        {
            var root = panel.View;
            var rows = (ListBox)root.FindName("Rows");
            var packet = new WireRow { Utc = DateTime.UtcNow.AddSeconds(-10), Key = 91, Status = 101, Effort = "high",
                RequestModel = "sample-model", Transport = "WebSocket", Path = "/responses", State = "接收中",
                ResponseId = "resp-demo-0001", Sent = 32140, FirstMs = 510, Tier = "default" };
            var call = Call.FromWire(packet);
            var sample = new Snapshot { DbOnline = true, Updated = true, Items = new List<Call> { call },
                Status = "请求库在线   ·   近 24 小时活跃文件 8" };
            panel.Accept(sample);
            ((RadioButton)root.FindName("Packets")).IsChecked = true;
            rows.SelectedIndex = 0;
            Check(((TextBlock)root.FindName("Source")).Text == "通信" &&
                ((Border)root.FindName("Packet")).Visibility == Visibility.Visible, "live details");
            packet.State = "已完成";
            packet.HeaderModel = packet.BodyModel = packet.RequestModel;
            packet.Received = 12945;
            packet.DurationMs = 6850;
            for (int i = 0; i < 8; i++)
            {
                var capture = packet.Copy();
                capture.Key += i;
                capture.Utc = packet.Utc.AddSeconds(-12 * i);
                capture.ResponseId += i == 0 ? "" : "-" + i;
                if (i == 2) capture.BodyModel = "sample-other";
                if (i == 3) capture.HeaderModel = capture.BodyModel = null;
                var req = new Request { Id = i + 1, Utc = capture.Utc, Thread = "demo-thread01", Turn = "turn-0000" + i,
                    Model = packet.RequestModel, Transport = packet.Transport, Path = packet.Path, Effort = packet.Effort };
                var use = new Usage { Utc = req.Utc.AddSeconds(7), Thread = req.Thread, Turn = req.Turn, Role = "主会话",
                    Model = req.Model, Provider = "custom", Total = 14450 + i, Response = capture.ResponseId };
                sample.Items.Add(new Call { Req = req, Use = use, Wire = capture });
            }
            sample.Items.RemoveAt(0);
            var perf = sample.Items[0].Perf;
            perf.Turn.Value = 1.6;
            perf.First.Value = 1.2;
            perf.Speed.Value = 45.6;
            perf.Reason.Value = 48;
            foreach (var m in perf.Metrics) m.Compare(Enumerable.Range(1, 29).Select(n =>
                m.Value.Value * (1 + (n % 5 - 2) * .06)), m == perf.Reason);
            sample.Items.Add(new Call { Req = new Request { Utc = packet.Utc, Thread = "log", Model = "log" } });
            panel.Accept(sample);
            panel.UpdateConnection(sample.Items.Take(8).Select(c => c.Wire).ToArray());
            Check(rows.Items.Count == 8 && rows.SelectedItem == sample.Items[0] &&
                ((TextBlock)root.FindName("Source")).Text == "通信 + 日志", "selection after merge");
            TestRunner.Render(root, 1120, 750, "build/integrated.png");
            foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
            {
                TestRunner.Render(root, 875, 530, scale == 1 ? "build/integrated-small.png" : null, scale);
                foreach (string name in new[] { "Source", "SentModel", "HeadModel", "BodyModel", "WireStats" })
                    TestRunner.CheckTextBounds(root, name);
                Check(rows.ActualHeight >= 45, "compact row height");
            }
            ((RadioButton)root.FindName("All")).IsChecked = true;
            rows.SelectedIndex = 8;
            Check(((Border)root.FindName("Packet")).Visibility == Visibility.Collapsed &&
                ((TextBlock)root.FindName("SentModel")).Text == "—", "clear stale packet");
        }
    }
}
