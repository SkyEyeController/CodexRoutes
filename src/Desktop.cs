using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodexRoutes
{
    internal static class Desktop
    {
        internal static readonly ImageSource AppIcon = LoadIcon();

        private static ImageSource LoadIcon()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("RouteIcon.xaml"))
            {
                var icon = (DrawingImage)XamlReader.Load(stream);
                icon.Freeze();
                return icon;
            }
        }

        [STAThread]
        public static void Main()
        {
            var app = new Application();
            var panel = new Dashboard();
            var area = SystemParameters.WorkArea;
            var shell = new Window {
                Content = panel.View, Title = "Codex 路由监视器", Icon = AppIcon,
                Width = Math.Min(1160, area.Width), Height = Math.Min(800, area.Height),
                MinWidth = Math.Min(900, area.Width), MinHeight = Math.Min(562, area.Height),
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };
            shell.Loaded += delegate { panel.Start(!Environment.GetCommandLineArgs().Contains("--logs-only")); };
            shell.Closing += (s, e) => { if (!e.Cancel && !panel.CanExit(shell)) e.Cancel = true; };
            try { app.Run(shell); }
            finally { panel.Shutdown(); }
        }
    }

    internal sealed partial class Dashboard
    {
        public readonly Grid View;
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly Monitor monitor;
        private readonly ListBox rows;
        private readonly TextBox search;
        private readonly WireWindow wire = new WireWindow();
        private Snapshot last;
        private Call displayed;
        private string selected;
        private bool loading, binding, paused, forgetWire;
        private static readonly Brush Teal = BrushOf("#087F75");
        private static readonly Brush Idle = BrushOf("#52677D");
        private static readonly Brush Amber = BrushOf("#B36A16");
        private static readonly Brush Mint = BrushOf("#7BE4D4");
        private static readonly Brush Pale = BrushOf("#C3D0DF");
        private static readonly Brush Gold = BrushOf("#FFBD8E");

        private static Brush BrushOf(string color)
        {
            var brush = (Brush)new BrushConverter().ConvertFromInvariantString(color);
            brush.Freeze();
            return brush;
        }

        public Dashboard() : this(Monitor.DefaultHome, DataFiles.DefaultDirectory, true) { }
        internal Dashboard(string home, string data, bool useLocalPreference = false)
        {
            monitor = new Monitor(home, data);
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("View.xaml"))
                View = (Grid)XamlReader.Load(stream);
            Element<Image>("RouteMark").Source = Desktop.AppIcon;
            rows = Element<ListBox>("Rows");
            search = Element<TextBox>("Search");
            var overview = Element<ScrollViewer>("Overview");
            // Keep the table header and at least one full call visible. A long
            // model name can then expand without pushing the table off screen.
            View.SizeChanged += delegate {
                const double tableMinimum = 96;
                double fixedRows = View.RowDefinitions.Cast<RowDefinition>()
                    .Where(row => row.Height.IsAbsolute).Sum(row => row.Height.Value);
                overview.MaxHeight = Math.Max(120, View.ActualHeight - fixedRows - tableMinimum);
            };

            Element<Button>("Pause").Click += delegate {
                paused = !paused;
                Element<Button>("Pause").Content = paused ? "继续刷新" : "暂停刷新";
                SetLive();
                if (!paused) { RefreshRows(); Tick(); }
            };
            Element<Button>("Pin").Click += delegate {
                var window = Window.GetWindow(View);
                if (window == null) return;
                window.Topmost = !window.Topmost;
                Element<Button>("Pin").Content = window.Topmost ? "取消置顶" : "窗口置顶";
            };
            Element<Button>("Follow").Click += delegate { selected = null; RefreshRows(); };
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            SetupAccess(home, !useLocalPreference || data == null ? data :
                String.IsNullOrEmpty(local) ? null : System.IO.Path.Combine(local, "CodexRoutes"));
            Element<Button>("Bench").Click += delegate {
                var c = displayed;
                if (c == null || c.Role == "自动审核")
                    c = last == null ? null : last.Items.FirstOrDefault(x => x.Role == "主会话");
                new BenchmarkWindow(c == null ? "" : c.RequestModel ?? c.UsageModel,
                    c == null ? "" : c.Effort, DataFiles.DefaultDirectory).Show(Window.GetWindow(View));
            };
            Element<Button>("Trends").Click += delegate {
                if (displayed != null) TrendWindow.Show(Window.GetWindow(View), displayed);
            };
            foreach (string name in new[] { "Jobs", "Review", "All", "Packets", "Changes", "Alerts" })
                Element<RadioButton>(name).Checked += delegate { selected = null; RefreshRows(); };
            search.TextChanged += delegate {
                Element<TextBlock>("Hint").Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                selected = null;
                RefreshRows();
            };
            rows.SelectionChanged += delegate {
                if (binding) return;
                var item = rows.SelectedItem as Call;
                if (item == null) return;
                selected = item.Key;
                Display(item);
            };
            View.PreviewKeyDown += (sender, e) => {
                if (e.Key == System.Windows.Input.Key.Escape)
                {
                    selected = null;
                    search.Clear();
                    RefreshRows();
                }
                if (e.Key == System.Windows.Input.Key.F &&
                    System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
                {
                    search.Focus(); search.SelectAll(); e.Handled = true;
                }
            };
            timer.Tick += delegate { Tick(); };
        }

        private T Element<T>(string name) where T : FrameworkElement { return (T)View.FindName(name); }
        private void Write(string name, string value, string tip = null)
        {
            TextBlock block = Element<TextBlock>(name);
            block.Text = String.IsNullOrEmpty(value) ? "—" : value;
            block.ToolTip = tip ?? block.Text;
        }
        private static string Show(string value) { return String.IsNullOrEmpty(value) ? "—" : value; }

        public void Start(bool automatic)
        {
            StartAccess(automatic);
            timer.Start();
            Tick();
        }

        internal WireRow[] ActiveWireRows()
        {
            return wire.ActiveRows();
        }

        private void ClearWire()
        {
            // Drop both the visible snapshot and the match index, including
            // when the main dashboard is paused. Never race a background poll.
            forgetWire = false;
            monitor.ForgetWire();
            if (last != null)
            {
                last.Items.RemoveAll(c => c.WireOnly);
                foreach (var c in last.Items) c.Wire = null;
                RefreshRows();
            }
        }

        private async void Tick()
        {
            if (loading) return;
            var wireRows = ActiveWireRows();
            UpdateConnection(wireRows);
            if (paused) return;
            loading = true;
            try
            {
                var snapshot = await Task.Run(() => monitor.Poll(wireRows));
                if (!paused) Accept(snapshot);
                else last = snapshot;
            }
            catch (Exception)
            {
                // Keep the UI alive if a file is rotated or a future schema is incompatible.
                Write("Health", "本轮读取失败，将自动重试");
                Mark("读取异常", Amber);
            }
            finally { loading = false; if (forgetWire) ClearWire(); }
        }

        internal void Accept(Snapshot snapshot)
        {
            bool update = last == null || snapshot.Updated;
            last = snapshot;
            Write("Health", snapshot.Status + "   ·   " + DateTime.Now.ToString("HH:mm:ss"));
            SetLive();
            if (update) RefreshRows();
        }

        private void Mark(string text, Brush color)
        {
            Write("Live", text);
            Element<TextBlock>("Live").Foreground = color;
            Element<System.Windows.Shapes.Ellipse>("Dot").Fill = color;
        }
        private void SetLive()
        {
            if (paused) Mark("已暂停", Amber);
            else if (last == null) Mark("读取中", Teal);
            else if (!last.DbOnline) Mark("请求库离线", Amber);
            else Mark("实时监测", Teal);
        }
        private bool Checked(string name) { return Element<RadioButton>(name).IsChecked == true; }

        private void RefreshRows()
        {
            if (last == null) return;
            string filter = search.Text.Trim();
            bool all = Checked("All"), review = Checked("Review"), different = Checked("Changes");
            bool alerts = Checked("Alerts"), packets = Checked("Packets");
            int flagged = last.Items.Count(c => c.Anomaly);
            var alertTab = Element<RadioButton>("Alerts");
            alertTab.Content = flagged == 0 ? "表现异常" : "表现异常  " + flagged;
            if (flagged > 0) alertTab.Foreground = Amber;
            else alertTab.ClearValue(Control.ForegroundProperty);
            int differences = last.Items.Count(c => c.Different);
            var tab = Element<RadioButton>("Changes");
            tab.Content = differences == 0 ? "模型不同" : "模型不同  " + differences;
            if (differences > 0) tab.Foreground = Amber;
            else tab.ClearValue(Control.ForegroundProperty);
            var list = last.Items.Where(c => (all || (packets ? c.Wire != null : alerts ? c.Anomaly : different ? c.Different : (c.Role == "自动审核") == review))
                && c.Matches(filter)).ToList();
            binding = true;
            try
            {
                Call current = selected == null ? null : list.Find(c => c.Key == selected);
                if (selected != null && current == null && displayed != null && displayed.Wire != null)
                {
                    current = list.Find(c => c.Wire != null && c.Wire.Key == displayed.Wire.Key);
                    if (current != null) selected = current.Key;
                }
                if (current == null) selected = null;
                rows.ItemsSource = list;
                rows.SelectedItem = current;
                if (current != null || list.Count != 0) rows.ScrollIntoView(current ?? list[0]);
                Display(current ?? list.FirstOrDefault());
            }
            finally { binding = false; }
            Write("Count", list.Count.ToString());
            Element<TextBlock>("Empty").Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Write("Empty", filter != "" ? "没有匹配的记录，按 Esc 清空搜索" : packets
                ? (wire.LocalBase == null ? "当前仅看日志，可在接入设置中启动监听。" :
                    link.Attached ? "请完全退出并重启 Codex，然后发送一条新任务。" :
                    wire.IsOfficial ? "还未收到转发请求。可使用上方的桌面接入或启动 CLI。" :
                    "还未收到转发请求。请在接入设置中查看临时地址。") : alerts
                ? "尚未检测到表现异常。每项至少需要 12 条可比历史记录。" : different
                ? "未发现服务端报告与请求模型不同的记录" : "等待新记录，启动 Codex 任务后会自动更新");
        }

        private void Display(Call c)
        {
            if (displayed != null && (c == null || displayed.Key != c.Key))
                Element<ScrollViewer>("Overview").ScrollToTop();
            displayed = c;
            Write("FocusTitle", selected == null ? "最新调用" : "选中调用");
            Element<Button>("Follow").Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
            bool any = c != null;
            WireRow packet = any ? c.Wire : null;
            ShowPacket(packet, any && c.WireOnly, any);
            Usage u = any ? c.Use : null;
            var req = any ? c.Req : null;
            Write("Details", !any ? "等待调用" : c.Utc.ToLocalTime().ToString("MM-dd  HH:mm:ss.fff") +
                (c.WireOnly ? "     ·     " + packet.State + "     ·     响应  " + packet.ResponseShort :
                "     ·     " + c.Role + "  " + c.ShortId + "     ·     轮次  " + Call.Short(c.Turn)) +
                (String.IsNullOrEmpty(c.Effort) ? "" : "     ·     推理强度  " + c.Effort));
            Write("Request", any ? c.RequestModel : null);
            Write("UsageValue", "用量记录模型   " + Show(any ? c.UsageModel : null));
            Write("Server", !any ? "—" : c.ServerModel ?? "未报告");
            Element<TextBlock>("Server").Foreground = !any || c.ServerModel == null ? Pale : c.Different ? Gold : Mint;
            Write("Evidence", !any ? "等待调用" : c.Evidence ?? (packet == null ? "本次日志未提供服务端模型名" : "尚未收到模型名称"));
            Write("Endpoint", any ? c.Endpoint : null, req == null ? null : req.Address ?? req.Path);
            string provider = u != null && !String.IsNullOrEmpty(u.Provider) ? "   ·   提供商 " + u.Provider : "";
            string http = any && c.HttpStatus.HasValue ? " " + c.HttpStatus.Value : "";
            Write("Transport", Show(packet != null ? packet.Transport : any ? c.Protocol : null) + http + provider, req == null ? null : req.Address);
            Write("Total", !any || c.Tokens == "—" ? " " : c.Tokens + " tokens",
                u == null ? null : "输入 " + u.Input + "（其中缓存 " + u.Cached + "）   ·   输出 " + u.Output);
            Write("Note", any ? c.Note : "日志与实际转发请求会在这里合并显示，未报告的字段保留为空。");
            Element<TextBlock>("Note").Foreground = any && (c.Different || c.UsageDiff) ? Gold : Pale;
            var p = any ? c.Perf : new Performance();
            Element<Button>("Trends").IsEnabled = any && !c.WireOnly;
            Write("Verdict", any ? p.Summary : "等待样本");
            Element<TextBlock>("Verdict").Foreground = p.Flagged || p.Turn.SharedAlert != null ? Amber : Teal;
            Fill("Turn", p.Turn, "Codex 在任务完成后写入的整轮首个 token 耗时。同一轮只计一次。", "暂无整轮记录");
            Fill("First", p.First, "从请求日志到首个输出项。首项可能是推理、消息或工具调用。" +
                (p.Kind == null ? "" : "\n本次首项  " + p.Kind), "未记录首项");
            Fill("Speed", p.Speed, (any && c.WireOnly ? "本次响应的输出 token 数除以转发耗时。" : "输出 token 数除以从请求日志到用量记录的时间，包含等待与推理。") +
                (p.Seconds.HasValue ? "\n本次用时  " + p.Seconds.Value.ToString("0.00") + " 秒" : ""), "待匹配用量");
            Fill("Reason", p.Reason, "推理 token 数占输出 token 数的百分比。单次为零不触发告警。" +
                (u != null && u.Reasoning.HasValue ? "\n本次推理 / 输出  " + u.Reasoning + " / " + u.Output : ""), "未记录推理用量");
        }

        private void Fill(string key, Metric metric, string description, string missing)
        {
            Write(key + "Value", metric.Text, description);
            Write(key + "Ref", metric.Value.HasValue ? metric.ReferenceText : missing, description + "\n" + metric.ReferenceText);
            Element<TextBlock>(key + "Value").Foreground = metric.Alert == null && metric.SharedAlert == null ? BrushOf("#1A293E") : Amber;
            Element<StackPanel>(key + "Box").ToolTip = description;
        }
    }
}
