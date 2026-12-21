using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodexRoutes
{
    internal static class WireViewTests
    {
        internal static void Run()
        {
            TestAutomaticListener();
            var panel = new WireWindow();
            var root = panel.View;
            var rows = (ListBox)root.FindName("Rows");
            var live = (TextBlock)root.FindName("Live");
            var input = (TextBox)root.FindName("Upstream");
            if (panel.ActiveRows() != null || input.Text != "" || live.Text != "未启动")
                throw new Exception("Wire defaults");
            var official = (Button)root.FindName("ChatGPT");
            official.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (input.Text != "https://chatgpt.com/backend-api/codex" || !input.IsReadOnly ||
                panel.ActiveRows() != null || live.Text != "未启动")
                throw new Exception("Official endpoint selection must not start the proxy");
            official.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (input.IsReadOnly || input.Text != "") throw new Exception("Return to manual entry");
            input.Text = "http://example.invalid/never";
            ((Button)root.FindName("Toggle")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (panel.ActiveRows() != null || !((TextBlock)root.FindName("Notice")).Text.Contains("HTTPS"))
                throw new Exception("Invalid provider should not start");
            input.Text = "https://api.example.invalid/v1";
            official.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            official.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (input.Text != "https://api.example.invalid/v1") throw new Exception("Restore custom base");
            var toggle = (Button)root.FindName("Toggle");
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                string address = ((TextBlock)root.FindName("Local")).Text;
                if (panel.ActiveRows() == null || !input.IsReadOnly || official.IsEnabled || !address.StartsWith("http://127.0.0.1:") ||
                    !address.EndsWith("/••••••••")) throw new Exception("Wire start or masked URL");
                TestRecords(panel, root, rows);
            }
            finally
            {
                if (panel.ActiveRows() != null) toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            if (panel.ActiveRows() != null || input.IsReadOnly || ((TextBlock)root.FindName("Local")).Text.Length != 0 ||
                rows.Items.Count != 0 || ((StackPanel)root.FindName("Details")).Visibility != Visibility.Collapsed)
                throw new Exception("Wire stop or clear");
        }

        private static void TestAutomaticListener()
        {
            var panel = new WireWindow();
            var root = panel.View;
            var live = (TextBlock)root.FindName("Live");
            var toggle = (Button)root.FindName("Toggle");
            int starts = 0, stops = 0;
            panel.RunningChanged += active => { if (active) starts++; else stops++; };
            try
            {
                panel.StartOfficial();
                string local = panel.LocalBase;
                var stats = (TextBlock)root.FindName("RelayStats");
                if (stats.Visibility != Visibility.Visible || !stats.Text.Contains("连接峰值 0 / " + WireProxy.MaxClients) ||
                    !live.Text.Contains("HTTP 0 / " + WireProxy.MaxPerProtocol) ||
                    !live.Text.Contains("WebSocket 0 / " + WireProxy.MaxPerProtocol) ||
                    stats.Text.Contains(local)) throw new Exception("relay diagnostic summary");
                if (local == null || !local.StartsWith("http://127.0.0.1:") || !panel.IsOfficial ||
                    ((TextBox)root.FindName("Upstream")).Text != WireProxy.ChatGptBase ||
                    panel.ActiveConnections != 0 || panel.ActiveRows().Length != 0 || !live.Text.Contains("等待接入") ||
                    Window.GetWindow(root) != null) throw new Exception("Automatic local listener");
                panel.StartOfficial();
                if (starts != 1 || local != panel.LocalBase) throw new Exception("Duplicate automatic listener");
                Render(root, 870, 560, "build/chatgpt-preset.png");

                // Exercise the actual WPF closing event without displaying or focusing a test window.
                Window dialog = panel.SettingsWindow(null);
                dialog.WindowStyle = WindowStyle.None;
                dialog.AllowsTransparency = true;
                dialog.Opacity = 0;
                dialog.ShowActivated = dialog.ShowInTaskbar = false;
                dialog.Show();
                dialog.Close();
                if (dialog.IsVisible || panel.LocalBase != local || panel.SettingsWindow(null) != dialog || stops != 0)
                    throw new Exception("Hiding settings changed the listener");
                dialog.Show();
                if (!dialog.IsVisible || !panel.ConfirmExit(dialog) || panel.LocalBase != local)
                    throw new Exception("Reopen settings");
                int before = 0;
                panel.BeforeStop = () => ++before > 1;
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (before != 1 || panel.LocalBase != local || stops != 0)
                    throw new Exception("Stop cancellation should keep the same listener");
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                dialog.Close();
                if (before != 2 || panel.LocalBase != null || panel.ActiveRows() != null || starts != 1 || stops != 1)
                    throw new Exception("Manual stop");
                if (stats.Visibility != Visibility.Collapsed || stats.Text.Length != 0)
                    throw new Exception("stopped listener retained diagnostics");
                dialog.Show();
                if (panel.LocalBase != null) throw new Exception("Reopening restarted a stopped listener");
                toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (panel.LocalBase == null || local == panel.LocalBase || starts != 2)
                    throw new Exception("Manual restart");
                dialog.Close();
            }
            finally { panel.Shutdown(); }
            if (panel.LocalBase != null || panel.ActiveRows() != null || stops != 2)
                throw new Exception("Shutdown must stop the listener when settings are hidden");
        }

        private static void TestRecords(WireWindow panel, Grid root, ListBox rows)
        {
            var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local).ToUniversalTime();
            var demo = new WireRow { Key = 1, Utc = now, Transport = "WebSocket", Status = 101, Path = "/responses",
                RequestModel = "sample-model", HeaderModel = "sample-model", BodyModel = "sample-other", State = "已完成",
                Effort = "high", Tier = "default", FirstMs = 253, DurationMs = 2123, Sent = 1024, Received = 8475,
                Total = 790, Input = 600, Output = 190, Cached = 160, Reasoning = 85 };
            var second = new WireRow { Key = 2, Utc = now.AddSeconds(5), Transport = "SSE", Status = 200,
                Path = "/responses", RequestModel = "test-model", BodyModel = "test-model", State = "接收中" };
            panel.Accept(new[] { demo });
            var live = (TextBlock)root.FindName("Live");
            if (!live.Text.Contains("已记录")) throw new Exception("Completed communication status");
            rows.SelectedIndex = 0;
            panel.Accept(new[] { second, demo });
            if (!live.Text.Contains("正在转发")) throw new Exception("In-flight communication status");
            var body = (TextBlock)root.FindName("Body");
            if (rows.SelectedIndex != 1 || body.Text != "sample-other" ||
                ((TextBlock)root.FindName("Verdict")).Text != "名称不同" ||
                !((TextBlock)root.FindName("Timing")).Text.Contains("253 ms"))
                throw new Exception("Wire selection lost");
            Render(root, 1010, 710, "build/wire-test.png");
            ((Button)root.FindName("Follow")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (body.Text != "test-model" || ((TextBlock)root.FindName("Header")).Text != "未报告")
                throw new Exception("Wire follow latest");
            var filter = (CheckBox)root.FindName("OnlyChanges");
            filter.IsChecked = true;
            filter.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (body.Text != "sample-other" || rows.Items.Count != 1) throw new Exception("Wire mismatch filter");
            demo.BodyModel = new string('x', 120);
            panel.Accept(new[] { second, demo });
            foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
            {
                VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
                Render(root, 750, 505, null);
                if (rows.ActualHeight < 40 || body.ActualHeight < 45 || LayoutInformation.GetLayoutClip(body) != null)
                    throw new Exception("Wire compact layout at " + scale);
            }
        }

        private static void Render(Grid root, int width, int height, string path)
        {
            root.Measure(new Size(width, height));
            root.Arrange(new Rect(0, 0, width, height));
            root.UpdateLayout();
            if (path == null) return;
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path)) png.Save(stream);
        }
    }
}
