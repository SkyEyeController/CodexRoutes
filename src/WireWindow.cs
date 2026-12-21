using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace CodexRoutes
{
    internal sealed class WireWindow
    {
        internal Grid View { get; private set; }
        internal event Action<bool> RunningChanged;
        internal Func<bool> BeforeStop;
        internal string LocalBase { get { return proxy != null && proxy.Running ? proxy.LocalBase : null; } }
        internal int ActiveConnections { get { return proxy == null ? 0 : proxy.Active; } }
        internal string RecentLimit { get { return proxy == null ? null : proxy.Health.RecentLimit; } }
        internal bool IsOfficial { get { return official; } }
        private readonly TextBox upstream;
        private readonly ListBox rows;
        private readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private Window window;
        private WireProxy proxy;
        private WireRow[] latest = new WireRow[0], visible = new WireRow[0];
        private long? selected;
        private int copyNoticeTicks;
        private bool binding, official;
        private string manualBase = "";
        private static readonly Brush Mint = Ink("#7BE4D4"), Gold = Ink("#FFBD8E"), Pale = Ink("#BDD0E2");
        private static readonly Brush Teal = Ink("#087F75"), Amber = Ink("#AA560F"), Gray = Ink("#52677D");
        private const string IdleNotice = "转发时，认证信息和对话内容会经本机发送到指定上游。请只填可信地址，勿粘贴密钥。通信摘要仅保留在内存中。";
        private const string ActiveNotice = "关闭设置窗口后仍会监听。请勿分享临时地址。停止转发或退出主程序前，请先退出临时会话或恢复原配置。";
        private const string OfficialNotice = "已选 ChatGPT 默认地址，无需另填 API 密钥。接入后，认证信息和对话会经本机转发至 chatgpt.com。";

        private static Brush Ink(string color)
        {
            var brush = (Brush)new BrushConverter().ConvertFromInvariantString(color);
            brush.Freeze();
            return brush;
        }

        private T Get<T>(string name) where T : FrameworkElement { return (T)View.FindName(name); }
        private void Write(string name, string value) { Get<TextBlock>(name).Text = value; }
        private void Notice(string value, bool warning = false)
        {
            Write("Notice", value);
            Get<TextBlock>("Notice").Foreground = warning ? Amber : Gray;
        }

        internal WireWindow()
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("WireView.xaml"))
                View = (Grid)XamlReader.Load(stream);
            upstream = Get<TextBox>("Upstream");
            rows = Get<ListBox>("Rows");
            var cards = Get<ScrollViewer>("Cards");
            View.SizeChanged += delegate {
                // Reserve enough space for the table header and at least one row.
                cards.MaxHeight = Math.Max(120, View.ActualHeight - Get<DockPanel>("TitleBar").DesiredSize.Height - 140);
            };
            upstream.TextChanged += delegate {
                Get<TextBlock>("Placeholder").Visibility = upstream.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (proxy == null) Notice(IdleNotice);
            };
            Get<Button>("ChatGPT").Click += delegate {
                if (proxy != null) return;
                SelectProvider(!official);
                if (!official) upstream.Focus();
            };
            Get<Button>("Toggle").Click += delegate {
                if (proxy == null) Start();
                else if (ConfirmExit(window) && (BeforeStop == null || BeforeStop())) Stop();
            };
            Get<Button>("Copy").Click += delegate { Copy(); };
            Get<CheckBox>("OnlyChanges").Click += delegate { selected = null; Accept(latest); };
            Get<Button>("Follow").Click += delegate {
                selected = null;
                rows.SelectedItem = null;
                if (rows.Items.Count > 0) rows.ScrollIntoView(rows.Items[0]);
                Accept(latest);
            };
            rows.SelectionChanged += delegate {
                if (binding || rows.SelectedIndex < 0) return;
                WireRow row = visible[rows.SelectedIndex];
                selected = row.Key;
                Display(row);
                cards.ScrollToBottom();
            };
            timer.Tick += delegate {
                if (proxy == null) return;
                if (!proxy.Running)
                {
                    Stop();
                    Notice("本机监听已结束，请恢复原提供商地址或重新启动转发。", true);
                    return;
                }
                if (copyNoticeTicks > 0 && --copyNoticeTicks == 0) Notice(ActiveNotice);
                // The dashboard reads the same in-memory history independently.
                if (window != null && window.IsVisible) Accept(proxy.Snapshot());
            };
            SetRunning(false);
        }

        private void SelectProvider(bool useOfficial)
        {
            if (!official) manualBase = upstream.Text;
            official = useOfficial;
            upstream.Text = official ? WireProxy.ChatGptBase : manualBase;
            upstream.IsReadOnly = official;
            SetProviderButton(false);
            Notice(official ? OfficialNotice : IdleNotice);
        }

        private void SetProviderButton(bool running)
        {
            var preset = Get<Button>("ChatGPT");
            preset.Content = official ? "改用自定义地址" : "ChatGPT 官方账号";
            preset.IsEnabled = !running;
            preset.ToolTip = running ? "停止转发后可更换上游" :
                official ? "恢复手动填写的地址" : "填入 Codex 的 ChatGPT 默认地址，不登录账号";
        }

        // Only the application's startup path uses this. Opening settings must
        // never restart a listener that the user stopped or change its upstream.
        internal void StartOfficial()
        {
            if (proxy != null) return;
            SelectProvider(true);
            Start();
        }

        internal WireRow[] ActiveRows()
        {
            return proxy != null && proxy.Running ? proxy.Snapshot() : null;
        }

        internal void Show(Window owner)
        {
            Window settings = SettingsWindow(owner);
            if (proxy != null) Accept(proxy.Snapshot());
            if (!settings.IsVisible) settings.Show();
            if (settings.WindowState == WindowState.Minimized) settings.WindowState = WindowState.Normal;
            settings.Activate();
        }

        internal Window SettingsWindow(Window owner)
        {
            if (window != null) return window;
            Rect bounds = SystemParameters.WorkArea;
            window = new Window {
                Content = View, Title = "接入设置 · Codex 路由监视器", Icon = Desktop.AppIcon, Owner = owner,
                Width = Math.Min(1050, bounds.Width), Height = Math.Min(770, bounds.Height),
                MinWidth = Math.Min(785, bounds.Width), MinHeight = Math.Min(570, bounds.Height),
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
            };
            window.Closing += HideOnClose;
            window.Closed += delegate { window = null; };
            return window;
        }

        private void HideOnClose(object sender, CancelEventArgs args)
        {
            args.Cancel = true;
            window.Hide();
        }

        internal bool ConfirmExit(Window owner)
        {
            return ActiveConnections == 0 || MessageBox.Show(owner,
                "仍有连接。停止转发会中断任务、清空通信记录并使临时地址失效。请先退出使用此地址的 Codex 会话。仍要停止吗？",
                "停止本机转发", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        internal void Shutdown()
        {
            Stop();
            if (window == null) return;
            window.Closing -= HideOnClose;
            window.Close();
        }

        private void Start()
        {
            WireProxy next = null;
            try
            {
                next = new WireProxy(upstream.Text.Trim());
                next.Start();
                proxy = next;
            }
            catch (ArgumentException)
            {
                if (next != null) next.Dispose();
                Notice("请填写可信的 HTTPS 基础地址，不含账号、密钥、查询参数、片段或末尾的 /responses。", true);
                upstream.Focus();
                return;
            }
            catch (Exception)
            {
                if (next != null) next.Dispose();
                Notice("无法启动本机转发。请检查地址及本机监听权限。", true);
                return;
            }
            SetRunning(true);
            timer.Start();
        }

        private void Stop()
        {
            timer.Stop();
            if (proxy == null) return;
            proxy.Dispose();
            proxy = null;
            SetRunning(false);
        }

        private void SetRunning(bool active)
        {
            upstream.IsReadOnly = active || official;
            SetProviderButton(active);
            Get<Button>("Toggle").Content = active ? "停止转发" : "启动转发";
            Get<Button>("Toggle").Background = active ? Amber : Teal;
            Get<DockPanel>("LocalPanel").Visibility = Get<TextBlock>("LocalLabel").Visibility =
                active ? Visibility.Visible : Visibility.Collapsed;
            Get<System.Windows.Shapes.Ellipse>("Dot").Fill = Get<TextBlock>("Live").Foreground = active ? Teal : Gray;
            // The random part of this URL authorizes this session. Keep it off screen.
            Write("Local", active ? new Uri(proxy.LocalBase).GetLeftPart(UriPartial.Authority) + "/••••••••" : "");
            copyNoticeTicks = 0;
            Notice(active ? ActiveNotice : official ? OfficialNotice : IdleNotice);
            selected = null;
            Get<CheckBox>("OnlyChanges").IsChecked = false;
            Accept(new WireRow[0]);
            if (RunningChanged != null) RunningChanged(active);
        }

        private void Copy()
        {
            if (proxy == null || !proxy.Running) return;
            copyNoticeTicks = 5;
            try
            {
                Clipboard.SetText(proxy.LocalBase);
                Notice("已复制临时 base_url。停止前请退出临时会话或恢复原配置。原来没有这一项时，删除临时新增的那一行。");
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Notice("剪贴板暂不可用，请重试。屏幕上的地址已隐藏部分内容。", true);
            }
        }

        private static string ShowValue(string value) { return String.IsNullOrEmpty(value) ? "—" : value; }
        private static string Duration(long? ms)
        {
            return !ms.HasValue ? "—" : ms.Value < 1000 ? ms.Value + " ms" :
                (ms.Value / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " s";
        }
        private static string Count(long? n)
        {
            return n.HasValue ? n.Value.ToString("N0", CultureInfo.InvariantCulture) : "—";
        }

        internal void Accept(WireRow[] snapshot)
        {
            latest = snapshot;
            int inFlight = snapshot.Count(x => !x.DurationMs.HasValue);
            string status = proxy == null ? "未启动" : snapshot.Length == 0 ? "监听就绪   ·   等待接入" :
                inFlight > 0 ? "正在转发   ·   " + inFlight + " 条进行中" : "监听就绪   ·   已记录 " + snapshot.Length + " 条";
            Write("Live", proxy == null ? status : status + "   ·   " + proxy.Capacity);
            var stats = Get<TextBlock>("RelayStats");
            stats.Visibility = proxy == null ? Visibility.Collapsed : Visibility.Visible;
            stats.Text = proxy == null ? "" : proxy.Health.Summary;
            stats.Foreground = RecentLimit == null ? Gray : Amber;
            bool changes = Get<CheckBox>("OnlyChanges").IsChecked == true;
            int different = latest.Count(x => x.Different);
            visible = changes ? latest.Where(x => x.Different).ToArray() : latest;
            Write("Counts", latest.Length + " 条   ·   名称不同 " + different + " 条");
            Write("Empty", proxy == null ? "启动转发并接入 Codex 后，这里会显示通信摘要。" :
                changes ? "尚未发现模型名称不同的记录。" : "等待 Codex 向本次临时地址发送请求…");
            Get<TextBlock>("Empty").Visibility = visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var items = visible.Select(x => new {
                x.Key, Time = x.Utc.ToLocalTime().ToString("HH:mm:ss"), Protocol = x.Transport,
                Request = ShowValue(x.RequestModel), Header = ShowValue(x.HeaderModel), Body = ShowValue(x.BodyModel),
                First = Duration(x.FirstMs), State = x.Different ? "名称不同" : x.State, Color = x.Different ? Amber : Gray
            }).ToArray();
            int index = Array.FindIndex(visible, x => x.Key == selected);
            if (index < 0) selected = null;
            // Rebinding on every in-flight byte count would reset scroll and keyboard focus.
            if (!rows.Items.Cast<object>().SequenceEqual(items))
            {
                binding = true;
                try
                {
                    rows.ItemsSource = items;
                    rows.SelectedIndex = index;
                    if (index >= 0) rows.ScrollIntoView(items[index]);
                }
                finally { binding = false; }
            }
            else if (index < 0) rows.SelectedItem = null;
            Display(index < 0 ? visible.FirstOrDefault() : visible[index]);
        }

        private void Display(WireRow row)
        {
            Get<StackPanel>("Guide").Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
            Get<StackPanel>("Details").Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
            if (row == null)
            {
                foreach (string field in new[] { "Identity", "Requested", "Header", "Body", "Timing", "Usage", "Reason" })
                    Write(field, "");
                return;
            }
            Get<Button>("Follow").Visibility = selected.HasValue ? Visibility.Visible : Visibility.Collapsed;
            var verdict = Get<TextBlock>("Verdict");
            bool compared = row.RequestModel != null && (row.HeaderModel != null || row.BodyModel != null);
            verdict.Text = row.Different ? "名称不同" : compared ? "名称一致" : "证据不足";
            verdict.Foreground = row.Different ? Gold : compared ? Mint : Pale;
            Write("Identity", (selected.HasValue ? "选中调用   " : "最新调用   ") + row.Utc.ToLocalTime().ToString("HH:mm:ss.fff") +
                "   ·   " + row.Transport + (row.Status > 0 ? " " + row.Status : "") + "   " + row.Path + "   ·   " + row.State);
            Write("Requested", ShowValue(row.RequestModel));
            Write("Header", row.HeaderModel ?? "未报告");
            Write("Body", row.BodyModel ?? "未报告");
            Write("Timing", "首响应 " + Duration(row.FirstMs) + "    总耗时 " + Duration(row.DurationMs) +
                "    发送 " + Count(row.Sent) + " B    接收 " + Count(row.Received) + " B    推理强度 " + ShowValue(row.Effort) +
                "    服务等级 " + ShowValue(row.Tier));
            Write("Usage", "输入 " + Count(row.Input) + "    缓存 " + Count(row.Cached) + "    输出 " + Count(row.Output) +
                "    推理 " + Count(row.Reasoning) + "    合计 " + Count(row.Total) + " tokens    响应 " +
                ShowValue(row.ResponseShort) + "    流 " + ShowValue(row.StreamShort));
            Write("Reason", String.IsNullOrEmpty(row.Note) ? "这里只比较接口声明的模型名称，无法确认服务商内部路由。" : row.Note);
        }
    }
}
