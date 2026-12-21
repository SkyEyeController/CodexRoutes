using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CodexRoutes
{
    internal static class TrendWindow
    {
        private static readonly Brush Ink = Color("#17293E"), Muted = Color("#596F84"),
            Teal = Color("#087F75"), Orange = Color("#B24B12"), Rule = Color("#DBE5EB");
        private static Brush Color(string s) { return (Brush)new BrushConverter().ConvertFromInvariantString(s); }
        private static TextBlock Label(string text, int size, Brush color, bool bold = false)
        {
            return new TextBlock { Text = text, Foreground = color, FontSize = size,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 2),
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        }

        public static void Show(Window owner, Call c)
        {
            var area = SystemParameters.WorkArea;
            var window = new Window {
                Title = "历史表现对比 · Codex 路由监视器", Owner = owner, Icon = Desktop.AppIcon,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Width = Math.Min(900, area.Width), Height = Math.Min(690, area.Height),
                MinWidth = Math.Min(720, area.Width), MinHeight = Math.Min(420, area.Height),
                Content = Build(c)
            };
            window.Show();
        }

        internal static FrameworkElement Build(Call c)
        {
            var view = new StackPanel { Margin = new Thickness(22, 16, 22, 16) };
            System.Windows.Documents.TextElement.SetFontFamily(view, new FontFamily("Segoe UI, Microsoft YaHei UI"));
            view.Children.Add(Label((c.RequestModel ?? c.UsageModel ?? "未记录模型") + "   ·   " +
                c.Utc.ToLocalTime().ToString("MM-dd  HH:mm:ss") + "   ·   " + c.Role, 18, Ink, true));
            view.Children.Add(Label(c.Perf.Summary + "    /    " + (c.Effort ?? "未知强度") + "    /    " +
                (c.Protocol ?? "未知协议") + "    /    " + c.ShortId, 14, c.Anomaly ? Orange : Teal, true));
            var u = c.Use;
            string counts = u == null ? "尚无用量记录" :
                String.Format("输入 {0:N0}    缓存 {1:N0}    输出 {2:N0}    推理 {3}", u.Input, u.Cached, u.Output,
                    u.Reasoning.HasValue ? u.Reasoning.Value.ToString("N0") : "—");
            view.Children.Add(Label(counts + (c.Perf.Seconds.HasValue ? "    用时 " + c.Perf.Seconds.Value.ToString("0.00") + " 秒" : "") +
                (c.Perf.Kind == null ? "" : "    首项 " + c.Perf.Kind), 12, Muted));
            foreach (var metric in c.Perf.Metrics) view.Children.Add(Card(metric));
            view.Children.Add(Label("从左到右为由旧到新的可比样本，末点为本次，虚线为历史中位数。悬停可查看数值。", 12, Muted));
            view.Children.Add(Label("同类样本至少 12 条后比较。首 token 按整轮计，首项可能是推理或工具调用。速度包含等待时间。", 12, Muted));
            view.Children.Add(Label("推理占比连续 3 次偏离才提示。样本足够时，参考线会排除最近 3 次。", 12, Muted));
            view.Children.Add(Label("网络、缓存和任务难度都可能影响这些数值。表现异常无法证明服务端切换了模型。", 12, Ink, true));
            return new ScrollViewer { Content = view, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Color("#F4F6F9"), HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }

        private static Border Card(Metric m)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(Label(m.Name, 12, Muted));
            left.Children.Add(Label(m.Text, 19, m.Alert != null ? Orange : Ink, true));
            left.Children.Add(Label(m.ReferenceText, 12, Muted));
            grid.Children.Add(left);
            var canvas = new Canvas { Height = 63, Margin = new Thickness(5, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(canvas, 1);
            grid.Children.Add(canvas);
            canvas.SizeChanged += delegate { Draw(canvas, m); };
            var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            string status = m.Alert ?? m.SharedAlert ?? (!m.Value.HasValue ? "暂无本次数据" : !m.Ready ? "样本不足" : "未触发提示");
            right.Children.Add(Label(status, 13, m.Alert == null && m.SharedAlert == null ? Muted : Orange, true));
            if (m.Ready && m.Value.HasValue)
            {
                double delta = m.Value.Value - m.Median.Value;
                string difference = m.Unit == "%" ? delta.ToString("+0.0;-0.0;0.0") + " 个百分点" :
                    (delta / m.Median.Value * 100).ToString("+0.0;-0.0;0.0") + "%";
                right.Children.Add(Label("较中位数 " + difference, 12, Muted));
            }
            Grid.SetColumn(right, 2);
            grid.Children.Add(right);
            return new Border { Background = Brushes.White, CornerRadius = new CornerRadius(9),
                BorderBrush = Rule, BorderThickness = new Thickness(1), Padding = new Thickness(15, 8, 10, 8),
                Margin = new Thickness(0, 7, 0, 2), Child = grid };
        }

        private static void Draw(Canvas canvas, Metric m)
        {
            canvas.Children.Clear();
            if (!m.Value.HasValue || m.Reference.Length == 0)
            {
                var empty = Label("暂无可比较的历史数据", 12, Muted);
                Canvas.SetTop(empty, 19);
                canvas.Children.Add(empty);
                return;
            }
            var y = m.Reference.Reverse().Concat(m.Recent.Reverse()).Concat(new[] { m.Value.Value }).ToArray();
            double w = Math.Max(1, canvas.ActualWidth - 14);
            double max = m.Unit == "%" ? 100 : Math.Max(0.001, y.Max());
            Func<double,double> top = n => 56 - 49 * n / max;
            var line = new Polyline { Stroke = Color("#57A99F"), StrokeThickness = 1.6 };
            canvas.Children.Add(line);
            if (m.Ready)
            {
                double mid = top(m.Median.Value);
                canvas.Children.Add(new Line { X1 = 7, X2 = 7+w, Y1 = mid, Y2 = mid, Stroke = Muted,
                    StrokeDashArray = new DoubleCollection { 4, 4 }, Opacity = .65 });
            }
            for (int i = 0; i < y.Length; ++i)
            {
                bool last = i == y.Length-1;
                double x = 7 + w * i / (y.Length-1), height = top(y[i]);
                line.Points.Add(new Point(x, height));
                double r = last ? 5 : 2.4;
                var dot = new Ellipse { Width = 2*r, Height = 2*r,
                    Fill = i >= m.Reference.Length && (m.Alert != null || m.SharedAlert != null) ? Orange : Teal,
                    ToolTip = (last ? "本次  " : "历史样本  ") + m.Format(y[i]) };
                Canvas.SetTop(dot, height - r);
                Canvas.SetLeft(dot, x - r);
                canvas.Children.Add(dot);
            }
        }
    }
}
