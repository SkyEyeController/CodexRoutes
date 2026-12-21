using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexRoutes
{
    internal static class TestRunner
    {
        [STAThread]
        public static int Main()
        {
            try
            {
                RequestTests.Run();
                RolloutTests.Run();
                BenchmarkTests.Run();
                TestItemMatching();
                TestDashboardLayout();
                TestDashboard();
                TestBenchmarkWindow();
                WireParserTests.Run();
                WireTests.Run();
                WireSocketTests.Run();
                WireViewTests.Run();
                WireHistoryTests.Run();
                DesktopLinkTests.Run();
                IntegratedTests.Run();
                Console.WriteLine("PASS: integrated loopback relay, HTTP, SSE, WebSocket, metadata, correlation, desktop link and view.");
                PerformanceTests.Run();
                Console.WriteLine("PASS: traces, pairing, rollouts, performance, persistence, benchmarks, views and filters.");
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }

        private static void TestItemMatching()
        {
            var history = new History();
            var t = DateTime.UtcNow;
            var r = new Request { Id=5, Thread="a", Turn="b", Model="demo", Utc=t };
            var objects = new[] {
                new FirstItem { Id=7, Utc=t.AddSeconds(3), Thread="a", Turn="b", Kind="message" },
                new FirstItem { Id=6, Utc=t.AddSeconds(1), Thread="a", Turn="c", Kind="reasoning" },
                new FirstItem { Id=3, Utc=t, Thread="a", Turn="b", Kind="message" }
            };
            history.Add(new[] { r }, new Usage[0], t, objects);
            if (history.Items.Single().Item.Id != 7) throw new Exception("first item selection");
            var timing = new TurnTiming { Utc=t.AddSeconds(6), Thread="a", Turn="b", FirstTokenMs=100 };
            history.Add(new Request[0], new Usage[0], t, new[] {
                new FirstItem { Id=8, Utc=t.AddSeconds(2), Thread="a", Turn="b", Kind="reasoning" }
            }, new[] { timing });
            if (history.Items.Single().Item.Id != 8 || history.Items.Single().Timing != timing)
                throw new Exception("delayed timings");
        }

        private static void TestBenchmarkWindow()
        {
            var root = new BenchmarkWindow("sample-model", "high", null).View;
            ((TextBox)root.FindName("Answer")).Text = "1=?\n2=?\n3=?\n4=CFBADE\n5=ABD\n6=564";
            ((Button)root.FindName("Grade")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((TextBlock)root.FindName("Score")).Text != "3 / 6") throw new Exception("score");
            ((Button)root.FindName("Save")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((ListBox)root.FindName("History")).Items.Count != 1) throw new Exception("score history");
            Render(root, 910, 645, "build/benchmark-test.png");
            ((RadioButton)root.FindName("LongSet")).IsChecked = true;
            ((Button)root.FindName("Preview")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (((TextBox)root.FindName("Prompt")).Text.Length < 20000) throw new Exception("preview");
        }

        // A TextBlock can have the right ActualHeight and still lose its descenders
        // to a parent panel's layout clip. Check the whole ancestor chain.
        internal static void CheckTextBounds(Grid root, string name)
        {
            var text = (TextBlock)root.FindName(name);
            if (text.ActualWidth <= 0 || text.ActualHeight <= 0) throw new Exception(name + " not visible");
            var overview = (ScrollViewer)root.FindName("Overview");
            if (overview.ScrollableHeight > 0)
            {
                // A long field may start below the viewport. Verify the user can
                // scroll each field fully into view, not merely that it exists.
                text.BringIntoView();
                root.UpdateLayout();
            }
            for (FrameworkElement parent = text; parent != null;
                parent = VisualTreeHelper.GetParent(parent) as FrameworkElement)
            {
                Geometry clip = LayoutInformation.GetLayoutClip(parent);
                if (clip == null) continue;
                Rect bounds = new Rect(text.RenderSize);
                if (parent != text) bounds = text.TransformToAncestor(parent).TransformBounds(bounds);
                Rect limit = clip.Bounds;
                double tolerance = 0.5 / VisualTreeHelper.GetDpi(root).DpiScaleY;
                if (bounds.Bottom > limit.Bottom + tolerance || bounds.Top < limit.Top - tolerance)
                    throw new Exception(String.Format("{0} clipped at {1:P0} by {2}: {3} vs {4}",
                        name, VisualTreeHelper.GetDpi(root).DpiScaleY, parent.GetType().Name, bounds, limit));
            }
        }

        private static void TestDashboardLayout()
        {
            foreach (double scale in new[] { 1.25, 1, 1.5, 1.75, 2 })
            {
                var dashboard = new Dashboard();
                var root = dashboard.View;
                VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
                var call = new Call {
                    Req = new Request { Id = 42, Thread = "demo-00000001", Turn = "demo-00000002",
                        Utc = new DateTime(2026, 1, 1, 12, 30, 0, 250, DateTimeKind.Local).ToUniversalTime(),
                        Path = "/responses", Model = "sample-model", Transport = "WebSocket", Effort = "high" },
                    Use = new Usage { Model = "sample-model", Provider = "example", Role = "主会话", Total = 12000 }
                };
                call.Perf.Turn.Value = 10.25;
                call.Perf.First.Value = 11.50;
                call.Perf.Speed.Value = 25.6;
                call.Perf.Reason.Value = 65.0;
                foreach (var m in call.Perf.Metrics) {
                    m.Reference = new double[24];
                    m.Median = m.Value * 0.86;
                }
                var snapshot = new Snapshot { DbOnline = true, Updated = true, Status = "请求库在线",
                    Items = new List<Call> { call } };
                dashboard.Accept(snapshot);
                var rows = (ListBox)root.FindName("Rows");
                rows.SelectedIndex = 0;
                Render(root, 1144, 750, scale == 1.25 ? "build/layout-125.png" : null, scale);
                CheckSummary(root);
                Render(root, 875, 530, null, scale);
                CheckSummary(root);
                if (((ScrollViewer)root.FindName("Overview")).ScrollableHeight > 0)
                    throw new Exception("Standard fields should fit the overview at " + scale);

                call.Req.Model = call.Use.Model = "example-long-model-with-version-2026-01-01-preview";
                call.Use.Provider = "example-long-provider-name";
                call.Req.Evidence = "Codex 服务端模型日志";
                call.Req.Server = "example-another-long-model-with-extended-name";
                dashboard.Accept(snapshot);
                Render(root, 875, 530, scale == 1.25 ? "build/layout-long.png" : null, scale);
                CheckSummary(root);
                if (((TextBlock)root.FindName("Request")).ActualHeight < 45)
                    throw new Exception("Long model names should wrap");
            }
        }

        private static void CheckSummary(Grid root)
        {
            if (((ListBox)root.FindName("Rows")).ActualHeight < 45)
                throw new Exception("No room for a complete call row");
            foreach (string name in new[] { "Details", "Request", "UsageValue", "Server", "Evidence",
                "Endpoint", "Transport", "Note", "Total", "TurnRef", "FirstRef", "SpeedRef", "ReasonRef", "Verdict" })
                CheckTextBounds(root, name);
        }

        // Use only synthetic data for rendering and interaction tests.
        private static void TestDashboard()
        {
            var dashboard = new Dashboard();
            var root = dashboard.View;
            var mark = (Image)root.FindName("RouteMark");
            if (mark.Source != Desktop.AppIcon || mark.Source.Width != 256 || !mark.Source.IsFrozen)
                throw new Exception("embedded application icon");
            var snapshot = new Snapshot { DbOnline = true, Updated = true,
                Status = "请求库在线   ·   近 24 小时活跃文件 12", Items = new List<Call>() };
            for (int i = 0; i < 16; i++)
            {
                string model = i == 5 ? "codex-auto-review" : "sample-model";
                var req = new Request { Id = i, Utc = DateTime.UtcNow.AddSeconds(-12 * (i+1)),
                    Thread = "demo-00000001", Turn = "turn-00000009", Model = model, Transport = "WebSocket",
                    Effort = "high", Path = "/responses" };
                if (i == 2 || i == 4)
                {
                    req.Server = i == 2 ? model : "sample-other";
                    req.Evidence = "Codex 服务端模型日志";
                }
                var usage = new Usage { Thread = req.Thread, Turn = req.Turn, Response = "demo-" + i,
                    Utc = req.Utc.AddSeconds(7), Model = model, Total = 10400 + i, Provider = "example",
                    Input = 10000, Output = 400 + i, Cached = 8000, Reasoning = 130,
                    Role = i % 3 == 1 ? "子代理" : "主会话" };
                snapshot.Items.Add(new Call { Req = i == 6 ? null : req, Use = i == 3 ? null : usage });
            }
            var example = snapshot.Items[0];
            var metrics = example.Perf;
            metrics.Seconds = 7;
            metrics.Turn.Value = 4;
            metrics.Speed.Value = 400.0 / 7;
            metrics.Reason.Value = 32.5;
            metrics.First.Value = 5.9;
            metrics.Kind = "reasoning";
            foreach (var m in metrics.Metrics)
                m.Compare(Enumerable.Range(1, 29).Select(n => (m == metrics.First ? 1.8 : m.Value.Value)
                    * (1.0 + (n%5 - 2) * .08)), m == metrics.Reason);
            dashboard.Accept(snapshot);
            var rows = (ListBox)root.FindName("Rows");
            if (rows.Items.Count != 15) throw new Exception("job filter");
            Render(root, 1120, 750, "build/desktop-test.png");
            Render(TrendWindow.Build(example), 866, 646, "build/trend-test.png");
            rows.SelectedIndex = 4;
            if (((TextBlock)root.FindName("Server")).Text != "sample-other") throw new Exception("selection");
            Render(root, 875, 530, "build/narrow-test.png");
            ((RadioButton)root.FindName("Alerts")).IsChecked = true;
            if (rows.Items.Count != 1) throw new Exception("performance filter");
            ((RadioButton)root.FindName("Changes")).IsChecked = true;
            if (rows.Items.Count != 1) throw new Exception("server mismatch filter");
            ((RadioButton)root.FindName("All")).IsChecked = true;
            var search = (TextBox)root.FindName("Search");
            search.Text = "review";
            if (rows.Items.Count != 1) throw new Exception("search");
            search.Text = "no-results";
            if (rows.Items.Count != 0) throw new Exception("empty state");
        }

        internal static void Render(FrameworkElement root, int width, int height, string file, double scale = 1)
        {
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
            if (file == null) return;
            var image = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            image.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(file)) png.Save(stream);
        }
    }
}
