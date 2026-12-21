using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace CodexRoutes
{
    // Consent applies only to this Windows user, Codex home and fixed upstream.
    // Keep it out of portable application folders and configurable report paths.
    internal sealed class DesktopPreference
    {
        private const string Choice = "v1 custom https://chatgpt.com/backend-api/codex";
        private readonly string file;
        internal DesktopPreference(string home, string directory)
        {
            if (String.IsNullOrWhiteSpace(directory) || String.IsNullOrWhiteSpace(home)) return;
            try
            {
                string key = Path.GetFullPath(home).TrimEnd('\\', '/').ToUpperInvariant();
                using (var sha = SHA256.Create())
                    file = Path.Combine(directory, "auto-chatgpt-" +
                        BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "") + ".txt");
            }
            catch (Exception) { file = null; }
        }
        internal bool Available { get { return file != null; } }
        internal bool Enabled
        {
            get
            {
                try
                {
                    return Available && new FileInfo(file).Length == Choice.Length &&
                        File.ReadAllText(file) == Choice && Choice == "v1 custom " + WireProxy.ChatGptBase;
                }
                catch (Exception) { return false; }
            }
        }
        internal bool Set(bool enabled)
        {
            if (!Available) return !enabled;
            try
            {
                if (enabled == Enabled) return true;
                if (!enabled) File.Delete(file);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        byte[] bytes = Encoding.ASCII.GetBytes(Choice);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
                return Enabled == enabled;
            }
            catch (Exception) { return false; }
        }
    }

    internal sealed partial class Dashboard
    {
        private DesktopLink link;
        private DesktopPreference preference;
        private bool stale, autoFailed, shuttingDown, remembered;
        private bool OfficialReady { get { return wire.IsOfficial && wire.LocalBase != null; } }
        private static bool HasOverride
        {
            get
            {
                foreach (string key in new[] { "OPENAI_BASE_URL", "CODEX_OPENAI_BASE_URL", "CHATGPT_BASE_URL" })
                    if (!String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key))) return true;
                return false;
            }
        }

        private void SetupAccess(string home, string preferences)
        {
            link = new DesktopLink(home);
            preference = new DesktopPreference(home, preferences);
            Element<Button>("Wire").Click += delegate { wire.Show(Window.GetWindow(View)); };
            Element<Button>("LinkDesktop").Click += delegate { DesktopClick(Window.GetWindow(View)); };
            Element<Button>("LaunchCli").Click += delegate { Launch(Window.GetWindow(View)); };
            wire.BeforeStop = delegate { return RestoreDesktop(Window.GetWindow(View)); };
            wire.RunningChanged += active => {
                if (shuttingDown) return;
                if (!active)
                {
                    if (link.Attached) RestoreDesktop(Window.GetWindow(View));
                    forgetWire = true;
                    if (!loading) ClearWire();
                }
                UpdateConnection(ActiveWireRows());
                if (last != null && Checked("Packets") && !loading) RefreshRows();
            };
            UpdateConnection(null);
        }

        internal void StartAccess(bool automatic)
        {
            if (automatic)
            {
                stale = link.HasStaleEntry;
                wire.StartOfficial();
                remembered = preference.Enabled;
                if (!stale && OfficialReady && !link.Attached && remembered)
                    autoFailed = HasOverride || !link.Attach(wire.LocalBase);
            }
            UpdateConnection(ActiveWireRows());
        }

        internal void UpdateConnection(WireRow[] records)
        {
            bool received = records != null && records.Length > 0;
            string state = records == null ? "仅日志 · 本机转发已停止" :
                received ? "已收到通信 " + records.Length + " 条" :
                link.Attached ? "桌面已配置 · 等待通信，请重新启动 Codex" :
                "通信就绪 · 尚未收到转发请求，当前仅有日志";
            if (link.Attached && received) state += "  ·  桌面已配置";
            if (link.Attached && remembered) state += "  ·  已记住";
            string limit = wire.RecentLimit;
            if (stale) state = "检测到失效的临时地址，请先恢复配置";
            else if (autoFailed) state = "自动接入失败，请检查桌面接入设置";
            else if (link.Attached && !OfficialReady) state = "转发已中断，请先断开桌面接入";
            else if (limit != null) state = "最近出现 " + limit + " · 详见接入设置";
            Write("Connection", state);
            Element<TextBlock>("Connection").Foreground =
                stale || autoFailed || limit != null || (link.Attached && !OfficialReady) ? Amber : received ? Teal : Idle;
            var desktop = Element<Button>("LinkDesktop");
            desktop.Content = stale ? "恢复配置" : link.Attached ? "断开桌面" : "桌面接入";
            desktop.IsEnabled = stale || link.Attached || OfficialReady || autoFailed;
            desktop.ToolTip = stale ? "移除上次异常退出遗留的临时地址" : link.Attached ?
                "恢复原配置并取消以后自动接入，已连接的会话需重启" : "为使用 ChatGPT 登录的 custom 提供商临时配置本机转发";
            Element<Button>("LaunchCli").IsEnabled = !stale && OfficialReady;
        }

        private static string Elapsed(long? ms)
        {
            return !ms.HasValue ? "—" : ms.Value < 1000 ? ms.Value + " ms" : (ms.Value / 1000.0).ToString("0.00") + " s";
        }
        private static string Bytes(long bytes)
        {
            return bytes < 1024 ? bytes + " B" : (bytes / 1024.0).ToString("0.0") + " KiB";
        }
        private void ShowPacket(WireRow packet, bool only, bool any)
        {
            Write("Source", !any ? "等待数据" : packet == null ? "仅日志" : only ? "通信" : "通信 + 日志");
            Element<TextBlock>("Source").Foreground = packet == null ? Pale : Mint;
            Element<Border>("Packet").Visibility = packet == null ? Visibility.Collapsed : Visibility.Visible;
            Write("SentModel", packet == null ? null : "请求体   " + Show(packet.RequestModel));
            Write("HeadModel", packet == null ? null : "响应头   " + Show(packet.HeaderModel));
            Write("BodyModel", packet == null ? null : "响应体   " + Show(packet.BodyModel));
            Write("WireStats", packet == null ? null : Show(packet.State) + "    ·    首响应 " +
                Elapsed(packet.FirstMs) + "    ·    用时 " + Elapsed(packet.DurationMs) +
                "    ·    发送 " + Bytes(packet.Sent) + "    ·    接收 " + Bytes(packet.Received) +
                (String.IsNullOrEmpty(packet.Tier) ? "" : "    ·    服务层级 " + packet.Tier));
        }

        private static bool Confirm(Window owner, string message)
        {
            return MessageBox.Show(owner, message, "Codex 路由监视器", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
        private static void Alert(Window owner, string message)
        {
            MessageBox.Show(owner, message, "Codex 路由监视器", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        private bool AskDesktop(Window owner, out bool remember)
        {
            var body = new StackPanel { Margin = new Thickness(24) };
            var dialog = new Window { Owner = owner, Icon = Desktop.AppIcon, Title = "桌面接入",
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 470,
                ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.Height, Content = body,
                FontFamily = Element<Button>("LinkDesktop").FontFamily, FontSize = 14 };
            body.Children.Add(new TextBlock { Text = "通过本机分析 Codex 通信", FontSize = 20, FontWeight = FontWeights.SemiBold });
            body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,14,0,14),
                Text = "仅适用于用 ChatGPT 账号直连官方服务的用户。程序会临时在 config.toml 的 [model_providers.custom] 中加入本机 base_url。所有使用此配置的会话都会经本机转发认证信息和对话到 chatgpt.com。\n\n" +
                    "接入后请完全退出并重启 Codex。结束时先退出 Codex，再退出监视器以恢复配置。异常退出后请先用“恢复配置”清理临时地址。" });
            var check = new CheckBox { Content = preference.Available ? "以后启动时自动接入此提供商" : "已禁用本地保存，仅本次接入",
                IsEnabled = preference.Available, IsChecked = preference.Enabled };
            body.Children.Add(check);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0,22,0,0) };
            var yes = new Button { Content = "确认接入", Padding = new Thickness(14,6,14,6) };
            yes.Click += delegate { dialog.DialogResult = true; };
            buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Padding = new Thickness(14,6,14,6),
                Margin = new Thickness(0,0,10,0) });
            buttons.Children.Add(yes);
            body.Children.Add(buttons);
            bool ok = dialog.ShowDialog() == true;
            remember = check.IsChecked == true;
            return ok;
        }

        private void DesktopClick(Window owner)
        {
            if (stale || (!link.Attached && link.HasStaleEntry))
            {
                if (!Confirm(owner, "上次的临时端口已失效。只删除 CodexRoutes 标记的那一行并恢复原配置吗？")) return;
                if (!link.RemoveStaleEntry()) Alert(owner, "配置或端口已变化，未执行清理。请检查 config.toml。");
                else Alert(owner, "已移除临时地址。可重新接入，然后重启 Codex。");
                stale = link.HasStaleEntry;
            }
            else if (link.Attached)
            {
                if (!Confirm(owner, "恢复原配置并取消自动接入吗？已连接的会话需重启 Codex 才能切回原地址。")) return;
                if (RestoreDesktop(owner) && !preference.Set(false)) Alert(owner, "已恢复配置，但未能取消自动接入偏好。");
            }
            else if (autoFailed)
            {
                if (!Confirm(owner, "配置不兼容、文件正被使用或地址已有覆盖。未自动接入。是否取消后续自动接入？")) return;
                autoFailed = !preference.Set(false);
            }
            else
            {
                if (!OfficialReady || HasOverride || !link.Eligible)
                {
                    Alert(owner, "请确认使用 ChatGPT 官方账号，且 custom 提供商未指定其他地址。当前配置不兼容或正在被使用，未作修改。可继续查看日志。");
                    return;
                }
                bool remember;
                if (!AskDesktop(owner, out remember)) return;
                if (!OfficialReady || HasOverride || !link.Attach(wire.LocalBase))
                    Alert(owner, "无法接入，请检查配置是否已变化或正被使用。");
                else if (!preference.Set(remember)) Alert(owner, "本次已接入，但无法保存自动接入选择。");
            }
            remembered = preference.Enabled;
            UpdateConnection(ActiveWireRows());
            if (last != null && Checked("Packets")) RefreshRows();
        }

        private bool RestoreDesktop(Window owner)
        {
            if (!link.Attached || link.Restore()) return true;
            Alert(owner, "暂时无法安全恢复 config.toml，已保留当前配置。请关闭占用文件的程序后重试。如果你已更改提供商，请确认移除了带 CodexRoutes 标记的临时 base_url 行，再重试。");
            return false;
        }
        internal bool CanExit(Window owner)
        {
            return wire.ConfirmExit(owner) && RestoreDesktop(owner);
        }
        internal void Shutdown()
        {
            if (shuttingDown) return;
            shuttingDown = true;
            timer.Stop();
            link.Restore();
            wire.Shutdown();
        }

        private static string InstalledCli()
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (String.IsNullOrEmpty(root)) return null;
            string prefix = Path.Combine(root, @"WindowsApps\OpenAI.Codex_");
            foreach (string part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                string folder = part.Trim().Trim('"').TrimEnd('\\');
                if (!folder.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !folder.EndsWith(@"__2p2nqsd0c76g0\app\resources", StringComparison.OrdinalIgnoreCase) ||
                    folder.Contains("..") || folder.Contains("/")) continue;
                string path = Path.Combine(folder, "codex.exe");
                if (File.Exists(path)) return path;
            }
            return null;
        }
        private void Launch(Window owner)
        {
            if (!OfficialReady || HasOverride || !(link.Attached || link.Eligible))
            {
                Alert(owner, "此快捷方式只支持直连官方服务的 custom 提供商。请检查当前配置和接入设置。");
                return;
            }
            string cli = InstalledCli();
            if (cli == null)
            {
                Alert(owner, "未在 PATH 中找到 Codex 桌面版随附的 codex.exe。可使用桌面接入，或查看 README 中的 CLI 方法。");
                return;
            }
            if (!Confirm(owner, "用 ChatGPT 官方账号启动一个临时 CLI 会话吗？认证信息和对话会经过本机转发至 chatgpt.com。请在关闭监视器前退出该会话。")) return;
            if (!OfficialReady) return;
            try
            {
                Process.Start(new ProcessStartInfo(cli, "--no-daemon -c model_providers.custom.base_url=\\\"" +
                    wire.LocalBase + "\\\"") { UseShellExecute = true });
            }
            catch (Exception) { Alert(owner, "无法启动 Codex CLI，请检查安装和执行权限。"); }
        }
    }
}
