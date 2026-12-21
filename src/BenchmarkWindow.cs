using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace CodexRoutes
{
    internal sealed class BenchmarkWindow
    {
        public Grid View { get; private set; }
        private readonly TextBox answer, model, effort, prompt;
        private readonly ListBox history;
        private readonly string file;
        private readonly string[] drafts = { "", "" };
        private bool longSet, preview, saved;
        private int points = -1;
        private const string Normal = "编程逻辑", Long = "长上下文";
        private const string Format = "yyyy-MM-dd'T'HH:mm:ss'Z'";

        private T Get<T>(string name) where T : FrameworkElement { return (T)View.FindName(name); }
        private Button Button(string name) { return Get<Button>(name); }
        private void Write(string name, string text) { Get<TextBlock>(name).Text = text; }
        private void Status(string text) { Write("Status", text); }
        private string Policy { get { return file == null ? "成绩仅保留到关闭此窗口。" : "记录成绩时只保存时间、模型、强度、套题和得分。"; } }

        public BenchmarkWindow(string model, string effort, string dataDirectory)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BenchmarkView.xaml"))
                View = (Grid)XamlReader.Load(stream);
            file = String.IsNullOrWhiteSpace(dataDirectory) ? null : Path.Combine(dataDirectory, "scores-v1.tsv");
            this.model = Get<TextBox>("Model");
            this.effort = Get<TextBox>("Effort");
            answer = Get<TextBox>("Answer");
            prompt = Get<TextBox>("Prompt");
            history = Get<ListBox>("History");
            this.model.Text = SafeModel(model) ? model : "";
            this.effort.Text = SafeEffort(effort) ? effort : "未知";
            answer.TextChanged += delegate { Reset(); };
            Get<RadioButton>("ShortSet").Checked += delegate { Switch(false); };
            Get<RadioButton>("LongSet").Checked += delegate { Switch(true); };
            Button("Preview").Click += delegate { Preview(!preview); };
            Button("Copy").Click += delegate {
                try
                {
                    Clipboard.SetText(Benchmarks.Prompt(longSet));
                    Preview(false);
                    Status("已复制题目。请在 Codex 新会话中发送，再粘贴返回的 6 行答案。");
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    Preview(true);
                    prompt.SelectAll();
                    Status("剪贴板暂不可用，请按 Ctrl+C 手动复制选中的题目。");
                }
            };
            Button("Grade").Click += delegate { Grade(); };
            Button("Save").Click += delegate { Save(); };
            Reset();
            ReadHistory();
        }

        public void Show(Window owner)
        {
            Rect bounds = SystemParameters.WorkArea;
            var window = new Window {
                Content = View, Title = "能力测验 · Codex 路由监视器", Owner = owner, Icon = Desktop.AppIcon,
                Width = Math.Min(940, bounds.Width), Height = Math.Min(690, bounds.Height),
                MinWidth = Math.Min(760, bounds.Width), MinHeight = Math.Min(550, bounds.Height),
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
            };
            window.Show();
        }

        private void Switch(bool next)
        {
            drafts[longSet ? 1 : 0] = answer.Text;
            longSet = next;
            answer.Text = drafts[next ? 1 : 0];
            Preview(preview);
            Reset();
        }

        private void Preview(bool show)
        {
            preview = show;
            prompt.Text = show ? Benchmarks.Prompt(longSet) : "";
            prompt.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            answer.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            Get<TextBlock>("Hint").Visibility = !show && answer.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Button("Preview").Content = show ? "返回作答" : "查看题目";
            Write("InputTitle", show ? "整套题目" : "模型回答");
            Button("Grade").IsEnabled = !show && points < 0;
            if (show) { prompt.Focus(); prompt.ScrollToHome(); }
            else answer.Focus();
        }

        private void Reset()
        {
            points = -1;
            saved = false;
            Write("Score", "— / 6");
            Write("Feedback", "粘贴回答后点击「本地评分」，这里会显示各题的核对结果。记录前请确认模型和推理强度。");
            Get<ScrollViewer>("FeedbackBox").ScrollToTop();
            Get<TextBlock>("Hint").Visibility = !preview && answer.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Button("Grade").IsEnabled = !preview;
            Button("Save").IsEnabled = false;
            Status(Policy);
        }

        private void Grade()
        {
            try
            {
                var notes = Benchmarks.Grade(longSet, answer.Text);
                points = notes.Count(n => n == null);
                Write("Score", points + " / 6");
                Write("Feedback", points == 6 ? "6 题全部正确。核对下面的模型和推理强度后，可记录本次成绩。" :
                    String.Join(Environment.NewLine, notes.Select((n, i) => n == null ? null : "第 " + (i + 1) + " 题  " + n).Where(n => n != null)));
                Get<ScrollViewer>("FeedbackBox").ScrollToTop();
                Button("Grade").IsEnabled = false;
                Button("Save").IsEnabled = !saved;
                Status("已评分，尚未记录。" + Policy);
            }
            catch (FormatException ex)
            {
                Write("Feedback", ex.Message);
                answer.Focus();
            }
        }

        private static bool SafeModel(string value)
        {
            return !String.IsNullOrEmpty(value) && value.Length <= 80 &&
                Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9._+-]*(?:[/:][a-zA-Z0-9][a-zA-Z0-9._+-]*)?\z") &&
                !Regex.IsMatch(value, @"(?i)(?:^|[/:])(?:sk-|gh[pousr]_|github_pat_|xox[baprs]-|eyJ|bearer|api[-_]?key)|[a-z0-9]{32,}|\.\.");
        }

        private static bool SafeEffort(string value)
        {
            return !String.IsNullOrEmpty(value) && Regex.IsMatch(value,
                @"\A(?:none|minimal|low|medium|high|xhigh|ultra|max|auto|default|unknown|未知)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private void Save()
        {
            if (points < 0 || saved) return;
            string m = model.Text.Trim(), e = effort.Text.Trim().ToLowerInvariant(), suite = longSet ? Long : Normal;
            if (!SafeModel(m)) { Status("请输入模型标识，例如 gpt-5。请勿填写接口地址或密钥。"); model.Focus(); return; }
            if (!SafeEffort(e)) { Status("请输入推理强度，例如 low、medium、high、xhigh、ultra、max 或 未知。"); effort.Focus(); return; }
            DateTime time = DateTime.UtcNow;
            if (file != null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file));
                    File.AppendAllText(file, String.Join("\t", time.ToString(Format, CultureInfo.InvariantCulture),
                        m, e, suite, points.ToString(CultureInfo.InvariantCulture)) + Environment.NewLine, new UTF8Encoding(false));
                }
                catch (Exception) { Status("成绩未写入，请检查本地目录权限后重试。"); return; }
            }
            Add(time, m, e, suite, points);
            history.ScrollIntoView(history.Items[0]);
            saved = true;
            Button("Save").IsEnabled = false;
            Status("已记录本次成绩。" + Policy);
        }

        private void Add(DateTime utc, string name, string level, string suite, int score)
        {
            history.Items.Insert(0, new { Time = utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                Model = name, Effort = level, Suite = suite, Points = score + " / 6" });
            Get<TextBlock>("Empty").Visibility = Visibility.Collapsed;
        }

        private void ReadHistory()
        {
            if (file == null || !File.Exists(file)) return;
            try
            {
                foreach (string line in File.ReadLines(file, Encoding.UTF8))
                {
                    if (line.Length > 180) continue;
                    string[] fields = line.Split('\t');
                    DateTime utc;
                    int score;
                    if (fields.Length == 5 && SafeModel(fields[1]) && SafeEffort(fields[2]) &&
                        (fields[3] == Normal || fields[3] == Long) &&
                        DateTime.TryParseExact(fields[0], Format, CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc) &&
                        Int32.TryParse(fields[4], out score) && score >= 0 && score <= 6)
                        Add(utc, fields[1], fields[2], fields[3], score);
                }
            }
            catch (Exception) { Status("历史成绩暂时无法读取。本次仍可在本地评分。"); }
        }
    }
}
